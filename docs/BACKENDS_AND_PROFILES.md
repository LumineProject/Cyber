# Cyber compiler: 3 profiles, external backends and freestanding linker (v1)

This delivery modifies Cyber Compiler / Cyber Build only. **CyberOS is intentionally not implemented.**

## Language profiles

`language.profile` has exactly three public values. `cyber new Device --runtime native --profile freestanding` creates a freestanding template:

| Profile | Execution environment | Target |
| --- | --- | --- |
| `freestanding` | firmware, kernels, drivers, bare metal, no required hosted OS or standard library | `target.runtime=native`, `target.freestanding=true` |
| `standard` | normal native programs/libraries for hosted OSes | `target.runtime=native` |
| `script` | LumineVM bytecode (optionally JIT inside Lumine host) | `target.runtime=lumine`, `target.backend=lumine` |

`language.arrays`, `language.strings` and `language.implicitModules` remain configurable **within** each profile. They are no longer an independent `custom` profile. `sandbox.profile` still independently determines security capabilities; `script` by itself is NOT a sandbox. For untrusted script execution, configure a restricted sandbox and a restrictive Lumine host policy.

Backward compatibility: old projects explicitly using `language="freestanding"` with `target="lumine"` are migrated internally to `script` with C-string/pointer desugaring; old native projects using freestanding language bindings without explicit `target.freestanding` are upgraded to freestanding native builds. Existing `language.profile="custom"` needs migration to one of the three profiles; the custom binding settings remain available.

## Backend extension protocol v1

The built-in backends remain `llvm` and `lumine`. An *additional* native backend can be declared by a custom name and `target.backendPlugin`, e.g.:

```json
{
  "schemaVersion": 1,
  "name": "VendorDevice",
  "root": "main.cyber",
  "language": "freestanding",
  "target": {
    "runtime": "native",
    "backend": "vendor-dsp",
    "triple": "vendor32-none-elf",
    "endian": "little",
    "pointerBits": 32,
    "freestanding": true,
    "backendPlugin": {
      "executable": "tools/vendor-backend",
      "arguments": [],
      "timeoutSeconds": 120,
      "supportedTriples": ["vendor32-none-elf"],
      "supportedProfiles": ["freestanding"]
    }
  }
}
```

`executable` can be an absolute path, a path relative to the project folder, or a tool name on `PATH`. Other executable arguments are separate strings; they never go through a shell. Do not load untrusted plugins: a backend is an executable with the same operating-system privileges as the compiler. `pointerBits` supports 32 or 64 for out-of-table architectures. If Cyber cannot infer endianness, supply `endian` explicitly.

The compiler runs the plugin **twice**:

1. `<executable> <arguments...> --cyber-backend-info`: stdout must contain one JSON object describing its capabilities.
2. `<executable> <arguments...> --cyber-backend-compile <request.json>`: write exactly the output artifact specified by the request; return exit code 0 only on success.

Example handshake:

```json
{
  "protocolVersion": 1,
  "id": "vendor-dsp",
  "supportedProfiles": ["freestanding"],
  "supportedTriples": ["vendor32-none-elf"],
  "pointerBits": 32,
  "endian": "little",
  "supportedOpcodes": ["Const", "Move", "Add", "Return"]
}
```

The handshake must match the selected backend ID, profile, target triple, pointer width, byte order and *every Low IR opcode used by the module*. Unsupported operations are rejected before invoking the backend's compilation action. The backend may report finer-grained restrictions itself (ABI, instruction size, calling conventions, etc.).

`request.json` has `protocolVersion`, `backendId`, `profile`, `projectFile`, `projectRoot`, `outputPath`, `outputType`, `libraryKind`, `optimization`, `lowIrPath`, `target` (`triple`, `Cpu`, `Features`, `Endian`, `pointerBits`, `Freestanding`, `Sysroot`) and `link` (`LinkerScript`, `EntrySymbol`, `Driver`, `Tool`, `Script`, `MapFile`, `NoStandardLibrary`, `SearchPaths`, `Libraries`, `Arguments`, `packageInputs`). The entire `CyberLowModule` is serialized to `lowIrPath` with `System.Text.Json` and string enum names; `Low IR v1` defines fields from the public `CyberLowModule` and related record types under `src/Cyber.Compiler/Lowering`. All paths are absolute except tool names and explicitly supplied options.

