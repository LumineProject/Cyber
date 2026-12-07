# CYLIB v3 / IRBC v5 — semantic overload identities

## Regression

`build-stdlib.ps1 -Configuration Release -Clean` successfully packaged `std/io`
but then failed while packaging `std/compression`:

```
cylib://std/io: error: CYLIB overload 'BinaryPrimitives.Require' is ambiguous inside IRBC 'std/io'.
```

`BinaryPrimitives.Require(Span<u8>, usize)` and
`BinaryPrimitives.Require(ReadOnlySpan<u8>, usize)` have distinct Cyber parameter
types, but both lower to `(Ptr, U64)` on a 64-bit target. The old IRBC v4
lookup matched only `DisplayName + Low ABI`, so two IR functions matched the
same declaration.

## Fix

- IRBC is now **v5**, while the outer CYLIB format remains **v3**.
- Every normal IR function carries an `OverloadKey` based on resolved semantic
  parameter type identities and `in/ref/out/move` passing modes. The existing
  `DisplayName`, module source path, and Low ABI are retained.
- The IRBC string table, encoder, decoder, loader validation, and Python binary
  auditor are updated to persist/check the new key.
- `TryResolvePrecompiledFunction` and the transitive CYLIB IR relocation logic
  match the full semantic key instead of treating all `Ptr` parameters as
  equivalent. IR function slots cannot be reused on Low ABI alone.
- A regression test packs two overloads with distinct pointer parameter types
  (identical Low ABI), imports their package, and packs a dependent module.
- No change to CyberVulkan or user application sources is required.

The change is **intentionally incompatible** with IRBC v4, as requested for
pre-1.0 development. All CYLIBs must be rebuilt with the updated compiler.

## Install and run on Windows (requires .NET 10 SDK)

Extract the changed-file patch into `D:\Lumine\LumineRuntime`, keeping
relative paths, then execute:

```powershell
cd D:\Lumine\LumineRuntime
.\build-stdlib.ps1 -Configuration Release -Clean
dotnet run --project tests/Cyber.Compiler.Tests -c Release
dotnet build src/Cyber.Build -c Release
.\build-stdlib.ps1 -Configuration Release -SkipCompilerBuild -Clean
```

The builder uses a temporary staging directory and publishes no replacement
stdlib when any module fails. The rebuilt libraries, not the old packaged
`.cylib` files, must be used to run a consuming project.

## Verification status

The Python auditor passes syntax checking and the patch/archive is checked for
completeness. A .NET SDK is **not available in this environment**, so the new
C# regression and compilation of all 29 stdlib modules are **not yet executed**.
Other independent semantic/compiler errors may emerge after `std/compression`.
