# Cyber native systems primitives and runtime hooks (development patch)

This change is in the **Cyber language/compiler**, not the CyberOS kernel. The native LLVM backend exposes MMIO/atomic operations and configurable memory-runtime link symbols. The Lumine VM intentionally does not emulate hardware memory semantics.

## Volatile and MMIO

Use the compiler-owned `Volatile` namespace inside an `unsafe` scope:

```cyber
fn read_status(register: u32*) -> u32 {
    unsafe { return Volatile.loadU32(register); }
}

fn acknowledge(register: u32*) -> void {
    unsafe { Volatile.storeU32(register, 1u32); }
}
```

Supported suffixes are `U8`, `U16`, `U32`, `U64`, `I8`, `I16`, `I32`, `I64`, `Usize`, `Isize`, `Ptr`, `F32`, `F64`. Each access emits **LLVM `load volatile` / `store volatile`**; the compiler's local memory-forwarding cache is invalidated. An untyped (`void*`) address may be used deliberately; for other typed pointers the pointee type must agree. Pointer validity, register width, and alignment are the caller's responsibility. Volatile is not thread synchronization and does not imply atomicity, device-specific bus barriers or CPU cache/coherency configuration.

## Atomic operations

The compiler-owned `Atomic` namespace is available for **native LLVM targets only** inside `unsafe`. Supported suffixes are `U8/U16/U32/U64`, `I8/I16/I32/I64`, `Usize/Isize`, and `Ptr` for load/store/exchange/CAS only. All order arguments must be **compile-time integer expressions**, not runtime variables.

```cyber
fn increment(counter: u32*) -> u32 {
    unsafe {
        var previous = Atomic.fetchAddU32(counter, 1u32, 3i32);
        var current = Atomic.loadU32(counter, 1i32);
        Atomic.fence(4i32);
        return current;
    }
}
```

| Operation | Signature (replace U32 with the appropriate suffix) | Semantics |
| --- | --- | --- |
| `loadU32` | `(ptr, order) -> u32` | LLVM `load atomic` |
| `storeU32` | `(ptr, value, order) -> void` | LLVM `store atomic` |
| `exchangeU32` | `(ptr, value, order) -> u32` | Returns old value |
| `compareExchangeU32` | `(ptr, expected, desired) -> u32` | Returns old value; **seq_cst/seq_cst**; success iff old == expected |
| `fetchAddU32`, `fetchSubU32` | `(ptr, value, order) -> u32` | Returns old value |
| `fetchAndU32`, `fetchOrU32`, `fetchXorU32` | `(ptr, value, order) -> u32` | Returns old value |
| `fence` | `(order) -> void` | LLVM `fence` |

Ordering constants: `0` relaxed (LLVM `monotonic`), `1` acquire, `2` release, `3` acquire-release, `4` sequentially consistent. Loads allow `0/1/4`; stores allow `0/2/4`; RMW operations allow all; fences allow `1/2/3/4`. CAS is currently fixed at seq_cst for both success/failure; this intentionally avoids invalid runtime order combinations. Atomic data must be naturally aligned; unsupported hardware widths may need target helper routines, and such routines must be provided explicitly by the OS. Do not use volatile as a replacement for atomics.

**API status:** these are compiler-recognized intrinsic calls, not ordinary library declarations. They need no import; `Volatile` and `Atomic` are reserved for these native operations. Generic typed wrappers and a first-class `volatile T*` type qualifier have not yet been added.

## Override memory allocation and block operations

Compiler-generated allocations/deallocations and block operations used to link to libc symbols `malloc`, `free`, `memcpy`, `memset`. They now use a project-controlled hook table:

```json
{
  "language": "freestanding",
  "target": {"runtime":"native", "backend":"llvm", "freestanding":true},
  "link": {
    "noStandardLibrary": true,
    "memory": {
      "alloc": "cyber_alloc",
      "free": "cyber_free",
      "copy": "cyber_memcpy",
      "set": "cyber_memset"
    }
  }
}
```

`link.memory` is optional: the default for native freestanding targets is `cyber_alloc/cyber_free/cyber_memcpy/cyber_memset`; hosted builds retain `malloc/free/memcpy/memset`. Symbols are validated as C-compatible identifiers and may be overridden independently as a complete 4-name table. **Undefined hooks are link errors if used**; no fallback libc is inserted in freestanding mode.

The link ABI is:

