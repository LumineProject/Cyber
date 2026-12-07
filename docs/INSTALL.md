# Installing the Cyber SDK

The release ZIP is a versioned, relocatable SDK. No compiler build is needed. Install .NET Runtime 10.0 for the host architecture (or the matching .NET SDK). Native/mobile builds require their own toolchains.

## Windows x64

Download the Windows ZIP and `SHA256SUMS.txt` from the same GitHub Release. Compare the digest:

```powershell
Get-FileHash .\Cyber-SDK-0.1.0-win-x64.zip -Algorithm SHA256
```

Extract to a directory you control, e.g. `$env:LOCALAPPDATA\CyberSdk`. Add that directory to your user PATH. For the current shell only:

```powershell
$env:Path = "$env:LOCALAPPDATA\CyberSdk;$env:Path"
cyber --version
cyberc --version
cpm help
lumine --version
```

If using the source repository rather than a release ZIP, `install.cmd --user` builds and installs the source version into a versioned SDK. It requires the .NET SDK, Python and PowerShell. Use `--replace` only to deliberately replace an installed version during development.

## Linux (x64 / arm64)

```sh
sha256sum Cyber-SDK-0.1.0-linux-x64.zip
unzip Cyber-SDK-0.1.0-linux-x64.zip -d "$HOME/.local/cyber-sdk"
chmod +x "$HOME/.local/cyber-sdk/"{cyber,cyberc,cpm,lumine}
export PATH="$HOME/.local/cyber-sdk:$PATH"
cyber --version
cyberc --version
cpm help
lumine --version
```

Compare the digest to the corresponding line in the release checksum file. For a permanent PATH, update your shell profile. The POSIX launchers call `dotnet` with the selected SDK's DLLs.

## macOS (Intel / Apple Silicon)

Automated macOS builds are temporarily disabled. GitHub Releases currently contain Windows and Linux SDKs only. macOS support remains in the source build system; local builds are not covered by the current CI matrix.

Install .NET SDK 10 and Python 3.10+ for your Mac architecture, then clone the source repository and check out the desired release tag. From the repository root:

```sh
./build.sh
```

After a successful build, use the local SDK ZIP from `artifacts/release/` (`osx-x64` for Intel, `osx-arm64` for Apple Silicon). Example on Apple Silicon:

```sh
unzip artifacts/release/Cyber-SDK-0.1.0-osx-arm64.zip -d "$HOME/.local/cyber-sdk"
chmod +x "$HOME/.local/cyber-sdk/"{cyber,cyberc,cpm,lumine,invoke-cyber.sh}
export PATH="$HOME/.local/cyber-sdk:$PATH"
cyber --version
```

Compare its digest with the local `.sha256` file. No prebuilt macOS download is promised until automated macOS builds are restored.

## Side-by-side versions

Each ZIP contains a `versions/<version>/` directory and launchers at its root. Extract a new version into a fresh root or merge only version directories intentionally; do not overwrite a different release's `versions/<version>` directory. `current.txt` selects the default. `CYBER_VERSION` overrides it for the process; a `.cyber-version` in a project or parent directory selects a project version. Set `CYBER_SDK_ROOT`/`CYBER_HOME` to the SDK root if an editor needs explicit discovery. On Windows, `Set-CyberVersion.ps1 -InstallRoot <root> -Version <version>` selects an installed version.

## Test a project

```sh
cyber new Hello
cd Hello
cpm restore Hello.cyberproj --offline
cyber check Hello.cyberproj --locked --offline
cyber run
```

The SDK includes the standard library and CPM; an external registry is not needed for this empty project. For package installation, configure an appropriate trusted source first.
