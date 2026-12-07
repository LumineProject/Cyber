#Requires -Version 5.1
[CmdletBinding()]
param(
	[Parameter(Mandatory = $true)][string]$Version,
	[string]$InstallRoot = $(if ($env:CYBER_HOME) { $env:CYBER_HOME } else { Join-Path $env:ProgramFiles 'Cyber' }),
	[switch]$Project
)
$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+(?:[-+][A-Za-z0-9.-]+)?$') { throw "Invalid Cyber version: $Version" }
if (!(Test-Path -LiteralPath (Join-Path (Join-Path $InstallRoot 'versions') $Version) -PathType Container)) {
	throw "Cyber $Version is not installed under $InstallRoot"
}
if ($Project) {
	[IO.File]::WriteAllText((Join-Path (Get-Location).ProviderPath '.cyber-version'), $Version + "`n", [Text.UTF8Encoding]::new($false))
	Write-Host "Pinned this project to Cyber $Version (.cyber-version)."
}
else {
	[IO.File]::WriteAllText((Join-Path $InstallRoot 'current.txt'), $Version + "`n", [Text.UTF8Encoding]::new($false))
	Write-Host "Cyber $Version selected as the default SDK."
}
