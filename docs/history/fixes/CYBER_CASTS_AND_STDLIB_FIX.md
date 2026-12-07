# Cyber explicit casts and stdlib repair (2026-11-20)

## Syntax

Cyber already supports `value as Type`, `value as! Type` (checked numeric conversion), and
`value as~ Type` (intentional truncation). The parser now additionally accepts `(Type)value`.
Both plain casts use one `CastExpressionSyntax` lowering path; the parenthesized spelling
**does not bypass** numeric-loss warnings, `unsafe`, or incompatible-type checks.

Examples:

```cyber
var x: u32 = 12u32;
var y: i32 = (i32)x;
var z: i32 = x as! i32;
unsafe {
    var address = (void*)rawAddress;
}
```

`(x) * count`, `(x) & flags`, `(x).Length`, `(x) + y`, and `(callable)(arg)` remain
normal expression syntax. Ambiguous `(Type)(arg)` is interpreted as a cast only if
`Type` has an unambiguous type-like form (such as a primitive or uppercase name).

## Build log addressed

- `cylib://std/core`, `std/string`, `std/system`: raw pointer indexing now uses
  explicit `unsafe` scopes in the affected functions; pointer restrictions remain
  enforced for ordinary application code.
- `std/system`: empty spans use explicit zero pointer conversions inside `unsafe`
  rather than passing `null` to non-nullable `T*` parameters.
- `std/core`: zero-sized Array<T> allocation now explicitly handles a null storage
  address inside `unsafe` while keeping source-defined Array<T> signatures.
- `std/string`: runtime unary integer `~` lowers to BitXor with a typed all-ones mask.
- `std/console`: compatibility `Console.writeLine(string/string8)` wrappers delegate
  to `Console.WriteLine`; identifier casing elsewhere stays strict.

## Remaining Vulkan interop errors

Vulkan function pointer assignments from raw loader results remain **explicitly unsafe**.
The VS Code extension offers cast Quick Fixes (`value as fn*(...)` or `(fn*(...))value`),
but these operations must be in an `unsafe` scope. Automatically trusting arbitrary
loader pointers would break type safety. This patch does not modify the user project.

## Installation

Extract the patch into `D:\Lumine\LumineRuntime`, preserving directories, and run:

```powershell
cd D:\Lumine\LumineRuntime
.\Apply-Cyber-CastsAndStdlibFix.ps1 -Configuration Release
```

The script force-rebuilds compiler and build CLI, runs regression tests, repacks
**all** standard-library CYLIBs and stages them beside both CLI binaries.
The previous `Apply-CyberFix.ps1` updates only `system.cylib` and is **not sufficient**.
Restart Cyber Console and VS Code after installation. If `CYBER_STDLIB` or a standalone
SDK overrides the standard-library location, update that location explicitly.

## Validation status

Source-level checks and parser regression tests have been added. No .NET SDK is
installed in the preparation environment, so .NET compilation and end-to-end
CyberVulkan builds are **not verified** here. The script exits on the first failed
compiler test or CYLIB rebuild. In particular, Vulkan loader pointer casts can still
require user-approved explicit conversions; the patch intentionally makes no changes
to `D:\Nexq\CyberVulkan`.
