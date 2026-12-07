#!/usr/bin/env python3
from __future__ import annotations

import pathlib
import struct
import sys
from dataclasses import dataclass

MAGIC = b"CYLB"
VERSION = 1
HEADER = 32
ENTRY = 24
REQUIRED = {b"STRS", b"MANF", b"DEPS", b"SYMB"}
MAX_SECTIONS = 64
MAX_ITEMS = 1_000_000
MAX_SECTION = 512 * 1024 * 1024
VALID_IMPL = {"metadata", "runtime", "intrinsic", "portable-source", "portable-ir", "native"}
VALID_VIS = {"pub", "priv", "prot", "intern", "public", "private", "protected", "internal"}
VALID_KIND = {"struct", "ref struct", "class", "ref class", "interface", "enum", "alias"}
LOW_TYPE_COUNT = 15
# Keep this table synchronized with CyberLowOp. There is intentionally no per-instruction size.
OPERANDS = [
	0, 2, 2,                       # 0-2: Nop, Const, Move
	3, 3, 3, 3, 3, 2,              # 3-8: arithmetic, Neg
	3, 3, 3, 3, 3,                 # 9-13: bitwise
	3, 3, 3, 3, 3, 3,              # 14-19: comparisons
	2, 1, 3, 4, 4, 1,             # 20-25: Convert/branches/calls/Return
	2, 1, 3, 2, 2, 3, 1,          # 26-32: alloc/free/mem/trap
	2, 1, 3, 4, 2, 2, 2, 2, 2,   # 33-41: stack/asm/memset/indirect/string/global
	4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4,  # 42-53: native-only volatile/atomics
]
assert len(OPERANDS) == 54
NONPORTABLE = {34, *range(42, 54)}


def u16(b: bytes, o: int) -> int:
	return struct.unpack_from("<H", b, o)[0]


def u32(b: bytes, o: int) -> int:
	return struct.unpack_from("<I", b, o)[0]


def i32(b: bytes, o: int) -> int:
	return struct.unpack_from("<i", b, o)[0]


def u64(b: bytes, o: int) -> int:
	return struct.unpack_from("<Q", b, o)[0]


class Reader:
	def __init__(self, data: bytes, label: str):
		self.data = data
		self.pos = 0
		self.label = label

	def need(self, size: int) -> None:
		assert size >= 0 and self.pos + size <= len(self.data), f"{self.label}: truncated at offset {self.pos}"

	def byte(self) -> int:
		self.need(1)
		v = self.data[self.pos]
		self.pos += 1
		return v

	def uint16(self) -> int:
		self.need(2)
		v = u16(self.data, self.pos)
		self.pos += 2
		return v

	def uint32(self) -> int:
		self.need(4)
		v = u32(self.data, self.pos)
		self.pos += 4
		return v

	def int32(self) -> int:
		self.need(4)
		v = i32(self.data, self.pos)
		self.pos += 4
		return v

	def uint64(self) -> int:
		self.need(8)
		v = u64(self.data, self.pos)
		self.pos += 8
		return v

	def skip(self, size: int) -> None:
		self.need(size)
		self.pos += size

	def done(self) -> None:
		assert self.pos == len(self.data), f"{self.label}: {len(self.data)-self.pos} trailing byte(s)"


@dataclass(frozen=True)
class Func:
	qualified: str
	signature: str
	implementation: str


def valid_module(name: str) -> bool:
	return bool(name) and "\\" not in name and not name.startswith("/") and not name.endswith("/") and all(p not in ("", ".", "..") for p in name.split("/"))


def parse_version(value: str) -> tuple[int, ...]:
	parts = value.split(".")
	assert parts and all(part.isdigit() for part in parts), f"invalid numeric version {value!r}"
	return tuple(int(part) for part in parts)


