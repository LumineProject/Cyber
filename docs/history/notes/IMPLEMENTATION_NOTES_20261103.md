# Cyber compiler enhancement — 2026-11-03

Scope: compile/runtime profile model, pluggable native backends, linker configuration. **CyberOS was not implemented.**

Implemented changes:

- Exactly three public language profiles: `freestanding`, `standard`, `script`; custom array/string bindings remain configurable per profile.
- Legacy Lumine `freestanding` surface settings migrate to the `script` profile; legacy native projects with implicit freestanding setting migrate to freestanding native.
- Extended `CyberProjectLoader` validation for runtime/profile compatibility, external plugin identity, capability constraints and ABI metadata.
- Out-of-process native compiler backend v1 using Low IR JSON and versioned JSON request/handshake; explicit opcode, triple, profile, pointer-width and endian checks, timeout, output verification, diagnostics, native package inputs.
- Backend-neutral lowering handles native C ABI, inline assembly and function pointers for external native backends (subject to plugin capability support).
- Freestanding link options: Clang driver or direct ld, linker script, custom entry point, map, no-stdlib policy, ELF/BIN/HEX via objcopy, script-aware cache fingerprint, output path extension checks.
- Cortex-M Thumb target width classification and external architecture pointer-width override.
- Project scaffolding (`cyber new`) supports `--profile`, defaults to script for Lumine and standard for native.
- Added Python proof-of-protocol backend, regression tests and documentation.

Verification completed in this environment:

- Example backend handshake works via `--cyber-backend-info`.
- Example backend compile request runs: Low IR JSON -> C -> host Clang -> executable; execution returns expected exit status 7.
- Project JSON and docs JSON parse successfully.
- C# lexical bracket balance of modified files checked.

**Verification limitation:** .NET 10 SDK is not installed in the active runtime and external downloads are blocked. Therefore `dotnet build`, C# regression tests, full Cyber frontend-to-plugin integration, cross-compiling ARM/RISC-V ELF and hardware testing have **not** been executed here. The source tree has not been represented as a verified compiled release.

Remaining work outside this change: production-grade backend support for specific vendor ISAs, hardware linker scripts/startup, freestanding HAL, hardware tests, in-process plugin ABI, alternate CyLib packing for external backend artifacts. No CyberOS kernel/bootloader included.
