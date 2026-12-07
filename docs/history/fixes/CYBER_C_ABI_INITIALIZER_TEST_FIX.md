# Cyber: correction for Vulkan-shaped C ABI initializer regression

## Root cause

The regression test `C ABI constructor initializer lowers Vulkan-shaped field assignments` declared C ABI fields as non-nullable `void*` while assigning `null`. Cyber correctly disallows this. C pointers imported by `ClangHeaderImporter` are represented as nullable `void*?` when appropriate. The test also used an ordinary potentially narrowing `u32 as i32` cast, which emits diagnostic CY2102.

## Changes

- `tests/Cyber.Compiler.Tests/Program.cs`: declares four optional pointer fields `void*?`, and replaces `as i32` with the checked `as! i32` in the Vulkan-shaped test.
- Adds a negative regression test ensuring `null` cannot initialize a non-null `void*` field.
- Applies null-forgiving `!` at four asserted-not-null values to suppress CS8602 warnings (does not affect runtime behavior).
- `docs/LANGUAGE.md`: documents the nullable pointer and checked cast requirements for constructor initializers.

No compiler, parser, or standard-library behavior was altered. The existing `ArrayOps`/`system.cylib` patch remains separate.

## Verification on Windows (.NET 10)

```powershell
dotnet run --project tests/Cyber.Compiler.Tests -c Release
dotnet run --project src/Cyber.Build -c Release -- run "D:\Nexq\CyberVulkan\CyberVulkan.cyberproj"
```

This patch was prepared in an environment without `dotnet`. The tests were not executed here.
