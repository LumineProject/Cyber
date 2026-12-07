# Cyber: numeric literal inference and integer overflow diagnostics

This document describes the source changes introduced after the P0 baseline.

## Literal inference

| Source | Type without expected numeric type | Contextual behavior |
|---|---|---|
| `2` | `i32` when representable; `i64`/`u64` for larger integers | Adopts expected numeric type when representable; for example `let x: i8 = 2` |
| `2.0` | `f64` | Can adopt an explicitly expected `f32`/`f64` |
| `2.0f` or `2f` | `f32` | Explicit suffix wins |
| `2i32`, `2u8`, `2f64` | Explicit type | Explicit suffix wins; incompatible assignments remain errors |

The numeric context propagates into arithmetic and array literal elements. The previous P0 global array example now works as:

```cyber
var samples: i32[3] = [2, 4, 6];
var tiny: i8 = 2;
var doublePrecision = 2.0;
var singlePrecision = 2.0f;
```

Out-of-range explicit initializers are rejected; numeric literal suffixes do not silently cast existing typed values.

## Integer overflow

By default the compiler emits `CY2201` warnings for operations whose inferred ranges may exceed the target type. Warnings do not change runtime integer semantics. For example:

```cyber
fn bump(x: i8) -> i8 { return x + 1; }

fn main() -> i32 {
    var x: i8 = 127;
    x -= 2;
    let result: i8 = bump(x); // no warning: bump receives 125, returns 126
    return result as i32;
}
```

The range pass is a **bounded, conservative interval analysis**, tracking local assignments, integer arithmetic, simple `if` conditions, branch joins, loop-carried mutations and **direct unambiguous calls** into user-code functions. It can preserve a narrowed argument interval through several direct calls. Unresolved/ambiguous call contexts, exported entry points, recursion, `unsafe`, `ref/out` and loop backedges are widened as necessary. This is a static warning mechanism, not a formally complete whole-program proof of absence of overflow. The diagnostic can be imprecise; code that manipulates aliases, complex data structures, or arithmetic in unsupported AST patterns can require further analysis support.

`CY2201` is a **warning**. In ordinary code an operation that can overflow still compiles. To opt into checked runtime behavior, add a lexical block or expression:

```cyber
checked {
    x += 1;        // traps before signed/unsigned integer overflow
}
unchecked {
    x += 1;        // permits normal wraparound; suppresses CY2201 in this scope
}
let y: i8 = checked(x + 1);
let z: i8 = unchecked(x + 1);
```

Checked integer operations handled in Low IR: signed and unsigned `+`, `-`, `*`, `/`, `%`, unary `-`, and their matching compound assignments / applicable increment/decrement paths. Division by zero and `MIN / -1` trap. Checked guards are part of the emitted Low IR and therefore apply to both Lumine and LLVM native backends. A `checked` scope affects operations within that lexical scope, **not** the bodies of called functions. An inner `unchecked` scope can override an outer `checked` scope and vice versa.

During compile-time constant evaluation, `checked(...)` reports an error when the computed integer value exceeds the expected representable range, including arithmetic with resolved scalar named constants; `unchecked(...)` requests wraparound and suppresses the corresponding constant overflow warning. Generic numeric conversions, floats and pointer arithmetic are outside the current checked-overflow guard set.

## Compilation and verification

The source patch adds compiler regression tests for parsing and typing, interprocedural interval propagation, warning reporting, runtime checked/unchecked behavior in LumineVM, and compile-time constant diagnostics. Run on a machine with the repository's .NET 10 SDK:

```sh
dotnet build LumineRuntime.slnx -c Release
dotnet run --project tests/Cyber.Compiler.Tests -c Release
```

**Validation limitation:** the source archive was assembled in an environment without .NET 10 SDK. Full C# build, LumineVM execution of the new tests, and native backend regression testing remain unverified and are required before shipping this compiler build.
