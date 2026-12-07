# Cyber / Lumine Runtime

Cyber is a systems and scripting language with a backend-neutral compiler, a native LLVM backend, and the Lumine virtual machine. The repository contains the compiler, VM, standard library, CPM package manager, platform tooling and regression tests. It is independent of NexusEngine.

[Русская документация](README_RU.md) · [Architecture](docs/ARCHITECTURE.md) · [CPM](docs/PACKAGE_MANAGER.md) · [Release guide](docs/RELEASING.md) · [Changelog](CHANGELOG.md)

**[Read the complete documentation on GitHub](docs/README.md)**

## Components

| Component | Purpose |
| --- | --- |
| `cyberc` | Compiler, semantic analysis, Low IR, CYLIB, CPM, IDE protocol |
| `cyber` | Project CLI and platform build/packaging |
| `cpm` | Package management through the compiler's CPM implementation |
| `lumine` | Bytecode runtime CLI |
| `stdlib/src` | Source of the standard library, built into verified CYLIB v1 |
| `src/Lumine.Runtime.Native` | Optional NativeAOT C ABI embedding bridge |

Cyber supports `freestanding` and `standard` for native targets and `script` for LumineVM. Native targets require a separate native toolchain. The managed SDK does not include LLVM, Android SDK/NDK, Xcode or compiled NativeAOT embedding libraries.

## Install a release

**Prebuilt SDK targets:** Windows x64, Linux x64 and Linux ARM64. Automated macOS builds are temporarily disabled; macOS users can build from source locally. No macOS binary is included in GitHub Releases for now.

Download the SDK ZIP for your host from [GitHub Releases](https://github.com/LumineProject/Cyber/releases). A release is published automatically after pushing a version tag and successfully building all three supported release targets. Verify its SHA-256 against `SHA256SUMS.txt`, extract it to a new directory and follow [the installation guide](docs/INSTALL.md). The binary SDK requires .NET Runtime 10.0, not the SDK used to build this repository.

```sh
cyber --version
cyberc --version
lumine --version
cpm help
cyber new Hello
cd Hello
cyber run
```

## Build from source

Windows: `build.cmd verify` or `build.cmd`. Linux/macOS: `./build.sh verify` or `./build.sh`.

Prerequisites: .NET SDK 10 (see `global.json`), Python 3.10+. Python runs the stdlib builder directly; PowerShell is optional for Windows convenience wrappers. Clang is optional for the example external backend smoke test; platform-specific SDKs are required for native/mobile builds.

```sh
python scripts/release.py verify
python scripts/release.py build
```

The first command rebuilds and tests the compiler, project CLI and runtime, including all stdlib modules and CPM. The second runs the same gate, publishes the managed SDK, validates the extracted archive and writes the ZIP and SHA-256 to `artifacts/release/`.

On Windows:

```powershell
.\build-release.ps1 -VerifyOnly
.\build-release.ps1
.\install.cmd --user
```

Never commit `bin/`, `obj/`, `stdlib/compiled/`, `artifacts/`. They are generated. See [the layout](docs/PROJECT_LAYOUT.md).

## Packages

New projects use the `packages` property in `.cyberproj` and lock format v1. A package (`.cypkg`) exports one or more CYLIB modules; the package ID is separate from the import name. See [CPM](docs/PACKAGE_MANAGER.md) for registry configuration, local packages and Git sources.

```sh
cpm local add Acme.Math.1.0.0.cypkg
cpm add Hello.cyberproj Acme.Math --local
cpm restore Hello.cyberproj --locked --offline
cyber check Hello.cyberproj --locked --offline
```

A public registry is not bundled or configured by default. Legacy module-level dependencies are documented separately and are not the recommended workflow for new projects.

## Documentation and contributing

- [Language](docs/LANGUAGE.md), [profiles and backends](docs/BACKENDS_AND_PROFILES.md), [projects](docs/PROJECTS.md)
- [Standard library](docs/STANDARD_LIBRARY.md), [Lumine embedding](docs/LUMINE.md), [platforms](docs/PLATFORMS.md)
- [Current implementation status](docs/STATUS.md), [contributing](CONTRIBUTING.md), [security](SECURITY.md)
- [Build and release](docs/RELEASING.md)

## License

No license file was supplied in the source snapshot. The repository owner must choose and add an appropriate license (and review third-party notices) before presenting Cyber as open-source software or distributing it under open-source terms. No licensing grant is implied by this README.
