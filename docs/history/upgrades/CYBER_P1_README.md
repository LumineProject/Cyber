# Cyber P1: language features, stage 1

Source-only patch based on `Cyber_Numeric_Upgrade_Full_Source.zip`. No OS work.

Implemented in source:
- Compile-time `sizeof`, `alignof`, `offsetof` (including generic type syntax) with target ABI semantics and circular-layout rejection.
- Constant-expression lengths for fixed global arrays and C ABI inline arrays.
- Bounded side-effect-free CTFE interpreter for a limited `pure fn` subset (`if`, `while`, `for`, local assignments, return, scalar arithmetic).
- Type-parameterized `Atomic.*<T>` and `Volatile.*<T>` plus inference from `T*`, preserving the current LLVM volatile/atomic lowering.
- Source-owned `stdlib/src/atomic.cyber` with typed non-owning atomic/volatile pointer views.
- Hardened `Span<T>` and `ReadOnlySpan<T>` constructors and overlapping copies.
- Compiler regression test cases and documentation.

Removed an obsolete duplicate standard-library source tree at the obsolete compiler-local standard-library directory; authoritative sources live in `stdlib/src`.

See `docs/CYBER_P1_STAGE1.md` for syntax, constraints, unsupported P1 features, and validation commands.

The environment has no .NET 10 SDK, therefore **build/test success has not been verified**. Apply and validate locally before treating this patch as production-ready.
