# Stable entry point for the complete release gate (formerly CPM hotfix verification).
[CmdletBinding()]
param([ValidateSet('Release')][string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'build-release.ps1') -VerifyOnly