def parse(path: pathlib.Path):
	data = path.read_bytes()
	label = str(path)
	assert len(data) >= HEADER, f"{label}: truncated header"
	assert data[:4] == MAGIC, f"{label}: expected CYLB magic, got {data[:4]!r}"
	assert u16(data, 4) == VERSION, f"{label}: unsupported format v{u16(data, 4)}"
	assert u16(data, 6) == HEADER, f"{label}: header size mismatch"
	assert u32(data, 8) == 0, f"{label}: unsupported header flags"
	count = u32(data, 12)
	directory = u64(data, 16)
	reserved = u64(data, 24)
	assert 4 <= count <= MAX_SECTIONS and directory == HEADER and reserved == 0, f"{label}: invalid header directory fields"
	directory_end = directory + count * ENTRY
	assert directory_end <= len(data), f"{label}: truncated section directory"

	sections: dict[bytes, tuple[int, int]] = {}
	for index in range(count):
		off = directory + index * ENTRY
		tag = data[off:off + 4]
		flags = u32(data, off + 4)
		pos = u64(data, off + 8)
		size = u64(data, off + 16)
		assert len(tag) == 4 and all(0x20 <= b <= 0x7E for b in tag), f"{label}: invalid section tag"
		assert tag not in sections, f"{label}: duplicate section {tag!r}"
		assert flags == 0, f"{label}: unsupported flags in {tag!r}"
		assert size <= MAX_SECTION and pos >= directory_end and pos + size <= len(data), f"{label}: section {tag!r} out of bounds"
		assert pos % 8 == 0, f"{label}: section {tag!r} is not 8-byte aligned"
		sections[tag] = (pos, size)
	assert REQUIRED <= sections.keys(), f"{label}: missing sections {sorted(REQUIRED-sections.keys())}"

	ordered = sorted(sections.items(), key=lambda kv: kv[1][0])
	end = directory_end
	for tag, (pos, size) in ordered:
		assert pos >= end, f"{label}: overlapping section {tag!r}"
		end = pos + size

	strings = parse_strings(data, sections[b"STRS"], label)
	manifest = parse_manifest(data, sections[b"MANF"], strings, label)
	dependencies = parse_dependencies(data, sections[b"DEPS"], strings, label)
	funcs = parse_symbols(data, sections[b"SYMB"], strings, label)

	if manifest["implementation"] == "portable-source":
		raise AssertionError(f"{label}: source-only CYLIB is forbidden in v1")
	if manifest["implementation"] == "portable-ir-templates":
		assert {b"IRBC", b"CSRC"} <= sections.keys(), f"{label}: hybrid CYLIB lacks IRBC/CSRC"
	portable_source = [f.qualified for f in funcs if f.implementation == "portable-source"]
	portable = [f.qualified for f in funcs if f.implementation == "portable-ir"]
	native = [f.qualified for f in funcs if f.implementation == "native"]
	assert not portable_source or b"CSRC" in sections, f"{label}: portable-source symbol without CSRC"
	assert not portable or b"IRBC" in sections, f"{label}: portable-ir symbol without IRBC"
	assert not native or b"NATV" in sections, f"{label}: native symbol without NATV"

	ir_info = None
	if b"IRBC" in sections:
		ir_info = parse_ir(data, sections[b"IRBC"], strings, label)
		ir_names = set(ir_info["functions"])
		missing = [name for name in portable if name not in ir_names]
		assert not missing, f"{label}: portable symbols missing from IRBC: {missing}"

	native_info = []
	if b"NATV" in sections:
		native_info = parse_native(data, sections[b"NATV"], strings, label)

	return {
		"module": manifest["module"],
		"version": manifest["version"],
		"description": manifest["description"],
		"implementation": manifest["implementation"],
		"runtime": manifest["runtime"],
		"minRuntime": manifest["minRuntime"],
		"maxRuntime": manifest["maxRuntime"],
		"sections": [tag.decode("ascii") for tag, _ in ordered],
		"size": len(data),
		"dependencies": dependencies,
		"functions": len(funcs),
		"irFunctions": 0 if ir_info is None else len(ir_info["functions"]),
		"nativePayloads": len(native_info),
	}


def section_bytes(data: bytes, section: tuple[int, int]) -> bytes:
	pos, size = section
	return data[pos:pos + size]


def parse_strings(data: bytes, section: tuple[int, int], label: str) -> list[str]:
	s = section_bytes(data, section)
	assert len(s) >= 12, f"{label}: STRS too small"
	count = u32(s, 0)
	pool = u32(s, 4)
	assert count <= MAX_ITEMS and pool <= 64 * 1024 * 1024, f"{label}: STRS count/data too large"
	table_end = 8 + 4 * (count + 1)
	assert table_end + pool == len(s), f"{label}: STRS size mismatch"
	offsets = [u32(s, 8 + 4 * i) for i in range(count + 1)]
	assert offsets[0] == 0 and offsets[-1] == pool and offsets == sorted(offsets), f"{label}: invalid STRS offsets"
	raw = s[table_end:]
	strings = [raw[offsets[i]:offsets[i + 1]].decode("utf-8") for i in range(count)]
	assert len(strings) == len(set(strings)), f"{label}: duplicate STRS entries"
	return strings


def gs(strings: list[str], index: int, label: str, nullable: bool = False) -> str | None:
	if nullable and index == 0xFFFFFFFF:
		return None
	assert 0 <= index < len(strings), f"{label}: STRS index {index} out of range"
	return strings[index]


