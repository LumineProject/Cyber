# Cyber: constructor field initializers + std/system Array fix

## Changes

1. The compiler already supported `new Type(...) { field = expression; }` for regular objects and `[Layout(.C)]` aggregates. `Parser.cs` now also accepts `field: expression`, `.field = expression`, `.field: expression` for consistency with Cyber's contextual member syntax. Both comma and semicolon separators, including trailing separators, are supported.
2. Added parser and compiler regression tests for Vulkan-shaped C ABI data, pointer field initialization (`&queueInfo`), zero/null fields, duplicate fields and unknown members. The existing lowerer performs the field writes in order after the constructor.
3. Fixed the project-level `Array` type collision between `std/core` and `std/system` by renaming the second, static-helper type to `ArrayOps`. Updated the reference in `system.cyber` and repacked `system.cylib` (CYLIB v2). The primary `Array<T>` remains in `std/core`.
4. `build-stdlib.ps1` now checks all compiled CYLIB modules for duplicate type names, and copies the newly packed libraries to the Cyber.Build CLI output as well as the compiler output if those directories exist.
5. Added `Apply-CyberFix.ps1` for updating the compiled library next to a locally built `cyber.exe` and rebuilding the compiler with the new parser.

## Example

```cyber
var deviceInfo = new VkDeviceCreateInfo() {
    sType = VkStructureType.DeviceCreateInfo;
    pNext = null;
    flags = 0;
    queueCreateInfoCount = 1;
    pQueueCreateInfos = &queueInfo;
    enabledLayerCount = 0;
    ppEnabledLayerNames = null;
    enabledExtensionCount = 0;
    ppEnabledExtensionNames = null;
    pEnabledFeatures = null;
};
```

For C ABI structures, field names and types must match the imported API definitions. A pointer such as `&queueInfo` must stay valid for as long as the Vulkan call uses it.

## Install / refresh (Windows PowerShell)

Close running Cyber CLI sessions, extract the patch into `D:\Lumine\LumineRuntime\` (preserving directory structure), then:

```powershell
cd D:\Lumine\LumineRuntime
.\Apply-CyberFix.ps1 -Configuration Release
```

This builds `Cyber.Compiler` and `Cyber.Build` with .NET 10, then overwrites `system.cylib` under the output folders of both tools. If only the `Array` hotfix is needed and you cannot rebuild yet, use `-SkipBuild` (new colon/dotted initializer syntax will not be active until the compiler is rebuilt).

If `CYBER_STDLIB` is set, copy the patched `system.cylib` into the directory referenced by that environment variable. If you run a separately installed Cyber SDK, the stdlib next to that installation must also be updated; the script intentionally does not mutate other SDK installations.

## Verification

```powershell
dotnet run --project tests/Cyber.Compiler.Tests -c Release
python scripts/check-stdlib-type-collisions.py stdlib/compiled
```

### Performed here

- Audited 29 CYLIB files: **139 distinct project-level type names, no collisions**.
- Independently validated the patched `system.cylib` using the CYLIB v2 audit tool.
- No .NET SDK/runtime is installed in the preparation environment. **C# compiler builds, execution of the added C# tests, LLVM emission, and runtime Vulkan tests were not run.** They must be verified in the Windows environment with .NET 10.
