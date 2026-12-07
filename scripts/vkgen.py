#!/usr/bin/env python3
"""Generate raw Cyber Vulkan bindings from Khronos vk.xml.

The generator intentionally emits ABI-first Cyber code: C-layout aggregates,
ABI enums, typed dispatchable handle pointees, scalar non-dispatchable handles,
inline callback signatures, and global/instance/device dispatch tables.

Default output covers Vulkan core through the requested API version plus the
portable surface/swapchain path and any explicitly selected WSI platforms.
"""
from __future__ import annotations

import argparse
import re
import sys
import textwrap
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from pathlib import Path
from typing import Iterable

PLATFORM_EXTENSION = {
	"win32": "VK_KHR_win32_surface",
	"xcb": "VK_KHR_xcb_surface",
	"xlib": "VK_KHR_xlib_surface",
	"wayland": "VK_KHR_wayland_surface",
}

GLOBAL_COMMANDS = {
	"vkGetInstanceProcAddr",
	"vkCreateInstance",
	"vkEnumerateInstanceVersion",
	"vkEnumerateInstanceLayerProperties",
	"vkEnumerateInstanceExtensionProperties",
}
DEVICE_FIRST_TYPES = {"VkDevice", "VkQueue", "VkCommandBuffer"}

PRIMITIVES = {
	"void": "void",
	"char": "char8",
	"signed char": "i8",
	"unsigned char": "u8",
	"short": "i16",
	"unsigned short": "u16",
	"int": "i32",
	"unsigned int": "u32",
	"long": "isize",
	"unsigned long": "usize",
	"long long": "i64",
	"unsigned long long": "u64",
	"float": "f32",
	"double": "f64",
	"size_t": "usize",
	"ssize_t": "isize",
	"int8_t": "i8",
	"uint8_t": "u8",
	"int16_t": "i16",
	"uint16_t": "u16",
	"int32_t": "i32",
	"uint32_t": "u32",
	"int64_t": "i64",
	"uint64_t": "u64",
	"intptr_t": "isize",
	"uintptr_t": "usize",
}

NATIVE_TYPE_MAP = {
	# Win32 WSI
	"HINSTANCE": "void*?",
	"HWND": "void*?",
	"HMONITOR": "void*?",
	"HANDLE": "void*?",
	"SECURITY_ATTRIBUTES": "void",
	"DWORD": "u32",
	"LONG": "i32",
	"ULONG": "u32",
	"LPCWSTR": "char16*?",
	# Xlib
	"Display": "void",
	"VisualID": "usize",
	"Window": "usize",
	"RROutput": "usize",
	# XCB
	"xcb_connection_t": "void",
	"xcb_visualid_t": "u32",
	"xcb_window_t": "u32",
	# Wayland
	"wl_display": "void",
	"wl_surface": "void",
}


@dataclass
class Command:
	name: str
	return_type: str
	params: list[tuple[str, str]]
	first_base_type: str | None

	@property
	def fn_type(self) -> str:
		return f"fn*({', '.join(t for _, t in self.params)}) -> {self.return_type}"


