#Requires -Version 5.1
<#[
.SYNOPSIS
  Install an isolated Cyber SDK version for all Cyber projects.
.EXAMPLE
  .\scripts\sdk\Install-CyberSdk.ps1 -Version 1.0.0 -Build -SetDefault
.EXAMPLE
  .\scripts\sdk\Install-CyberSdk.ps1 -Version 1.1.0 -InstallRoot "$env:LOCALAPPDATA\Cyber" -Scope User -Build
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
	[string]$Version,
	[string]$ProjectRoot,
	[string]$InstallRoot,
	[ValidateSet('Release','Debug')][string]$Configuration = 'Release',
	[ValidateSet('Machine','User','None')][string]$Scope = 'Machine',
	[switch]$Build,
	[switch]$SetDefault,
	[switch]$Replace,
	[switch]$NoPathUpdate
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Parameter default expressions can be evaluated before $PSScriptRoot is populated
# on Windows PowerShell 5.1. Resolve paths only after binding script parameters.
$scriptDirectory = $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($scriptDirectory)) {
	$scriptFile = $MyInvocation.MyCommand.Path
	if (-not [string]::IsNullOrWhiteSpace($scriptFile)) {
		$scriptDirectory = Split-Path -Parent $scriptFile
	}
}
if ([string]::IsNullOrWhiteSpace($scriptDirectory)) {
	throw 'Cannot determine the SDK installer directory. Run the script with -File or by its full path.'
}
$scriptDirectory = [IO.Path]::GetFullPath($scriptDirectory)
if ([string]::IsNullOrWhiteSpace($ProjectRoot)) {
	$ProjectRoot = Join-Path $scriptDirectory '..\..'
}
if ([string]::IsNullOrWhiteSpace($InstallRoot)) {
	if ($Scope -eq 'User') {
		if ([string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
			throw 'LOCALAPPDATA is not defined. Specify -InstallRoot explicitly.'
		}
		$InstallRoot = Join-Path $env:LOCALAPPDATA 'Cyber'
	}
	else {
		if ([string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
			throw 'ProgramFiles is not defined. Specify -InstallRoot explicitly.'
		}
		$InstallRoot = Join-Path $env:ProgramFiles 'Cyber'
	}
}

$ProjectRoot = [IO.Path]::GetFullPath($ProjectRoot)
[xml]$versions = Get-Content -LiteralPath (Join-Path $ProjectRoot 'Directory.Build.props') -Raw
$sourceVersion = $versions.SelectSingleNode('/Project/PropertyGroup/CyberVersion').InnerText
if ([string]::IsNullOrWhiteSpace($Version)) { $Version = $sourceVersion }
if ($Version -ne $sourceVersion) { throw "Requested SDK version '$Version' does not match source version '$sourceVersion'. Check out the correct tag." }
if ($Version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+$') { throw "Invalid stable SDK version '$Version'." }
$InstallRoot = [IO.Path]::GetFullPath($InstallRoot)
$buildProject = Join-Path $ProjectRoot 'src/Cyber.Build/Cyber.Build.csproj'
$compilerProject = Join-Path $ProjectRoot 'src/Cyber.Compiler/Cyber.Compiler.csproj'
$runtimeProject = Join-Path $ProjectRoot 'src/Lumine.Runtime.Cli/Lumine.Runtime.Cli.csproj'
if (!(Test-Path -LiteralPath $buildProject -PathType Leaf) -or !(Test-Path -LiteralPath $compilerProject -PathType Leaf)) {
	throw "ProjectRoot must point to LumineRuntime (Cyber.Build and Cyber.Compiler projects missing): $ProjectRoot"
}

# Reject a machine install before spending time on dotnet build / stdlib packing.
if ($Scope -eq 'Machine') {
	$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
	$principal = [Security.Principal.WindowsPrincipal]::new($identity)
	if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
		throw 'Installing to Program Files requires elevation. Run install.cmd (which prompts for UAC), or install.cmd --user for a per-user SDK.'
	}
}
if (-not $PSCmdlet.ShouldProcess((Join-Path (Join-Path $InstallRoot 'versions') $Version), "Install Cyber SDK $Version")) { return }
if ($Build) {
	if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'dotnet SDK is required for -Build.' }
	& dotnet build $compilerProject -c $Configuration --nologo
	if ($LASTEXITCODE -ne 0) { throw 'Cyber.Compiler build failed; installation cancelled.' }
	& dotnet build $buildProject -c $Configuration --nologo
	if ($LASTEXITCODE -ne 0) { throw 'Cyber.Build build failed; installation cancelled.' }
	& dotnet build $runtimeProject -c $Configuration --nologo
	if ($LASTEXITCODE -ne 0) { throw 'Lumine CLI build failed; installation cancelled.' }
	$stdlibBuilder = Join-Path $ProjectRoot 'build-stdlib.ps1'
	if (!(Test-Path -LiteralPath $stdlibBuilder)) { throw "Missing standard-library builder: $stdlibBuilder" }
	& $stdlibBuilder -Configuration $Configuration -Version $Version -SkipCompilerBuild -Clean
	if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) { throw 'Standard-library build failed; installation cancelled.' }
}