Both the manifest and request are versioned; the compiler rejects unsupported versions instead of silently interpreting differently structured IR. The plugin is **not** allowed to ask the compiler to bypass semantic checks. Packages containing native CYLIB object/archive payloads are materialized and forwarded via `link.packageInputs`.

**Scope of v1:** out-of-process, project-configured native backend, compiler-side checks, binary/library output contract. No in-process DLL hot-loading, stable shared-memory ABI, cross-architecture CYLIB binary packaging via `pack-native-library`, nor guarantee that vendor backend implements all Cyber language features. Inline asm and C ABI behavior must be supported by the vendor backend. Existing C/C++ source compilation and the built-in native packer still require LLVM.

There is a working **limited** example in `examples/backend-plugin/`: Python tool `toy_c_backend.py` consumes selected Low IR opcodes, generates a small C program and invokes Clang for the host platform. It is a protocol demonstration, not a full backend. Execute `cyberc build examples/backend-plugin/Example.cyberproj` once you have built the .NET compiler and installed Python and Clang. `cyberc run` then also runs the resulting native executable; it must target the host OS for this command.

## Freestanding linking

Freestanding and other native projects can continue to use `target.linkerScript`, `target.entrySymbol`, `target.archiverTool` and `link.assemblySources`. New `link` options provide finer control:

```json
{
  "schemaVersion": 1,
  "name": "Firmware",
  "root": "main.cyber",
  "outputType": "executable",
  "output": "bin/Firmware.elf",
  "language": "freestanding",
  "target": {
    "runtime": "native", "backend": "llvm",
    "triple": "thumbv7em-none-eabi", "cpu": "cortex-m4",
    "freestanding": true
  },
  "link": {
    "driver": "direct",
    "tool": "ld.lld",
    "script": "linker/memory.ld",
    "entrySymbol": "Reset_Handler",
    "assemblySources": ["startup/startup.s"],
    "searchPaths": ["vendor/libs"],
    "libraries": ["vendor/libs/hal.a"],
    "arguments": ["--gc-sections"],
    "mapFile": "bin/Firmware.map",
    "formats": ["elf", "bin", "hex"],
    "objcopyTool": "llvm-objcopy"
  }
}
```

- `link.driver="clang"` (default) invokes a Clang-compatible driver; `link.tool` can override the driver executable.
- `link.driver="direct"` invokes `ld.lld` (or `link.tool`) directly with object files and `-T`, `-e`, `-Map`, `-L`, `-l` arguments. It does not pass Clang-only arguments to the linker.
- `link.script` supersedes `target.linkerScript`; `link.entrySymbol` supersedes `target.entrySymbol`.
- `link.formats` accepts `elf`, `bin`, `hex`. It requires an `.elf` executable output. The compiler invokes `llvm-objcopy` (or `link.objcopyTool`) to produce `.bin`/`.hex` alongside `.elf`, and verifies that the generated files exist.
- `link.noStandardLibrary` defaults to `true` under freestanding with the Clang driver and can be overridden; direct `ld` never introduces the C runtime automatically.
- `link.assemblySources` compiles conditional `.s/.S/.asm` startup and assembly alongside Cyber code. The linker script participates in the incremental link fingerprint, so changing its contents forces relinking.

Linker syntax and options are controlled by the chosen tool (GNU ld/LLD-compatible examples above). Vendor-specific linker scripts are *not* interchangeable between all architectures/linkers. A freestanding ELF is not automatically bootable/flashable: proper startup, vector table, hardware linker layout, ABI, and board-specific drivers remain the responsibility of the application/SDK.

## Running checks

`dotnet build LumineRuntime.slnx -c Release` and `dotnet run --project tests/Cyber.Compiler.Tests -c Release` run the compiler and regression tests on machines with .NET 10 SDK. Independently, `python3 scripts/test-backend-plugin.py` exercises the example backend process, compile request and host Clang output.

## Explicitly excluded

No CyberOS kernel, bootloader, user-mode process runtime, distribution image, hardware drivers or safety-certified firmware is shipped in this change.