class VulkanGenerator:
	def __init__(self, root: ET.Element, api_version: tuple[int, int], platforms: set[str]):
		self.root = root
		self.api_version = api_version
		self.platforms = platforms
		self.types_by_name: dict[str, ET.Element] = {}
		self.type_aliases: dict[str, str] = {}
		self.commands_by_name: dict[str, ET.Element] = {}
		self.command_aliases: dict[str, str] = {}
		self.enum_groups: dict[str, ET.Element] = {}
		self.enum_extensions: dict[str, list[tuple[ET.Element, int | None]]] = {}
		self.api_constants: dict[str, str] = {}
		self.required_types: set[str] = set()
		self.required_commands: set[str] = set()
		self.required_extension_names: set[str] = {"VK_KHR_surface", "VK_KHR_swapchain"}
		self.warnings: list[str] = []
		for platform in platforms:
			ext = PLATFORM_EXTENSION.get(platform)
			if ext:
				self.required_extension_names.add(ext)
		self._index()

	@staticmethod
	def _api_allows(elem: ET.Element) -> bool:
		api = elem.get("api")
		if api is None:
			return True
		return "vulkan" in {x.strip() for x in api.split(",")}

	def _index(self) -> None:
		for t in self.root.findall("./types/type"):
			if not self._api_allows(t):
				continue
			name = t.get("name") or (t.findtext("name") or "").strip()
			if not name and t.get("category") == "funcpointer":
				name = (t.findtext("./proto/name") or "").strip()
			if not name:
				continue
			self.types_by_name[name] = t
			if t.get("alias"):
				self.type_aliases[name] = t.get("alias") or ""

		for group in self.root.findall("./enums"):
			name = group.get("name")
			if name:
				self.enum_groups[name] = group
			if name == "API Constants":
				for e in group.findall("enum"):
					ename = e.get("name")
					if ename and e.get("value") is not None:
						self.api_constants[ename] = e.get("value") or ""
					elif ename and e.get("alias"):
						self.api_constants[ename] = e.get("alias") or ""

		for c in self.root.findall("./commands/command"):
			if not self._api_allows(c):
				continue
			if c.get("alias"):
				name = c.get("name") or ""
				if name:
					self.command_aliases[name] = c.get("alias") or ""
					self.commands_by_name[name] = c
				continue
			name = (c.findtext("./proto/name") or "").strip()
			if name:
				self.commands_by_name[name] = c

	def select_api(self) -> None:
		for feature in self.root.findall("./feature"):
			if not self._api_allows(feature):
				continue
			number = feature.get("number", "0.0")
			try:
				major, minor = (int(x) for x in number.split(".")[:2])
			except ValueError:
				continue
			if (major, minor) > self.api_version:
				continue
			self._consume_require_blocks(feature.findall("require"), extension_number=None)

		for ext in self.root.findall("./extensions/extension"):
			name = ext.get("name") or ""
			if name not in self.required_extension_names:
				continue
			supported = {x.strip() for x in (ext.get("supported") or "").split(",")}
			if "vulkan" not in supported:
				continue
			platform = ext.get("platform")
			if platform and platform not in self.platforms:
				continue
			ext_number = None
			try:
				ext_number = int(ext.get("number") or "")
			except ValueError:
				pass
			self._consume_require_blocks(ext.findall("require"), extension_number=ext_number)

		# vkGetInstanceProcAddr is the root of loader dispatch and must always be present.
		self.required_commands.add("vkGetInstanceProcAddr")
		self._expand_type_dependencies()

	def _consume_require_blocks(self, blocks: Iterable[ET.Element], extension_number: int | None) -> None:
		for req in blocks:
			api = req.get("api")
			if api and "vulkan" not in {x.strip() for x in api.split(",")}:
				continue
			for t in req.findall("type"):
				if t.get("name"):
					self.required_types.add(t.get("name") or "")
			for c in req.findall("command"):
				if c.get("name"):
					self.required_commands.add(c.get("name") or "")
			for e in req.findall("enum"):
				extends = e.get("extends")
				if extends:
					self.enum_extensions.setdefault(extends, []).append((e, extension_number))

	def _expand_type_dependencies(self) -> None:
		queue = list(self.required_types)
		for command_name in list(self.required_commands):
			command = self._command_node(command_name)
			if command is None:
				continue
			for node in [command.find("proto"), *command.findall("param")]:
				if node is not None:
					base = (node.findtext("type") or "").strip()
					if base:
						queue.append(base)

		seen: set[str] = set()
		while queue:
			name = queue.pop()
			if not name or name in seen or name in PRIMITIVES or name in NATIVE_TYPE_MAP:
				continue
			seen.add(name)
			target = self._resolve_alias_name(name)
			if target != name:
				queue.append(target)
				continue
			node = self.types_by_name.get(name)
			if node is None:
				continue
			category = node.get("category")
			if category in {"struct", "union"}:
				for m in node.findall("member"):
					dep = (m.findtext("type") or "").strip()
					if dep:
						queue.append(dep)
			elif category in {"basetype", "bitmask"}:
				dep = (node.findtext("type") or "").strip()
				if dep:
					queue.append(dep)
				if node.get("requires"):
					queue.append(node.get("requires") or "")
				if node.get("bitvalues"):
					queue.append(node.get("bitvalues") or "")
			elif category == "funcpointer":
				for p in [node.find("proto"), *node.findall("param")]:
					if p is not None:
						dep = (p.findtext("type") or "").strip()
						if dep:
							queue.append(dep)
			elif category == "handle":
				pass
			elif category == "enum":
				pass

		self.required_types |= seen

	def _resolve_alias_name(self, name: str) -> str:
		seen = set()
		while name in self.type_aliases and name not in seen:
			seen.add(name)
			name = self.type_aliases[name]
		return name

	def _command_node(self, name: str) -> ET.Element | None:
		seen = set()
		current = name
		while current in self.command_aliases and current not in seen:
			seen.add(current)
			current = self.command_aliases[current]
		return self.commands_by_name.get(current)

	def _constant_int(self, name: str, seen: set[str] | None = None) -> int | None:
		if seen is None:
			seen = set()
		if name in seen:
			return None
		seen.add(name)
		raw = self.api_constants.get(name)
		if raw is None:
			return None
		if raw in self.api_constants:
			return self._constant_int(raw, seen)
		return parse_c_integer(raw)

	def _handle_kind(self, name: str) -> str | None:
		node = self.types_by_name.get(self._resolve_alias_name(name))
		if node is None or node.get("category") != "handle":
			return None
		macro = (node.findtext("type") or "").strip()
		return "dispatchable" if macro == "VK_DEFINE_HANDLE" else "nondispatchable"

	def _base_type(self, name: str, stack: set[str] | None = None) -> str:
		if stack is None:
			stack = set()
		if name in stack:
			self.warnings.append(f"cyclic type alias involving {name}; using void*")
			return "void*?"
		stack.add(name)

		if name in PRIMITIVES:
			return PRIMITIVES[name]
		if name in NATIVE_TYPE_MAP:
			return NATIVE_TYPE_MAP[name]
		alias = self.type_aliases.get(name)
		if alias:
			return self._base_type(alias, stack)
		node = self.types_by_name.get(name)
		if node is None:
			# Unknown external native types are safe only when used behind a pointer;
			# the declarator renderer special-cases void-like placeholders accordingly.
			self.warnings.append(f"unknown Vulkan/native type '{name}', using usize")
			return "usize"

		category = node.get("category")
		if category == "handle":
			kind = self._handle_kind(name)
			if kind == "dispatchable":
				return f"{name}_T*?"
			# Stable 64-bit scalar representation. Vulkan non-dispatchable handles are
			# uint64_t on 32-bit builds and pointer-sized 64-bit values on mainstream
			# 64-bit ABIs; u64 preserves the C ABI representation across both cases.
			return "u64"
		if category == "enum":
			return name
		if category in {"struct", "union"}:
			return name
		if category == "funcpointer":
			return self._funcpointer_type(node)
		if category in {"basetype", "bitmask"}:
			dep = (node.findtext("type") or node.get("requires") or "").strip()
			if dep:
				return self._base_type(dep, stack)
			return "u32"
		return "usize"

	def _funcpointer_type(self, node: ET.Element) -> str:
		proto = node.find("proto")
		if proto is None:
			return "fn*() -> void"
		ret = self._render_decl(proto, is_return=True)
		params = [self._render_decl(p)[1] for p in node.findall("param")]
		return f"fn*({', '.join(params)}) -> {ret[1]}"

	def _render_decl(self, node: ET.Element, is_return: bool = False) -> tuple[str, str]:
		base = (node.findtext("type") or "void").strip()
		name = (node.findtext("name") or "").strip()
		all_text = "".join(node.itertext())
		name_pos = all_text.find(name) if name else len(all_text)
		before_name = all_text[:name_pos]
		type_pos = before_name.find(base)
		after_type = before_name[type_pos + len(base):] if type_pos >= 0 else before_name
		pointer_depth = after_type.count("*")

		mapped = self._base_type(base)

		# Native opaque placeholders such as Display/wl_display are modeled as void;
		# once a pointer is applied they become void*, matching the native ABI.
		if pointer_depth:
			if mapped == "void":
				mapped = "void"
			# Dispatchable Vulkan handles already contain one pointer indirection.
			handle_kind = self._handle_kind(base)
			if handle_kind == "dispatchable":
				mapped = f"{base}_T" + ("*" * (pointer_depth + 1)) + "?"
			elif mapped.startswith("fn*("):
				# Vulkan callback typedefs are already pointer types. Extra pointer
				# indirection is extremely uncommon; preserve it as raw pointer if seen.
				if pointer_depth > 0:
					mapped = "void" + ("*" * pointer_depth) + "?"
			else:
				mapped = mapped.rstrip("?") + ("*" * pointer_depth) + "?"
		else:
			if self._handle_kind(base) == "dispatchable":
				mapped = f"{base}_T*?"

		# Fixed arrays belong to fields, not command return values.
		if not is_return and name:
			suffix = all_text[name_pos + len(name):]
			dims = re.findall(r"\[\s*([^\]]+)\s*\]", suffix)
			for dim in dims:
				dim = dim.strip()
				if dim.isdigit():
					count = int(dim)
				else:
					count = self._constant_int(dim)
				if count is None or count <= 0:
					self.warnings.append(f"cannot resolve array length '{dim}' on {name}; using length 1")
					count = 1
				mapped = mapped.rstrip("?") + f"[{count}]"

		return name, mapped

	def _enum_entries(self, name: str) -> list[tuple[str, int]]:
		group = self.enum_groups.get(name)
		raw_entries: list[tuple[ET.Element, int | None]] = []
		if group is not None:
			raw_entries.extend((e, None) for e in group.findall("enum"))
		raw_entries.extend(self.enum_extensions.get(name, []))
		values: dict[str, int] = {}
		aliases: list[tuple[str, str]] = []
		for e, ext_number in raw_entries:
			ename = e.get("name")
			if not ename or not self._api_allows(e):
				continue
			if e.get("alias"):
				aliases.append((ename, e.get("alias") or ""))
				continue
			value = enum_numeric_value(e, ext_number)
			if value is not None:
				values.setdefault(ename, value)
		unresolved = aliases[:]
		for _ in range(len(unresolved) + 1):
			next_round = []
			progress = False
			for ename, target in unresolved:
				if target in values:
					values.setdefault(ename, values[target])
					progress = True
				else:
					next_round.append((ename, target))
			unresolved = next_round
			if not progress:
				break
		return list(values.items())

	def _enum_underlying(self, name: str) -> str:
		group = self.enum_groups.get(name)
		if group is not None and group.get("type") == "bitmask":
			return "u64" if group.get("bitwidth") == "64" else "u32"
		return "i32"

	def _command(self, requested_name: str) -> Command | None:
		node = self._command_node(requested_name)
		if node is None:
			self.warnings.append(f"command '{requested_name}' not found in registry")
			return None
		proto = node.find("proto")
		if proto is None:
			return None
		_, ret = self._render_decl(proto, is_return=True)
		params: list[tuple[str, str]] = []
		first_base = None
		for p in node.findall("param"):
			base = (p.findtext("type") or "").strip()
			if first_base is None:
				first_base = base
			pname, ptype = self._render_decl(p)
			params.append((pname, ptype))
		return Command(requested_name, ret, params, first_base)

	def generate(self) -> str:
		self.select_api()
		lines: list[str] = []
		emit = lines.append
		emit("// Generated by scripts/vkgen.py from Khronos vk.xml. DO NOT EDIT.")
		emit(f"// Vulkan core {self.api_version[0]}.{self.api_version[1]} + VK_KHR_surface + VK_KHR_swapchain" +
			 (f" + WSI({', '.join(sorted(self.platforms))})" if self.platforms else ""))
		emit("")

		# Dispatchable handle pointees first.
		handles = []
		for name in sorted(self.required_types):
			if self._handle_kind(name) == "dispatchable":
				handles.append(name)
		for name in handles:
			emit("[Opaque]")
			emit(f"struct {name}_T {{")
			emit("}")
			emit("")

		# ABI enum/flag-bit declarations.
		enum_names = []
		for name in sorted(self.required_types):
			target = self._resolve_alias_name(name)
			node = self.types_by_name.get(target)
			if node is not None and node.get("category") == "enum" and target not in enum_names:
				enum_names.append(target)
		for name in enum_names:
			underlying = self._enum_underlying(name)
			emit("[Layout(.C)]")
			emit(f"enum {name} : {underlying} {{")
			entries = self._enum_entries(name)
			for i, (ename, value) in enumerate(entries):
				comma = "," if i + 1 < len(entries) else ""
				if underlying == "u64" and value < 0:
					continue
				emit(f"    {ename} = {value}{comma}")
			emit("}")
			emit("")

		# Structs/unions. Alias structs are rendered through their canonical target.
		aggregates: list[str] = []
		for name in sorted(self.required_types):
			target = self._resolve_alias_name(name)
			node = self.types_by_name.get(target)
			if node is not None and node.get("category") in {"struct", "union"} and target not in aggregates:
				aggregates.append(target)
		# Dependency-friendly stable ordering; recursive dependencies are pointers, so
		# the compiler can still resolve all declarations from the global source graph.
		for name in aggregates:
			node = self.types_by_name[name]
			kind = node.get("category")
			emit("[Layout(.C)]")
			emit(f"{kind} {name} {{")
			for member in node.findall("member"):
				mname, mtype = self._render_decl(member)
				if not mname:
					continue
				emit(f"    var {mname}: {mtype};")
			emit("}")
			emit("")

		commands: list[Command] = []
		for name in sorted(self.required_commands):
			c = self._command(name)
			if c is not None:
				commands.append(c)

		global_cmds = [c for c in commands if c.name in GLOBAL_COMMANDS]
		instance_cmds = [c for c in commands if c.name not in GLOBAL_COMMANDS and c.first_base_type not in DEVICE_FIRST_TYPES]
		# vkGetDeviceProcAddr is loaded through instance dispatch even though its first param is VkDevice.
		gdpa = next((c for c in commands if c.name == "vkGetDeviceProcAddr"), None)
		if gdpa is not None and gdpa not in instance_cmds:
			instance_cmds.append(gdpa)
		device_cmds = [c for c in commands if c.name not in GLOBAL_COMMANDS and c.first_base_type in DEVICE_FIRST_TYPES and c.name != "vkGetDeviceProcAddr"]

		self._emit_dispatch_struct(lines, "VulkanGlobalDispatch", global_cmds)
		self._emit_dispatch_struct(lines, "VulkanInstanceDispatch", instance_cmds)
		self._emit_dispatch_struct(lines, "VulkanDeviceDispatch", device_cmds)

		# Portable loader entry points.
		emit("when (target.os == .windows) {")
		emit("    [NativeImport(\"LoadLibraryA\")]")
		emit("    extern fn vulkan_platform_open(name: char8*) -> void*;")
		emit("")
		emit("    [NativeImport(\"GetProcAddress\")]")
		emit("    extern fn vulkan_platform_symbol(library: void*, name: char8*) -> void*;")
		emit("")
		emit("    [NativeImport(\"FreeLibrary\")]")
		emit("    extern fn vulkan_platform_close(library: void*) -> i32;")
		emit("")
		emit("    fn vulkan_open_loader() -> void* {")
		emit("        return vulkan_platform_open(c\"vulkan-1.dll\");")
		emit("    }")
		emit("}")
		emit("else {")
		emit("    [NativeImport(\"dlopen\")]")
		emit("    extern fn vulkan_platform_open(name: char8*, flags: i32) -> void*;")
		emit("")
		emit("    [NativeImport(\"dlsym\")]")
		emit("    extern fn vulkan_platform_symbol(library: void*, name: char8*) -> void*;")
		emit("")
		emit("    [NativeImport(\"dlclose\")]")
		emit("    extern fn vulkan_platform_close(library: void*) -> i32;")
		emit("")
		emit("    fn vulkan_open_loader() -> void* {")
		emit("        return vulkan_platform_open(c\"libvulkan.so.1\", 2);")
		emit("    }")
		emit("}")
		emit("")
		emit("fn vulkan_close_loader(library: void*) -> void {")
		emit("    if (library != null) { vulkan_platform_close(library); }")
		emit("}")
		emit("")

		gipa_type = next((c.fn_type for c in global_cmds if c.name == "vkGetInstanceProcAddr"), "fn*(VkInstance_T*?, char8*?) -> fn*() -> void")
		emit(f"fn vulkan_load_gipa(library: void*) -> {gipa_type} {{")
		emit("    unsafe {")
		emit(f"        return vulkan_platform_symbol(library, c\"vkGetInstanceProcAddr\") as {gipa_type};")
		emit("    }")
		emit("}")
		emit("")

		emit(f"fn vulkan_load_global(gipa: {gipa_type}, table: VulkanGlobalDispatch) -> bool {{")
		for c in global_cmds:
			if c.name == "vkGetInstanceProcAddr":
				emit("    table.vkGetInstanceProcAddr = gipa;")
			else:
				emit(f"    unsafe {{ table.{c.name} = gipa(null, c\"{c.name}\") as {c.fn_type}; }}")
		essential = [c.name for c in global_cmds if c.name in {"vkGetInstanceProcAddr", "vkCreateInstance", "vkEnumerateInstanceExtensionProperties", "vkEnumerateInstanceLayerProperties"}]
		emit("    return " + " && ".join(f"table.{n} != null" for n in essential) + ";" if essential else "    return true;")
		emit("}")
		emit("")

		instance_handle = "VkInstance_T*?" if "VkInstance" in self.required_types else "void*?"
		emit(f"fn vulkan_load_instance(gipa: {gipa_type}, instance: {instance_handle}, table: VulkanInstanceDispatch) -> bool {{")
		for c in instance_cmds:
			emit(f"    unsafe {{ table.{c.name} = gipa(instance, c\"{c.name}\") as {c.fn_type}; }}")
		essential_instance = [n for n in ("vkDestroyInstance", "vkEnumeratePhysicalDevices", "vkCreateDevice", "vkGetDeviceProcAddr") if any(c.name == n for c in instance_cmds)]
		emit("    return " + " && ".join(f"table.{n} != null" for n in essential_instance) + ";" if essential_instance else "    return true;")
		emit("}")
		emit("")

		if gdpa is not None:
			device_handle = "VkDevice_T*?" if "VkDevice" in self.required_types else "void*?"
			emit(f"fn vulkan_load_device(gdpa: {gdpa.fn_type}, device: {device_handle}, table: VulkanDeviceDispatch) -> bool {{")
			for c in device_cmds:
				emit(f"    unsafe {{ table.{c.name} = gdpa(device, c\"{c.name}\") as {c.fn_type}; }}")
			essential_device = [n for n in ("vkDestroyDevice", "vkGetDeviceQueue", "vkQueueSubmit", "vkDeviceWaitIdle") if any(c.name == n for c in device_cmds)]
			emit("    return " + " && ".join(f"table.{n} != null" for n in essential_device) + ";" if essential_device else "    return true;")
			emit("}")
			emit("")

		return "\n".join(lines)

	@staticmethod
	def _emit_dispatch_struct(lines: list[str], name: str, commands: list[Command]) -> None:
		# Dispatch tables are Cyber-owned mutable state, not Vulkan ABI aggregates.
		# A class preserves mutations when passed to loader helpers and avoids
		# accidentally copying a table full of function pointers by value.
		lines.append(f"class {name} {{")
		if not commands:
			lines.append("    pub var reserved: void*?;")
		else:
			for c in sorted(commands, key=lambda x: x.name):
				lines.append(f"    pub var {c.name}: {c.fn_type};")
		lines.append("}")
		lines.append("")


