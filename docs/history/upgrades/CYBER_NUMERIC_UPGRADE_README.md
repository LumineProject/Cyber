# Cyber — contextual numeric types, checked/unchecked, range diagnostics

Scope: compiler and its tests only. No operating-system changes and no P1/P2 changes.

Based on the previous Cyber P0 source tree.

* Unsuffixed integer literals are contextually typed, including fixed global array elements; `2` defaults to `i32` if uncontextualized and representable, `2.0` defaults to `f64`, and `2.0f` is explicitly `f32`.
* Added `checked { ... }`, `unchecked { ... }`, `checked(expr)`, `unchecked(expr)` AST/parser/lowering forms, including transform pass support.
* LLVM- and Lumine-compatible checked integer arithmetic guards are emitted into shared Low IR before potentially overflowing operations.
* Added diagnostic `CY2201` for potential integer overflow using local control-flow intervals and direct call-site-sensitive function arguments. Explicit unchecked scopes suppress this warning.
* Improved constant checking for named `const` operands and nested expressions; overflow in `checked` constant evaluation is an error.
* Extended smoke/regression tests in `tests/Cyber.Compiler.Tests/Program.cs`.

Detailed semantics and remaining analyzer limitations: `docs/CYBER_NUMERIC_TYPES_AND_OVERFLOW.md`.

## Verification

Archive integrity and modified-source consistency checked. No .NET 10 SDK available in the execution environment; *full build and tests are not claimed to have passed*.

```sh
dotnet build LumineRuntime.slnx -c Release
dotnet run --project tests/Cyber.Compiler.Tests -c Release
```
