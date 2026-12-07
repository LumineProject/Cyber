# Cyber implementation status

The 0.1.0 source baseline integrates CPM v1 and the fixes through hotfix 09. The supplied Windows verification log reported 29/29 verified stdlib CYLIBs, all 13 isolated regression groups, all CPM integration groups and the full compiler regression suite passing. The user confirmed the consolidated pre-public pipeline passed; the public v1 format reset and extended OS matrix require a new clean run.

| Area | Current status and remaining work |
| --- | --- |
| Compiler | Low IR verifier, corrected address-taken storage and expression type inference; a separate full semantic binder remains future work. |
| CYLIB | Verified v1 IRBC with CSRC templates; source-free Generic IR / future CYLIB not implemented. |
| CPM | CYPKG v1, lock v1, SemVer, local/HTTPS/Git sources, offline restore and static registry; real remote infrastructure and signatures need further testing. |
| Standard library | 29 modules compile; this is not exhaustive algorithm, cryptographic or concurrency testing. |
| Lumine | VM, native JIT and embedding support; full runtime/backend coverage is not implied by compiler regression success. |
| Native | LLVM backend and external backend protocol; host-specific native targets need LLVM/linker toolchains. |
| Platforms | Android/iOS and desktop packaging code; device and signing validation remain separate. |
| Modules | Owner-aware ordinary/generic calls; full symbol isolation/re-export semantics remain incomplete. |
| SDK | Managed framework-dependent Windows x64 and Linux x64/arm64 release matrix. Automatic macOS builds temporarily disabled; source builds retained but not covered by CI. NativeAOT and mobile binaries not included. |

See [releasing](RELEASING.md) for the automated gate and [CPM](PACKAGE_MANAGER.md) for package constraints.