def parse_c_integer(text: str) -> int | None:
	text = text.strip()
	# Strip common casts/suffixes and one layer of parentheses.
	text = re.sub(r"\(\s*(?:u?int(?:8|16|32|64)_t|Vk\w+)\s*\)", "", text)
	text = text.strip("() ")
	text = re.sub(r"(?i)(ULL|LLU|UL|LU|LL|U|L)$", "", text)
	try:
		return int(text, 0)
	except ValueError:
		return None


def enum_numeric_value(e: ET.Element, extension_number: int | None) -> int | None:
	if e.get("value") is not None:
		return parse_c_integer(e.get("value") or "")
	if e.get("bitpos") is not None:
		try:
			return 1 << int(e.get("bitpos") or "0")
		except ValueError:
			return None
	if e.get("offset") is not None:
		try:
			extno = int(e.get("extnumber") or extension_number or 0)
			offset = int(e.get("offset") or "0")
		except ValueError:
			return None
		if extno <= 0:
			return None
		value = 1_000_000_000 + (extno - 1) * 1000 + offset
		if e.get("dir") == "-":
			value = -value
		return value
	return None


def parse_api(text: str) -> tuple[int, int]:
	m = re.fullmatch(r"(\d+)\.(\d+)", text.strip())
	if not m:
		raise argparse.ArgumentTypeError("API version must look like 1.0, 1.1, 1.2, 1.3, or 1.4")
	return int(m.group(1)), int(m.group(2))