$buildOutput = Join-Path $ProjectRoot "src/Cyber.Build/bin/$Configuration/net10.0"
$compilerOutput = Join-Path $ProjectRoot "src/Cyber.Compiler/bin/$Configuration/net10.0"
$runtimeOutput = Join-Path $ProjectRoot "src/Lumine.Runtime.Cli/bin/$Configuration/net10.0"
$compiledLib = Join-Path $ProjectRoot 'stdlib/compiled'
foreach ($required in @((Join-Path $buildOutput 'cyber.dll'), (Join-Path $compilerOutput 'cyberc.dll'),
					   (Join-Path $compilerOutput 'cyberc.runtimeconfig.json'), (Join-Path $runtimeOutput 'lumine.dll'))) {
	if (!(Test-Path -LiteralPath $required -PathType Leaf)) { throw "Missing build output: $required. Run with -Build first." }
}
$libraryFiles = @(Get-ChildItem -LiteralPath $compiledLib -Filter '*.cylib' -File -ErrorAction SilentlyContinue)
if ($libraryFiles.Count -eq 0) { throw "Compiled stdlib is empty at '$compiledLib'. Run with -Build or run build-stdlib.ps1." }
# Verify that the required default modules exist before copying an SDK which would be unusable.
foreach ($module in @('core.cylib','system.cylib')) {
	if (!(Test-Path -LiteralPath (Join-Path $compiledLib $module) -PathType Leaf)) {
		throw "Required standard-library module missing: $module. Rebuild the standard library."
	}
}

