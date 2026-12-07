# Cyber Core Upgrade 0.12.0 — source patch

Base: `LumineRuntime_Reorganized_20261025.zip`. Extract the patch over an existing copy of that version, preserving paths and replacing files. Back up your working directory first.

## Changes
- Top-level typed scalar `var` and `let` and non-generic `static var/let`: Low IR `GlobalAddress`, LLVM symbols, VM-local state in Lumine.
- Lumine format v5; updated runtime reads v2-v5, but earlier runtimes cannot open v5 files.
- `import ... as ...` retains existing behavior; an aliased imported public scalar global is addressable. **Full module namespace isolation is NOT implemented.**
- Developer CLI: `cyber new`, `cyber run`, `cyber check`, `cyber test`.
- GitHub Actions build and smoke tests on Windows/Ubuntu; stdlib version sourced from compiler project metadata.
- Regression tests for global isolation, immutable assignment, static fields, invalid IR, memory, template generation.

## Compatibility and limits
Runtime globals support only boolean and numeric scalar values with constant initializers or an implicit zero initializer for typed `var`. References, arrays, managed objects, pointers, dynamic initializers, generic statics, thread-safe access and lifetime management are NOT implemented. CYLIB packaging for modules containing runtime globals intentionally produces a diagnostic until CYLIB storage ABI is versioned. No game-specific code is added to `std`.

## Verification (requires .NET SDK 10; native builds need LLVM/Clang)
```powershell
dotnet build LumineRuntime.slnx -c Release
dotnet run --project tests/Cyber.Compiler.Tests -c Release
dotnet run --project tests/Cyber.Build.Tests -c Release
.\build-stdlib.ps1 -Configuration Release
```

This patch was statically checked, but full .NET compilation and runtime/SDK integration could not be executed in the packaging environment. See `docs/STATUS.md` for the completion matrix.