def main(argv: list[str] | None = None) -> int:
	parser = argparse.ArgumentParser(description="Generate Cyber Vulkan raw bindings from Khronos vk.xml")
	parser.add_argument("registry", type=Path, help="path to Khronos Vulkan vk.xml")
	parser.add_argument("-o", "--output", type=Path, required=True, help="output .cyber file")
	parser.add_argument("--api", type=parse_api, default=(1, 4), help="maximum Vulkan core version (default: 1.4)")
	parser.add_argument("--platform", action="append", choices=sorted(PLATFORM_EXTENSION), default=[], help="enable WSI platform extension (repeatable)")
	args = parser.parse_args(argv)

	if not args.registry.is_file():
		parser.error(f"registry file does not exist: {args.registry}")
	root = ET.parse(args.registry).getroot()
	gen = VulkanGenerator(root, args.api, set(args.platform))
	output = gen.generate()
	args.output.parent.mkdir(parents=True, exist_ok=True)
	args.output.write_text(output, encoding="utf-8")
	print(f"Generated {args.output} ({len(output.splitlines())} lines)")
	if gen.warnings:
		unique = list(dict.fromkeys(gen.warnings))
		print(f"Warnings: {len(unique)}", file=sys.stderr)
		for warning in unique[:50]:
			print(f"  - {warning}", file=sys.stderr)
		if len(unique) > 50:
			print(f"  ... {len(unique)-50} more", file=sys.stderr)
	return 0


if __name__ == "__main__":
	raise SystemExit(main())
