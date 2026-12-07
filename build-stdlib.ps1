[CmdletBinding()]
param(
	[ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
	[string]$Version,
	[switch]$SkipCompilerBuild,
	[switch]$Clean
)
$ErrorActionPreference = 'Stop'
$python = Get-Command python -ErrorAction SilentlyContinue
if (-not $python) { $python = Get-Command python3 -ErrorAction SilentlyContinue }
if (-not $python) { throw 'Python 3.10+ is required.' }
$arguments = @((Join-Path $PSScriptRoot 'scripts/build-stdlib.py'), '--configuration', $Configuration)
if ($Version) { $arguments += @('--version', $Version) }
if ($SkipCompilerBuild) { $arguments += '--skip-compiler-build' }
if ($Clean) { $arguments += '--clean' }
& $python.Source @arguments
if ($LASTEXITCODE -ne 0) { throw "Stdlib build failed ($LASTEXITCODE)." }