def parse_manifest(data: bytes, section: tuple[int, int], strings: list[str], label: str):
	m = section_bytes(data, section)
	assert len(m) == 32, f"{label}: MANF must be 32 bytes"
	idx = [u32(m, 4 * i) for i in range(8)]
	assert idx[7] == 0, f"{label}: MANF flags must be zero"
	module = gs(strings, idx[0], label)
	version = gs(strings, idx[1], label)
	desc = gs(strings, idx[2], label)
	impl = gs(strings, idx[3], label)
	runtime = gs(strings, idx[4], label)
	minrt = gs(strings, idx[5], label)
	maxrt = gs(strings, idx[6], label, nullable=True)
	assert module and valid_module(module), f"{label}: invalid module name {module!r}"
	assert version and runtime and minrt and impl is not None and desc is not None, f"{label}: incomplete MANF"
	parse_version(version)
	min_v = parse_version(minrt)
	if maxrt is not None:
		max_v = parse_version(maxrt)
		assert max_v > min_v, f"{label}: invalid runtime version range"
	return {"module": module, "version": version, "description": desc, "implementation": impl, "runtime": runtime, "minRuntime": minrt, "maxRuntime": maxrt}


def parse_dependencies(data: bytes, section: tuple[int, int], strings: list[str], label: str):
	r = Reader(section_bytes(data, section), f"{label}:DEPS")
	count = r.uint32()
	assert count <= MAX_ITEMS, f"{label}: too many dependencies"
	out = []
	seen = set()
	for _ in range(count):
		module = gs(strings, r.uint32(), label)
		minimum = gs(strings, r.uint32(), label)
		maximum = gs(strings, r.uint32(), label, nullable=True)
		flags = r.uint32()
		assert flags & ~1 == 0, f"{label}: unsupported dependency flags"
		assert module and valid_module(module) and module not in seen, f"{label}: invalid/duplicate dependency {module!r}"
		seen.add(module)
		min_v = parse_version(minimum or "")
		if maximum is not None:
			assert parse_version(maximum) > min_v, f"{label}: invalid dependency range for {module}"
		out.append((module, minimum, maximum, bool(flags & 1)))
	r.done()
	return out


def parse_symbols(data: bytes, section: tuple[int, int], strings: list[str], label: str) -> list[Func]:
	r = Reader(section_bytes(data, section), f"{label}:SYMB")
	funcs: list[Func] = []
	type_count = r.uint32()
	assert type_count <= MAX_ITEMS, f"{label}: too many types"
	type_names = set()
	for _ in range(type_count):
		kind = gs(strings, r.uint32(), label)
		name = gs(strings, r.uint32(), label)
		visibility = gs(strings, r.uint32(), label)
		flags = r.uint32()
		assert kind in VALID_KIND and name and visibility in VALID_VIS and flags == 0 and name not in type_names, f"{label}: invalid/duplicate type {name!r}"
		type_names.add(name)
		tp_count = r.uint32(); assert tp_count <= MAX_ITEMS
		tps = [gs(strings, r.uint32(), label) for _ in range(tp_count)]
		assert len(tps) == len(set(tps)) and all(tps), f"{label}: duplicate/empty type parameter"
		field_count = r.uint32(); assert field_count <= MAX_ITEMS
		fields = set()
		for _ in range(field_count):
			field = gs(strings, r.uint32(), label); typ = gs(strings, r.uint32(), label); vis = gs(strings, r.uint32(), label); fflags = r.uint32()
			assert field and typ and vis in VALID_VIS and fflags & ~3 == 0 and field not in fields, f"{label}: invalid/duplicate field {name}.{field}"
			fields.add(field)
		if kind == "alias":
			assert tp_count == 0, f"{label}: type alias {name} cannot have type parameters in CYLIB v1 metadata"
			assert field_count == 1 and "__cyber_alias_target" in fields, f"{label}: invalid type alias target metadata for {name}"
		member_count = r.uint32(); assert member_count <= MAX_ITEMS
		member_names = set()
		for _ in range(member_count):
			fn = parse_function(r, strings, label, f"{name}.")
			assert fn.signature not in member_names, f"{label}: duplicate function {fn.signature}"
			member_names.add(fn.signature); funcs.append(fn)
		variant_count = r.uint32(); assert variant_count <= MAX_ITEMS
		variants = set()
		for _ in range(variant_count):
			variant = gs(strings, r.uint32(), label); vf_count = r.uint32(); assert vf_count <= MAX_ITEMS
			assert variant and variant not in variants, f"{label}: duplicate/empty variant {name}.{variant}"
			variants.add(variant); vf_names = set()
			for _ in range(vf_count):
				vf = gs(strings, r.uint32(), label); typ = gs(strings, r.uint32(), label)
				assert vf and typ and vf not in vf_names, f"{label}: duplicate/invalid variant field {name}.{variant}.{vf}"
				vf_names.add(vf)
		if kind == "alias":
			assert member_count == 0 and variant_count == 0, f"{label}: type alias {name} cannot contain members or variants"
	top_count = r.uint32(); assert top_count <= MAX_ITEMS
	top_names = set()
	for _ in range(top_count):
		fn = parse_function(r, strings, label, "")
		assert fn.signature not in top_names, f"{label}: duplicate top-level function {fn.signature}"
		top_names.add(fn.signature); funcs.append(fn)
	r.done()
	return funcs


