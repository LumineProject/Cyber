# Legacy module dependencies — historical workflow

> For new projects use [CPM](PACKAGE_MANAGER.md) (`packages`, CYPKG v1 and lock v1). This page describes the retained module resolver; new projects should use CPM. Module locks have kind `module-lock` and formatVersion 1; they cannot be used as CPM locks.

**Requirements:** Cyber .NET 10 SDK/toolchain; Git on PATH for first retrieval of Git dependencies. `cyber` is the platform CLI, while `cyberc` performs the actual project and dependency resolution.

## GitHub / GitLab / self-hosted Git

Add to your `.cyberproj`:

```json
{
  "dependencies": {
    "acme/math": {
      "git": "https://github.com/acme/cyber-math.git",
      "ref": "v1.3.0",
      "file": "dist/math.cylib",
      "minVersion": "1.3.0",
      "maxVersionExclusive": "2.0.0"
    },
    "acme/vectors": {
      "git": "git@gitlab.com:acme/cyber-vectors.git",
      "ref": "main",
      "file": "src/vectors.cyber",
      "minVersion": "1.0.0"
    }
  }
}
```

- `git`: HTTPS, SSH, `git@host:path`, `file://`, or an explicit local absolute Git repository path. Credentials are handled by Git Credential Manager/SSH agent, **not** embedded in the project.
- `ref`: branch, tag, `HEAD`, or commit SHA. Its **exact full commit SHA** is written to `cyber.lock`. The lock pins the fetched revision even if the branch/tag later changes.
- `file`: a **repository-relative** `.cylib` or **single** `.cyber` source module. `.cyber` files are packed as `portable-source` CYLIB with `minVersion` as their package version. The source-packing mode does **not** build arbitrary repository projects, run shell scripts, or recursively combine multiple source files.
- Every imported Cyber module must be declared explicitly in the project's `dependencies` or available via project `lib/`, toolchain `libraries/`, or `CYBER_LIBRARY_PATH`. Transitive `DEPS` are resolved recursively by module and version; Git URLs of transitive modules cannot be inferred from CYLIB metadata, so declare those external Git sources explicitly.

## Restore, build and CI

```bash
cyberc restore MyApp.cyberproj          # resolve dependency graph and write module-lock v1
cyberc build MyApp.cyberproj --locked  # verify exact versions and content hashes; no lock writes
cyberc check MyApp.cyberproj --locked
cyberc run MyApp.cyberproj --offline   # do not contact Git; uses locally cached artifacts
cyberc restore MyApp.cyberproj --update # intentionally re-resolve floating Git refs / newer local packages

# `cyber` platform CLI forwards dependency flags to `cyberc`:
cyber restore MyApp.cyberproj --offline
cyber build MyApp.cyberproj --target linux-x64 --locked --offline
```

**Commit `cyber.lock` to version control.** `cyberc` only creates/updates it during `restore`; `build`, `check`, and `run` never rewrite it. A build without matching lock entries fails with instructions to restore. `--locked` requires a lock, verifies its complete module closure and forbids changes. `--offline` prevents any Git fetch; it permits extraction from an already-fetched local bare Git object store or consumption of a cached `.cylib`. `--update` is only valid on `restore` and cannot be mixed with `--locked`/`--offline`.

`CYBER_PACKAGE_CACHE` overrides the default per-user `~/.cyber/cache`; immutable Git objects and extracted `.cylib` are stored separately. A checked-in `cyber.lock` stores the source type, Git address, requested ref, resolved 40-digit commit, module version, and SHA-256 of the actual CYLIB. Paths are not searched recursively in remote repositories. Build scripts, Git hooks from downloaded repositories, and external package install scripts are **not** invoked by the resolver.

## Compatibility and limitations

- CYLIB runtime requirements are checked on load. Native-only dependencies are rejected for Lumine, and native project loads require a compatible object/static payload for the configured exact target triple. IR-only dependencies have their IR section decoded/validated before semantic lowering.
- Native ABI relies on the current compiler/toolchain version and target triple; interop still requires stable exported C ABI. This does not make arbitrary C++ types directly ABI-compatible.
- P0 dependency sources use `System.Version`-compatible **numeric versions** (`1.3.0`), not SemVer prerelease/range syntax (`^1.3.0` is not yet supported).
- **Type/global/const namespace isolation is not yet complete.** Duplicate same-name types/constants in distinct imported modules may still be rejected. Function overload ownership through import aliases remains supported as before. Do not use this dependency resolver as evidence of full language namespace isolation.
- A live .NET 10 compilation and GitHub/GitLab online integration test must be performed in a development/CI environment; these are required before claiming production readiness.
