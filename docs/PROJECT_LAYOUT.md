# Repository layout

| Path | Responsibility |
| --- | --- |
| `src/Cyber.Compiler/` | Syntax, semantics, Low IR, backends, CYLIB and CPM |
| `src/Cyber.Build/` | Project CLI and platform orchestration |
| `src/Lumine.Runtime/`, `.Cli/`, `.Native/` | VM, runtime host, optional native C ABI |
| `stdlib/src/` | Source of the standard library |
| `tests/` | Compiler, CLI and comprehensive diagnostics fixtures |
| `platforms/`, `include/`, `sdk/cmake/` | Native support resources and embedding interfaces |
| `examples/` | Portable example projects |
| `scripts/release.py` | Unified build, verification, SDK packaging, release upload |
| `scripts/sdk/` | Versioned SDK launchers and source installation |
| `scripts/docs/` | Markdown reference generator and link/API tests |
| `scripts/build-stdlib.py` | Cross-platform verified CYLIB builder |
| `.github/workflows/` | CI and GitHub Releases |
| `docs/`, `docs/guide/`, `docs/api/`, `docs/reference/`, `docs/history/` | Current documentation and archived technical notes |
| `Directory.Build.props`, `global.json` | Product versions and SDK baseline |

Generated `bin/`, `obj/`, `stdlib/compiled/`, `artifacts/` are excluded from Git. One-off patch application scripts, patch checksums, old diagnostic reports and standalone hotfix verifier scripts have been removed from the public source tree. Historical notes remain under `docs/history/`; they are not current instructions. Regression tests and deliberately invalid compiler fixtures are source, not build output, and must remain.

Build from a fresh checkout with `python scripts/release.py verify`. NativeAOT/mobile and optional diagnostics projects can be built separately. See [release engineering](RELEASING.md).