```cyber
pub export fn cyber_alloc(size: usize) -> void* { /* OS allocator */ }
pub export fn cyber_free(pointer: void*) -> void { /* OS deallocator */ }
pub export fn cyber_memcpy(destination: void*, source: void*, bytes: usize) -> void* { /* copy; return destination */ }
pub export fn cyber_memset(destination: void*, value: i32, bytes: usize) -> void* { /* fill low 8 bits; return destination */ }
```

These are **signatures only**; add actual Cyber bodies with correct kernel allocator initialization before use. `memcpy` assumes non-overlapping regions, like the C function; `memset` uses the low 8 bits of `value`. `size` is the target's `usize`, `pointer` is a raw address. The compiler skips a separate `declare` for a hook implemented as an exported Cyber function in the same LLVM translation unit; different modules link normally. Never implement `cyber_alloc` by using an ordinary Cyber allocation expression that recursively calls `cyber_alloc`.

Low-level hooks are not a GC allocator override: `ManagedAlloc` is a separate semantic path and using the native hooks does not add a garbage collector to freestanding Cyber. Memory allocation failure policy and other runtime mechanisms remain a responsibility of the OS.

## Build and code generation controls

In addition to existing `target.triple/cpu/features/sysroot`, `target.entrySymbol`, `link.driver/tool/script/mapFile/arguments/assemblySources`, Cyber supports:

```json
{
  "target": {
    "runtime":"native", "backend":"llvm", "freestanding":true,
    "triple":"x86_64-unknown-none",
    "codegen": {
      "noRedZone": true,
      "framePointer": true,
      "noBuiltins": true,
      "codeModel": "kernel",
      "relocationModel": "static",
      "functionSections": true,
      "dataSections": true,
      "stackProtector": "off",
      "noUnwindTables": true
    }
  }
}
```

* `noRedZone` -> `-mno-red-zone` (necessary for many x86-64 kernel interrupt paths).
* `framePointer` -> `-fno-omit-frame-pointer` (debug builds already set this).
* `noBuiltins` -> `-fno-builtin`. Freestanding builds already pass `-ffreestanding`.
* `codeModel`: `default`, `tiny`, `small`, `kernel`, `medium`, `large` -> `-mcmodel=...` when not default.
* `relocationModel`: `default`, `static`, `pic`, `pie` -> `-fno-pic`, `-fPIC`, `-fPIE`; specific flags are target dependent.
* `functionSections/dataSections` -> `-ffunction-sections/-fdata-sections`.
* `stackProtector`: `default/off/basic/strong/all`. Default for freestanding disables stack protector to avoid accidental `__stack_chk_fail` dependencies; explicit modes are emitted as Clang flags and require the corresponding OS support.
* `noUnwindTables` -> disables ordinary/asynchronous unwind tables. Enable only where acceptable for diagnostics and exception unwinding.

Options apply to Cyber LLVM object compilation and to separately configured assembly/C interop inputs when present. Architecture support is delegated to Clang; invalid target-specific combinations are surfaced as toolchain errors. Linker `-pie`, `--gc-sections`, PE/COFF/UEFI options, etc. must be chosen using the existing `link.arguments` (and `link.driver`). A code-model option does not create a valid page table, virtual-memory layout, interrupt ABI or UEFI application on its own.

## Validation

With .NET 10 SDK and LLVM/Clang installed:

```sh
dotnet build LumineRuntime.slnx -c Release
dotnet run --project tests/Cyber.Compiler.Tests -c Release
```

The compiler test suite now includes source-to-Low-IR-to-LLVM-IR checks, malformed atomic ordering rejection, freestanding memory hook IR and codegen-option parsing. **This patch was prepared in an environment without .NET 10 SDK; these .NET tests have not been executed here.** LLVM atomic instruction syntax was separately smoke-tested against the installed Clang IR parser.

## Not yet equivalent to C/C++

Outstanding lower-level features include: first-class source `volatile` qualifiers, arbitrary global aggregate initializers, user-defined section/packed/alignment annotations for every storage class, complete cross-target calling conventions, flexible TLS models, linker/ABI attributes, extended inline assembly and intrinsic coverage, sanitizer/PGO/LTO knobs, richer C/C++ ABI interop, source-level ownership, and a complete kernel-facing standard library. This patch enables a native freestanding foundation; it does not claim full C/C++ toolchain parity.
