#!/usr/bin/env python3
"""Example *limited* Cyber external backend: Low IR -> generated C -> host clang.

This is not a production backend. It demonstrates the actual v1 protocol with a
small opcode subset. It rejects unsupported functions/entrypoints explicitly.
"""
import json
import subprocess
import sys
from pathlib import Path

BACKEND_ID = "toy-c"
OPS = ["Const", "Move", "Add", "Sub", "Mul", "Return", "Nop"]


def describe():
	return {"protocolVersion": 1, "id": BACKEND_ID,
			"supportedProfiles": ["standard"],
			"supportedTriples": ["host"],
			"pointerBits": 64 if sys.maxsize > 2**32 else 32,
			"endian": sys.byteorder,
			"supportedOpcodes": OPS}


def convert(request):
	ir = json.loads(Path(request["lowIrPath"]).read_text(encoding="utf-8"))
	functions = ir["Functions"]
	index = ir["EntryFunction"]
	if request["outputType"] != "executable" or not (0 <= index < len(functions)):
		raise ValueError("toy-c supports only executables with a defined entrypoint")
	fn = functions[index]
	if fn["ParameterTypes"] or fn["ReturnType"] not in ("I32", "I64"):
		raise ValueError("toy-c supports only zero-argument i32/i64 entry functions")
	if ir["HostImports"] or ir["Globals"] or len(functions) != 1:
		raise ValueError("toy-c has no imports, globals, or cross-function calls")
	lines = ["#include <stdint.h>", "int main(void) {", "  int64_t v[%d] = {0};" % max(len(fn["ValueTypes"]), 1)]
	consts = ir["Constants"]
	for item in fn["Code"]:
		op, a, b, c = item["Op"], item["A"], item["B"], item["C"]
		if op == "Nop":
			continue
		if op == "Const":
			constant = consts[b]
			bits = int(constant["Bits"])
			if bits >= 2**63:
				bits -= 2**64
			lines.append(f"  v[{a}] = INT64_C({bits});")
		elif op == "Move":
			lines.append(f"  v[{a}] = v[{b}];")
		elif op in ("Add", "Sub", "Mul"):
			token = {"Add": "+", "Sub": "-", "Mul": "*"}[op]
			lines.append(f"  v[{a}] = v[{b}] {token} v[{c}];")
		elif op == "Return":
			lines.append(f"  return (int)v[{a}];" if a != -1 else "  return 0;")
		else:
			raise ValueError(f"unsupported Low IR opcode {op}")
	lines.append("}")
	output = Path(request["outputPath"])
	output.parent.mkdir(parents=True, exist_ok=True)
	result = subprocess.run(["clang", "-x", "c", "-", "-o", str(output)],
							input="\n".join(lines), text=True, capture_output=True, check=False)
	if result.returncode:
		raise RuntimeError(result.stderr)


def main():
	if len(sys.argv) == 2 and sys.argv[1] == "--cyber-backend-info":
		print(json.dumps(describe()))
		return 0
	if len(sys.argv) == 3 and sys.argv[1] == "--cyber-backend-compile":
		request = json.loads(Path(sys.argv[2]).read_text(encoding="utf-8"))
		if request["protocolVersion"] != 1 or request["backendId"] != BACKEND_ID:
			raise ValueError("backend protocol/id mismatch")
		convert(request)
		return 0
	print("expected --cyber-backend-info or --cyber-backend-compile REQUEST.json", file=sys.stderr)
	return 2


if __name__ == "__main__":
	try:
		sys.exit(main())
	except (ValueError, RuntimeError, KeyError, IndexError, OSError) as exc:
		print(f"toy-c backend error: {exc}", file=sys.stderr)
		sys.exit(1)