$actual = & dotnet (Join-Path $compilerOutput 'cyberc.dll') --version
if ($LASTEXITCODE -ne 0 -or -not (($actual | Select-Object -First 1) -match ('^Cyber Compiler ' + [regex]::Escape($Version) + '(?:\+.*)?$'))) {
	throw 'Compiler version does not match the requested SDK. Rebuild before installation.'
}
$versionsRoot = Join-Path $InstallRoot 'versions'
$destination = Join-Path $versionsRoot $Version
$parent = Split-Path -Parent $destination
$staging = Join-Path $parent ('.install-' + $Version + '-' + [guid]::NewGuid().ToString('N'))
$oldBackup = $null
if ((Test-Path -LiteralPath $destination) -and -not $Replace) {
	throw "Version $Version is already installed. Use -Replace explicitly to replace it."
}
try {
	New-Item -ItemType Directory -Path $staging -Force | Out-Null
	$stagingBuild = Join-Path $staging 'build'
	$stagingCompiler = Join-Path $staging 'compiler'
	$stagingRuntime = Join-Path $staging 'runtime'
	New-Item -ItemType Directory -Path $stagingBuild, $stagingCompiler, $stagingRuntime -Force | Out-Null
	Copy-Item -Path (Join-Path $runtimeOutput '*') -Destination $stagingRuntime -Recurse -Force
	Copy-Item -Path (Join-Path $buildOutput '*') -Destination $stagingBuild -Recurse -Force
	Copy-Item -Path (Join-Path $compilerOutput '*') -Destination $stagingCompiler -Recurse -Force
	$installedStdlib = Join-Path $stagingCompiler 'stdlib'
	New-Item -ItemType Directory -Path $installedStdlib -Force | Out-Null
	Copy-Item -Path (Join-Path $compiledLib '*.cylib') -Destination $installedStdlib -Force
	if (!(Test-Path -LiteralPath (Join-Path $stagingCompiler 'stdlib/core.cylib'))) {
		throw 'SDK staging verification failed: stdlib/core.cylib is missing.'
	}
	$metadata = [ordered]@{
		version = $Version; configuration = $Configuration
		installedAtUtc = [DateTime]::UtcNow.ToString('o')
		build = 'build/cyber.dll'; compiler = 'compiler/cyberc.dll'; runtime = 'runtime/lumine.dll'; stdlib = 'compiler/stdlib'
		standardLibraryModules = @((Get-ChildItem -LiteralPath $installedStdlib -Filter '*.cylib' -File).Name | Sort-Object)
	}
	$metadata | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $staging 'sdk.json') -Encoding UTF8
	if (Test-Path -LiteralPath $destination) {
		$oldBackup = Join-Path $parent ('.backup-' + $Version + '-' + [guid]::NewGuid().ToString('N'))
		Move-Item -LiteralPath $destination -Destination $oldBackup
	}
	Move-Item -LiteralPath $staging -Destination $destination
	$staging = $null
	# The shim and resolver are version-independent. Never ship a compiler binary
	# into the root itself, otherwise an outdated cyber.exe may shadow the selector.
	foreach ($script in @('Invoke-Cyber.ps1','cyber.cmd','cyberc.cmd','cpm.cmd','lumine.cmd','Set-CyberVersion.ps1')) {
		Copy-Item -LiteralPath (Join-Path $scriptDirectory $script) -Destination (Join-Path $InstallRoot $script) -Force
	}
	$current = Join-Path $InstallRoot 'current.txt'
	if ($SetDefault -or !(Test-Path -LiteralPath $current)) {
		[IO.File]::WriteAllText($current, $Version + "`r`n", [Text.UTF8Encoding]::new($false))
	}
	if ($Scope -ne 'None') {
		$target = if ($Scope -eq 'Machine') { [EnvironmentVariableTarget]::Machine } else { [EnvironmentVariableTarget]::User }
		[Environment]::SetEnvironmentVariable('CYBER_HOME', $InstallRoot, $target)
		[Environment]::SetEnvironmentVariable('CYBER_SDK_ROOT', $InstallRoot, $target)
		if (-not $NoPathUpdate) {
			$existing = [Environment]::GetEnvironmentVariable('Path', $target)
			$parts = @(([string]$existing).Split(';') | Where-Object { $_.Trim().Length -gt 0 })
			$present = $false
			foreach ($part in $parts) {
				if ($part.TrimEnd('\') -ieq $InstallRoot.TrimEnd('\')) { $present = $true; break }
			}
			if (-not $present) {
				# Prefer the stable SDK shims to stale development cyber.exe paths.
				[Environment]::SetEnvironmentVariable('Path', ((@($InstallRoot) + $parts) -join ';'), $target)
			}
		}
	}
	Write-Host "Installed Cyber SDK $Version in $destination" -ForegroundColor Green
	Write-Host "Compiler: $destination\compiler\cyberc.dll"
	Write-Host "Stdlib:   $destination\compiler\stdlib"
	Write-Host 'Open a NEW terminal to pick up PATH/CYBER_HOME. Run: cyber --version'
	if ($oldBackup) { Write-Host "Previous version backup retained: $oldBackup" }
}
catch {
	if (!(Test-Path -LiteralPath $destination) -and $oldBackup -and (Test-Path -LiteralPath $oldBackup)) {
		Move-Item -LiteralPath $oldBackup -Destination $destination
	}
	throw
}
finally {
	if ($staging -and (Test-Path -LiteralPath $staging)) { Remove-Item -LiteralPath $staging -Recurse -Force }
}
