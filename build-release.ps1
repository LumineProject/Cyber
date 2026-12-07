[CmdletBinding()]
param([switch]$VerifyOnly, [string]$Tag, [string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$python = Get-Command python -ErrorAction SilentlyContinue
if (-not $python) { $python = Get-Command python3 -ErrorAction SilentlyContinue }
if (-not $python) { throw 'Python 3.10+ is required.' }
$arguments = @((Join-Path $PSScriptRoot 'scripts/release.py'))
if ($VerifyOnly) { $arguments += 'verify' }
else {
	$arguments += 'build'
	if ($Tag) { $arguments += @('--tag', $Tag) }
	if ($OutputDirectory) { $arguments += @('--output', $OutputDirectory) }
}
& $python.Source @arguments
if ($LASTEXITCODE -ne 0) { throw "Cyber release pipeline failed ($LASTEXITCODE)." }