def parse_function(r: Reader, strings: list[str], label: str, prefix: str) -> Func:
	name = gs(strings, r.uint32(), label)
	ret = gs(strings, r.uint32(), label)
	visibility = gs(strings, r.uint32(), label)
	flags = r.uint32()
	runtime_import = gs(strings, r.uint32(), label, nullable=True)
	throws = gs(strings, r.uint32(), label, nullable=True)
	impl = gs(strings, r.uint32(), label)
	param_count = r.uint32(); assert param_count <= MAX_ITEMS
	names = set()
	parameter_types: list[str] = []
	for _ in range(param_count):
		param = gs(strings, r.uint32(), label); typ = gs(strings, r.uint32(), label)
		assert param and typ and param not in names, f"{label}: invalid/duplicate parameter {prefix}{name}.{param}"
		names.add(param)
		parameter_types.append(typ or "")
	qualified = prefix + (name or "")
	signature = f"{qualified}({', '.join(parameter_types)})"
	assert name and ret and visibility in VALID_VIS and flags & ~7 == 0 and impl in VALID_IMPL, f"{label}: invalid function {qualified}"
	assert (impl in {"runtime", "intrinsic"}) == (runtime_import is not None), f"{label}: inconsistent runtime/intrinsic binding {qualified}"
	assert not (throws is not None and bool(flags & 4)), f"{label}: typed throws + throwable on {qualified}"
	return Func(qualified, signature, impl or "")


def parse_ir(data: bytes, section: tuple[int, int], strings: list[str], label: str):
	r = Reader(section_bytes(data, section), f"{label}:IRBC")
	assert r.uint16() == 1, f"{label}: unsupported IRBC version (need v1)"
	assert r.uint16() == 0, f"{label}: unsupported IRBC flags"
	name = gs(strings, r.uint32(), label)
	entry = r.int32()

	constants = r.uint32(); assert constants <= MAX_ITEMS
	for _ in range(constants):
		typ = r.byte(); assert typ < LOW_TYPE_COUNT and typ != 0, f"{label}: invalid constant type {typ}"
		r.uint64()
	string_count = r.uint32(); assert string_count <= MAX_ITEMS
	for _ in range(string_count): gs(strings, r.uint32(), label)
	import_count = r.uint32(); assert import_count <= MAX_ITEMS
	for _ in range(import_count):
		gs(strings, r.uint32(), label)
		ret = r.byte(); assert ret < LOW_TYPE_COUNT
		pc = r.uint32(); assert pc <= MAX_ITEMS
		for _ in range(pc): assert r.byte() < LOW_TYPE_COUNT
	function_count = r.uint32(); assert function_count <= MAX_ITEMS
	functions = []
	seen = set()
	for _ in range(function_count):
		fn = gs(strings, r.uint32(), label); ret = r.byte(); flags = r.byte(); reserved = r.uint16()
		assert fn and fn not in seen and ret < LOW_TYPE_COUNT and flags & ~7 == 0 and flags & 6 != 6 and reserved == 0, f"{label}: invalid/duplicate IR function {fn!r}"
		seen.add(fn)
		pc = r.uint32(); assert pc <= MAX_ITEMS
		params = [r.byte() for _ in range(pc)]; assert all(t < LOW_TYPE_COUNT and t != 0 for t in params)
		vc = r.uint32(); assert vc <= MAX_ITEMS
		values = [r.byte() for _ in range(vc)]; assert all(t < LOW_TYPE_COUNT for t in values)
		assert vc >= pc and values[:pc] == params, f"{label}: IR parameter/value table mismatch in {fn}"
		ic = r.uint32(); assert ic <= MAX_ITEMS
		for _ in range(ic):
			opcode = r.byte()
			assert opcode < len(OPERANDS), f"{label}: unknown IR opcode 0x{opcode:02x}; no fallback permitted"
			assert opcode not in NONPORTABLE, f"{label}: native opcode 0x{opcode:02x} is invalid in portable IRBC"
			r.skip(OPERANDS[opcode] * 4)
		display_name = gs(strings, r.uint32(), label, nullable=True)
		source_path = gs(strings, r.uint32(), label, nullable=True)
		overload_key = gs(strings, r.uint32(), label, nullable=True)
		functions.append(display_name or fn)
		assert source_path is None or source_path != "", f"{label}: invalid IR source path for {fn}"
		assert display_name is None or overload_key is not None, f"{label}: missing semantic overload identity for {fn}"
	reflection_types = r.uint32(); assert reflection_types <= MAX_ITEMS
	for _ in range(reflection_types):
		r.uint64()  # type id
		gs(strings, r.uint32(), label)  # name
		gs(strings, r.uint32(), label)  # kind
		r.int32()   # size
		r.uint64()  # base type id
		assert r.byte() in (0, 1), f"{label}: invalid IR reflection managed flag"
		ac = r.uint32(); assert ac <= MAX_ITEMS
		for _ in range(ac): gs(strings, r.uint32(), label)
		mc = r.uint32(); assert mc <= MAX_ITEMS
		for _ in range(mc):
			r.uint64()  # member id
			for _ in range(3): gs(strings, r.uint32(), label)
			r.int32()  # offset
			assert r.byte() in (0, 1), f"{label}: invalid reflection member public flag"
			at = r.uint32(); assert at <= MAX_ITEMS
			for _ in range(at): gs(strings, r.uint32(), label)
	r.done()
	assert entry == -1 or 0 <= entry < function_count, f"{label}: IR entry index out of range"
	return {"name": name, "entry": entry, "functions": functions}


