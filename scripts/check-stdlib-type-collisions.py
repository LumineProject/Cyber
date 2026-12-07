#!/usr/bin/env python3
"""Reject duplicate project-level type names across packaged stdlib CYLIBs.

Cyber currently loads all imported stdlib declarations into a shared type
namespace.  The normal binary-package audit validates each module in isolation;
this check catches collisions across modules before they break user projects.
"""
from __future__ import annotations

import pathlib
import struct
import sys

# Reuse the package format reader rather than interpret Cyber source with regex.
import importlib.util


def main(root: pathlib.Path) -> int:
	audit_path = pathlib.Path(__file__).with_name("audit-cylib.py")
	spec = importlib.util.spec_from_file_location("cyber_audit_cylib", audit_path)
	if spec is None or spec.loader is None:
		raise RuntimeError(f"Cannot load {audit_path}")
	module = importlib.util.module_from_spec(spec)
	sys.modules[spec.name] = module
	spec.loader.exec_module(module)

	binaries = sorted(root.glob("*.cylib"))
	if not binaries:
		raise RuntimeError(f"No .cylib modules found in {root}")
	first_owner: dict[str, str] = {}
	failures: list[str] = []

	for path in binaries:
		data = path.read_bytes()
		# Validate the complete package, including symbol table and payload.
		module.parse(path)
		count = module.u32(data, 12)
		directory = {
			data[32 + i * 24:36 + i * 24]:
			(module.u64(data, 40 + i * 24), module.u64(data, 48 + i * 24))
			for i in range(count)
		}
		strs = module.parse_strings(data, directory[b"STRS"], str(path))
		symbols = module.Reader(module.section_bytes(data, directory[b"SYMB"]), str(path))
		type_count = symbols.uint32()
		for _ in range(type_count):
			symbols.uint32()  # kind
			name = strs[symbols.uint32()]
			symbols.uint32()  # visibility
			symbols.uint32()  # flags
			parameters = symbols.uint32()
			symbols.skip(4 * parameters)
			fields = symbols.uint32()
			symbols.skip(16 * fields)
			methods = symbols.uint32()
			for _ in range(methods):
				symbols.skip(28)
				symbols.skip(8 * symbols.uint32())
			variants = symbols.uint32()
			for _ in range(variants):
				symbols.uint32()
				symbols.skip(8 * symbols.uint32())
			if name in first_owner:
				failures.append(f"{name}: {first_owner[name]} and {path.name}")
			else:
				first_owner[name] = path.name
	if failures:
		for failure in failures:
			print(f"Duplicate project-level stdlib type: {failure}", file=sys.stderr)
		return 1
	print(f"OK: {len(first_owner)} distinct type names in {len(binaries)} CYLIB modules")
	return 0


if __name__ == "__main__":
	try:
		raise SystemExit(main(pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else pathlib.Path(__file__).resolve().parents[1] / "stdlib" / "compiled"))
	except (AssertionError, OSError, ValueError, struct.error, RuntimeError) as exc:
		print(f"error: {exc}", file=sys.stderr)
		raise SystemExit(1)
