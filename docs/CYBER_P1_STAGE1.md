# Cyber P1 / first source upgrade — type-level constants, pure CTFE, typed memory

Base: `Cyber_Numeric_Upgrade_Full_Source.zip` (P0 + contextual numeric literals + checked arithmetic). Scope: the **Cyber language/toolchain only**. No operating-system changes.

## 1. Compile-time layout introspection

`sizeof`, `alignof` and `offsetof` now share a single implementation for regular generated expressions **and** `const` evaluation. Results are `usize` and use the target's ABI rather than the compiler host's architecture.

```cyber
[Layout(.C)] [Packed]
struct Packet { var tag: u8; var count: u32; }

const packetBytes: usize = sizeof(Packet);       // 5
const packetAlignment: usize = alignof(Packet);   // 1
const countOffset: usize = offsetof(Packet, "count"); // 1
const wordBytes: usize = sizeof<u16>();            // 2

var staticBuffer: u8[packetBytes + countOffset]; // 6 bytes
```

`sizeof<T>()`, `alignof<T>()` and `offsetof<T>("member")` are also accepted; their generic type argument is a **type syntax**, not a runtime expression. `sizeof(T)` remains supported in a generic body (resolved after specialization). For non-C Cyber objects, `sizeof` describes their existing Low IR value/storage representation, **not** a promised C-compatible object layout. `offsetof` requires a `[Layout(.C)]` struct or union. Layout queries that recursively depend on an unfinished layout are rejected.

Compile-time scalar expressions may now be used as lengths of **fixed global arrays** and **inline C-ABI arrays**; both still require strictly positive lengths and obey the existing 64 MiB storage bound. This is not yet const-generic type parameterization.

## 2. Bounded pure function evaluation (CTFE)

Non-generic `pure fn` with by-value arguments can be called from constant initializers and array-length expressions. The compiler interprets a restricted set of operations:

- literals, named constants and locals; scalar arithmetic, bitwise and comparison operators, casts and ternary conditionals;
- `var`/`let` declarations, local assignments, blocks, `return` and `if`;
- `while` and `for` with bounded execution;
- calls to other eligible `pure fn` declarations and layout queries.

```cyber
pure fn sumTo(n: i32) -> i32 {
    var i: i32 = 0;
    var total: i32 = 0;
    while (i < n) { total += i; i += 1; }
    return total;
}
const sum: i32 = sumTo(4); // 6
```

The interpreter never executes the process/host runtime. It rejects native calls, pointer manipulation, allocation, assembly, unsafe blocks, writes to globals, by-reference arguments and unsupported statements. In this stage, `pure` declarations are not a full verified general-purpose purity/effects system: compile-time interpreter eligibility is checked separately. Calls must be unambiguous by name and arity; no generic CTFE/overload resolution is promised. Maximum call depth: **32**. Maximum steps per outermost interpreted call: **10,000**, including loop iterations. Recursion and runaway loops get diagnostics, not unbounded compilation.

## 3. Typed native atomic and volatile operations

In addition to existing `Atomic.loadU32(...)`, `Atomic.fetchAddI64(...)` and `Volatile.loadF32(...)`, native code supports generic type syntax or inference from `T*`:

```cyber
fn bump(p: u32*) -> u32 {
    unsafe {
        Volatile.store<u32>(p, 1);
        var value = Volatile.load(p);            // infer u32 from u32*
        value = Atomic.fetchAdd<u32>(p, 1, 4);   // SeqCst, returns previous value
        return Atomic.compareExchange(p, value, 2, 3, 1);
    }
}
```

Primitive type validation still enforces integer/pointer atomics, float-compatible volatile access, and the prior legal order combinations. The operation is lowered to exactly the existing Low IR volatile/atomic instructions and LLVM instructions, **not** ordinary non-atomic loads and stores. Dynamic memory order is deliberately unsupported, because LLVM requires a constant order on these operations.

`stdlib/src/atomic.cyber` additionally provides source-owned, non-allocating `AtomicRef<T>` and `VolatileRef<T>` **views** over caller-owned addresses. To use them, rebuild and import `std/atomic`. Order-specific methods use literal order codes; e.g. `LoadAcquire`, `StoreRelease` and `CompareExchangeAcqRel`. These are not an owning `Atomic<T>` object. The pointer must remain valid/aligned for the operation and the platform's atomic ABI. Generic use with unsupported types is a compile error.

Native memory intrinsic constraints are unchanged: `target.runtime=native`, LLVM backend, `sandbox.unsafeMemory=true`, and an explicit `unsafe` scope. LumineVM does not emulate hardware atomics or MMIO.

## 4. Spans

`Span<T>` and `ReadOnlySpan<T>` already existed in `stdlib/src/system.cyber`. This stage hardens their raw-pointer constructors (nonempty null pointers trap), ensures overlapping copies use a memmove-compatible direction for **both** span variants, and adds checked byte-length multiplication before calculating overlap. They remain non-owning views. The user must not outlive the memory they reference.

## 5. Verification and remaining P1 features

Added `Cyber.Compiler.Tests` cases for constant ABI queries, CTFE functions and unsafe/purity/recursive rejection, fixed global lengths and LLVM typed atomic lowering. Source layout passes `python scripts/check-layout.py`. The original distribution accidentally contained a second identical the obsolete compiler-local standard-library directory tree; the full archive removes this duplicate, retaining the canonical `stdlib/src` tree.

**No .NET SDK 10 in the authoring environment:** the project has not passed a complete C# build, VM regression run or new CYLIB packaging run here. On a machine with SDK 10:

```powershell
dotnet build LumineRuntime.slnx -c Release
dotnet run --project tests/Cyber.Compiler.Tests -c Release
./build-stdlib.ps1 -Configuration Release -SkipCompilerBuild
```

This is a **first P1 source patch**, not a claim of completing all P1 items. Still outstanding: true const-generic type parameters, generalized compile-time interpreter, native SIMD/vector Low IR, target address spaces, first-class volatile-qualified reference types, verified lifetime/borrowing for arbitrary spans, optimized `inline`/LTO, and comprehensive end-to-end validation on real target platforms.