def parse_native(data: bytes, section: tuple[int, int], strings: list[str], label: str):
	payload = section_bytes(data, section)
	r = Reader(payload, f"{label}:NATV")
	count = r.uint32(); assert 0 < count <= MAX_ITEMS, f"{label}: invalid NATV count"
	data_start = 4 + count * 32
	descriptors = []
	seen = set()
	for _ in range(count):
		triple = gs(strings, r.uint32(), label); fmt = gs(strings, r.uint32(), label); entry = gs(strings, r.uint32(), label, nullable=True)
		flags = r.uint32(); off = r.uint64(); size = r.uint64()
		key = (triple.lower() if triple else "", fmt.lower() if fmt else "", entry or "")
		assert triple and fmt and flags == 0 and size > 0 and off >= data_start and off + size <= len(payload) and key not in seen, f"{label}: invalid/duplicate NATV descriptor"
		seen.add(key); descriptors.append((off, size, triple, fmt, entry))
	assert r.pos == data_start, f"{label}: NATV descriptor size mismatch"
	end = data_start
	for off, size, *_ in sorted(descriptors):
		assert off >= end, f"{label}: overlapping NATV data"
		end = off + size
	return descriptors


def main(argv: list[str]):
	paths = [pathlib.Path(a) for a in argv] if argv else sorted((pathlib.Path(__file__).resolve().parents[1] / "stdlib/compiled").glob("*.cylib"))
	assert paths, "no .cylib files found"
	for path in paths:
		info = parse(path)
		if info["module"].startswith("std/"):
			assert parse_version(info["version"]) >= (0, 1, 0), f"{path}: stdlib module {info['module']} is stale ({info['version']}); rebuild source-owned stdlib v0.1+"
			assert info["implementation"] == "portable-ir-templates", f"{path}: stdlib module {info['module']} must use portable-ir-templates, got {info['implementation']!r}"
			assert {"IRBC", "CSRC"} <= set(info["sections"]), f"{path}: stdlib module {info['module']} is missing IRBC or template CSRC"
		extra = f" | deps={len(info['dependencies'])} funcs={info['functions']}"
		if info["irFunctions"]:
			extra += f" ir={info['irFunctions']}"
		if info["nativePayloads"]:
			extra += f" native={info['nativePayloads']}"
		print(f"OK {path.name}: {info['module']} {info['version']} | {info['size']} bytes | {','.join(info['sections'])} | {info['runtime']} >= {info['minRuntime']}{extra}")


if __name__ == "__main__":
	try:
		main(sys.argv[1:])
	except (AssertionError, IndexError, UnicodeDecodeError, struct.error) as exc:
		print(f"error: {exc}", file=sys.stderr)
		raise SystemExit(1)
