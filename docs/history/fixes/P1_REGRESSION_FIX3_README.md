# Cyber P1 regression repair v3

This patch applies on top of **Cyber_P1_Stage1_Repaired_v2** (the previous full source / compiler Fix2), not a clean older P0/P1 installation.

## Regression fixes

1. `CyberLowCompilation.BuildObjectTypes`: Do not create normal object/value-type layouts for `[Layout(.C)]` declarations already registered in `_cAbiTypesByName`. This removes the duplicate `Packet`/`Block` results from `AnalyzeTypeLayouts`, and avoids exporting an incompatible second layout for the same C ABI aggregate.
2. `Parser.ParseExpression`: Raise the precedence of `as` casts from 9 to 13, above binary operators. `computed + packetBytes as i32` now parses as `computed + (packetBytes as i32)`, while `(computed + packetBytes) as i32` preserves the original explicit whole-expression cast.
3. Extend regression tests for cast precedence and unique C ABI layout registration.

## Files changed

- `src/Cyber.Compiler/Compilation/CyberLowCompilation.cs`
- `src/Cyber.Compiler/Syntax/Parser.cs`
- `tests/Cyber.Compiler.Tests/Program.cs`

## Run on Windows

```powershell
dotnet build LumineRuntime.slnx -c Release
dotnet run --project tests/Cyber.Compiler.Tests -c Release
```

The supplied ZIPs are source patches. No .NET SDK is available in the artifact-building environment, so runtime regression success is **not** claimed. The changes are statically checked and the archives are verified for integrity.

### Compatibility

Changing the precedence of unparenthesized `as` expressions can affect existing source that intentionally relies on the old interpretation. To preserve that interpretation, add parentheses: `(a + b) as T`. This is a language parsing fix, not an ABI change.
