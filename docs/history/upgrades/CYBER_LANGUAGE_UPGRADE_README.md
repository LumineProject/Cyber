# Cyber language/compiler upgrade — source patch

This archive contains the Cyber compiler source tree with the following incremental language features:

- Native `[Section("...")]` annotations for scalar module/static globals and Cyber functions.
- Native `[Align(N)]` annotations for scalar globals and functions, with compile-time validation.
- Native `[ThreadLocal]` scalar module/static globals (LLVM TLS).
- Immutable `let` globals emitted as `constant`, rather than mutable LLVM `global`.
- Native global-only libraries preserved by incremental LLVM emission; natural type alignment enforced.
- `Atomic.compareExchange{Suffix}(ptr, expected, desired, successOrder, failureOrder)` with compile-time ordering validation. The existing three-argument form remains sequentially consistent.
- Low IR placement metadata, atomic-order extensions and corresponding backend/verifier handling.
- Negative tests for unsupported placement and CAS order combinations, and source-to-LLVM regression fixtures.

The patch is intentionally **restricted to the Cyber language, compiler and tests**. No platform runtime changes or other product components are part of this upgrade.

Detailed contract: `docs/CYBER_LANGUAGE_NATIVE_PLACEMENT.md`.

Example source: `examples/native-placement/`.

## Validation status

Clang successfully compiled standalone LLVM IR fixtures using section/alignment/TLS and compare-exchange with ordered success/failure. The full .NET build and compiler test suite were **not run**, because the current environment has no .NET 10 SDK and cannot download one. The source changes therefore require a local build and regression run before production use:

```sh
dotnet build LumineRuntime.slnx -c Release
dotnet run --project tests/Cyber.Compiler.Tests -c Release
```

## Limitations

This is **not** full language/toolchain completion. Global arrays and aggregate initializers, `volatile` type qualifiers, packed C ABI layouts, arbitrary calling conventions and general-purpose linker/ABI integration still require implementation.
