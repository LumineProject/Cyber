# Cyber SDK from source (Windows)

Use `install.cmd --user` from the repository root or `scripts/sdk/Install-CyberSdk.ps1 -Scope User -Build -SetDefault`. The installed version defaults to `CyberVersion` from `Directory.Build.props`. An explicit `-Version` must match the checkout; older builds are installed by checking out their own tag. `-Replace` explicitly replaces the same version; `-NoBuild` (install.cmd) reuses the built outputs. For production distribution use the [release pipeline](../../docs/RELEASING.md) and [binary installation guide](../../docs/INSTALL.md).

The versioned layout uses `versions/<version>/build`, `compiler`, `runtime`, and `compiler/stdlib`. `CYBER_VERSION`, `.cyber-version` and `current.txt` select the active version. The root launchers set the compiler/stdlib environment only for their child process.
