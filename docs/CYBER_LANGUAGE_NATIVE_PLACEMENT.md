# Cyber: native storage placement and extended atomic compare-exchange

This change affects **Cyber's source language, semantic lowering, Low IR and LLVM backend**. It does not introduce runtime or platform components.

## Attributes on native scalar globals

```cyber
[Section(".data.fast")]
[Align(64)]
var shared: u32 = 0u32;

[Section(".rodata.tables")]
[Align(16)]
let mask: u32 = 255u32;

[ThreadLocal]
[Align(64)]
var perThreadCounter: u64 = 0u64;
```

* `[Section("name")]` selects an LLVM object-file section for a **single global or function**. The section name must be a nonempty string literal of up to 255 characters without control characters. Final section availability/meaning depends on the native object format and linker.
* `[Align(N)]` requests alignment in **bytes** for a global or function; `N` must be a compile-time integer power of two, 1–1048576. Global alignment cannot be less than the scalar type's natural ABI alignment, because emitted loads use that alignment; the compiler and LLVM emitter both enforce this. Function alignment is target-dependent and the assembler may impose additional restrictions.
* `[ThreadLocal]` declares a native LLVM **thread-local global**, distinct per thread of execution. It requires a toolchain/runtime that can establish TLS and support thread-local relocations; no automatic TLS initialization is provided by Cyber.
* `var` produces an LLVM `global`, `let` produces LLVM `constant` storage. The compiler refuses assignment to a `let` global.
* All three attributes are native LLVM-only. On a Lumine VM target, the compiler emits an error instead of dropping the attributes silently.
* Per-object placement does not currently apply to compile-time `const`, types, instance fields or local variables. Such uses are rejected. No object-layout changes are implied by these attributes.
* Only scalar module/static fields are supported as globals in this release, consistent with the existing scalar global storage ABI. Aggregate and fixed-array global initializers remain unimplemented. Incremental LLVM emission now keeps a separate object-file unit even when the module contains globals but no functions.

## Attributes on native functions

```cyber
[Section(".text.hot")]
[Align(32)]
fn probe(p: u32*) -> u32 {
    unsafe {
        return Atomic.compareExchangeU32(p, 0u32, 1u32, 3i32, 1i32);
    }
}
```

`[Section]` and `[Align]` also apply to compiled Cyber functions. They survive Low IR generation and incremental/split LLVM codegen. `[ThreadLocal]` on a function is a compile error. These attributes do not change a function's calling convention or its linkage visibility.

## Compare-exchange with independently specified orderings

`Atomic.compareExchangeU32(ptr, expected, desired)` retains its previous behavior: **seq_cst** success and failure.

An optional five-argument form accepts two compile-time memory orders:

```cyber
unsafe {
    // On success: acq_rel; on failure: acquire.
    var old = Atomic.compareExchangeU32(ptr, 0u32, 1u32, 3i32, 1i32);

    // On success: release; on failure: relaxed.
    old = Atomic.compareExchangeU32(ptr, old, 2u32, 2i32, 0i32);
}
```

| Code | Meaning | Valid as failure? |
| --- | --- | --- |
| `0` | relaxed / LLVM monotonic | Yes |
| `1` | acquire | Yes when success is acquire, acq_rel or seq_cst |
| `2` | release | No |
| `3` | acquire-release | No |
| `4` | sequential consistency | Yes only when success is seq_cst |

The failure order must never be stronger than the success order. Orders must be compile-time integers; this is checked by source lowering and again by the Low IR verifier. Existing four-operand Low IR compare-exchange instructions continue to mean `seq_cst/seq_cst`; new order immediates are carried in the extension fields `E/F` with bias encoding, so old instructions are not weakened. All native memory intrinsic calls still require `unsafe` and the existing `sandbox.unsafeMemory` capability.

CAS returns the *previous value*, not a boolean. The caller must compare it with the expected value to detect success. `compareExchange` is strong (no spurious failure) and this release does **not** expose `weak` CAS. The intrinsic is a single operation in LLVM IR.

## Execution environments and limits

Native attributes and atomic operations require `target.runtime=native` and `target.backend=llvm` (including the `freestanding` or `standard` profiles). The `script` profile executes on Lumine VM and deliberately does not emulate TLS, hardware atomics or object-file sections. External backend plugins receive Low IR placement metadata and ordered CAS fields but must implement these features themselves; plugin capability negotiation currently checks opcode support, **not** fine-grained placement features.

The existing Low IR/CYLIB portable serializer encodes only A..D, but cannot serialize atomic opcodes because they are explicitly marked non-portable. Native placement also does not apply to portable CYLIB packing. No existing portable format version is silently changed.

## Validation

```sh
dotnet build LumineRuntime.slnx -c Release
dotnet run --project tests/Cyber.Compiler.Tests -c Release
```

The test suite now includes source→Low IR→LLVM IR checks for placement and CAS orders, invalid attribute diagnostics, VM-target rejection, split compilation and legacy CAS ordering. Standalone Clang parses of equivalent LLVM IR for x86-64 succeeded. In the preparation environment **.NET 10 SDK was not installed**, so the full C# build and regression suite could not be run; do not treat the patch as build-certified until these commands pass.

## Not yet implemented

This patch is an incremental language/compiler upgrade, not a claim of C/C++ feature parity. Still outstanding are first-class `volatile` type qualifiers, fixed-array and aggregate global storage, C ABI packed/aligned struct-field layouts, additional calling conventions, portable TLS, LTO and fully integrated native-library ABI checks.
