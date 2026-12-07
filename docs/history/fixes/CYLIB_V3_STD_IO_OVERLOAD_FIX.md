# CYLIB v3: std/io ByteSwap overload resolution fix

## Reproduced diagnostic

`build-stdlib.ps1 -Configuration Release -Clean` reaches the `std/io` module,
then fails on `io.cyber` lines 301, 313 and 324:

```
Call to 'BitOperations.ByteSwap' is ambiguous between:
  BitOperations.ByteSwap(u16), BitOperations.ByteSwap(u64), BitOperations.ByteSwap(u32)
```

The type mismatch `expected U16/U32/U64, got I32` is secondary: after the
ambiguous call, the compiler emits a fallback expression of type `I32`.

## Root cause

Overload ranking inferred the declared return types of unqualified nested
calls and instance methods, but not static qualified methods such as
`BinaryPrimitives.ReadUInt16LittleEndian(source)`. Consequently all three
`BitOperations.ByteSwap` candidates received an equal fallback score.

## Changes

- `src/Cyber.Compiler/Compilation/CyberLowCompilation.cs`: infer results of
  static qualified calls before ranking outer overloads; honor source-file
  ownership, import aliases, and visibility; keep the inference side-effect-free.
- `stdlib/src/io.cyber`: three endian reader implementations now use explicitly
  typed intermediate locals (`u16`, `u32`, `u64`) before calling `ByteSwap`.
- `tests/Cyber.Compiler.Tests/Program.cs`: regression for nested static calls
  selecting among three numeric overloads.
- `tests/Cyber.Diagnostics.Comprehensive.Tests/fixtures/corpus_std_16_io/main.cyber`:
  synchronize the `std/io` test fixture with the source module.

No change to project sources (e.g. CyberVulkan) or numeric conversion safety.
CY2101 / CY2102 warnings are warnings and do not stop stdlib packaging.
The CYLIB v3 build script publishes nothing if any stdlib module fails.

## Install

Unpack `Cyber-CYLIB-v3-IO-OverloadFix-Changed-Files.zip` into your existing
`D:\Lumine\LumineRuntime` preserving the paths and overwriting those four files.

PowerShell:

```powershell
cd D:\Lumine\LumineRuntime

.\build-stdlib.ps1 -Configuration Release -Clean
dotnet run --project tests/Cyber.Compiler.Tests -c Release
```

To test the CLI after successful stdlib packaging:

```powershell
dotnet build src/Cyber.Build -c Release
.\build-stdlib.ps1 -Configuration Release -SkipCompilerBuild -Clean
```

## Verification limits

This patch was reviewed for source consistency and ZIP integrity. The current
execution environment does not include the .NET 10 SDK, so the new test and
the full 29-module stdlib build must be run on the user's Windows machine.
Subsequent modules may expose additional diagnostics once `std/io` passes.
