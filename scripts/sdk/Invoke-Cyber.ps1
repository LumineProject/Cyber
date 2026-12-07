#Requires -Version 5.1
# Internal entry point for cyber.cmd and cyberc.cmd. Arguments in $args are
# forwarded verbatim as an argument vector (no Invoke-Expression or string eval).
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = $PSScriptRoot
try {
	$tool = $env:CYBER_SDK_TOOL
	if ($tool -notin @('cyber','cyberc','lumine')) { throw 'Unknown Cyber SDK tool. Use cyber.cmd, cyberc.cmd or lumine.cmd.' }
	$projectDirectory = (Get-Location).ProviderPath
	foreach ($argument in $args) {
		if ([string]$argument -match '(?i)\.cyberproj$') {
			$path = [string]$argument
			if (Test-Path -LiteralPath $path -PathType Leaf) { $projectDirectory = Split-Path -Parent (Resolve-Path -LiteralPath $path).ProviderPath }
			elseif ([IO.Path]::IsPathRooted($path)) { $projectDirectory = Split-Path -Parent $path }
			break
		}
	}
	$version = $env:CYBER_VERSION
	if ([string]::IsNullOrWhiteSpace($version)) {
		for ($directory = [IO.DirectoryInfo]::new([IO.Path]::GetFullPath($projectDirectory)); $directory -ne $null; $directory = $directory.Parent) {
			$pin = Join-Path $directory.FullName '.cyber-version'
			if (Test-Path -LiteralPath $pin -PathType Leaf) {
				$version = ((Get-Content -LiteralPath $pin -TotalCount 1) -as [string]).Trim()
				break
			}
		}
	}
	if ([string]::IsNullOrWhiteSpace($version)) {
		$versionFile = Join-Path $root 'current.txt'
		if (!(Test-Path -LiteralPath $versionFile -PathType Leaf)) { throw 'SDK has no current.txt; install a default Cyber version first.' }
		$version = ([string](Get-Content -LiteralPath $versionFile -TotalCount 1)).Trim()
	}
	if ($version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+(?:[-+][A-Za-z0-9.-]+)?$') {
		throw "Invalid Cyber version '$version' (CYBER_VERSION, .cyber-version or current.txt)."
	}
	$release = Join-Path (Join-Path $root 'versions') $version
	if (!(Test-Path -LiteralPath $release -PathType Container)) {
		throw "Cyber $version is not installed in '$root'. Install the version or change CYBER_VERSION/.cyber-version."
	}
	$compilerDirectory = Join-Path $release 'compiler'
	$buildDirectory = Join-Path $release 'build'
	$compilerDll = Join-Path $compilerDirectory 'cyberc.dll'
	$stdlib = Join-Path $compilerDirectory 'stdlib'
	if (!(Test-Path -LiteralPath $compilerDll -PathType Leaf)) { throw "Missing Cyber compiler: $compilerDll" }
	if (!(Test-Path -LiteralPath $stdlib -PathType Container)) { throw "Missing Cyber stdlib: $stdlib" }
	# Set only for this invocation and its subprocesses. Do not permanently pin
	# CYBER_COMPILER because another project's .cyber-version may differ.
	$env:CYBER_HOME = $root
	$env:CYBER_SDK_ROOT = $root
	$env:CYBER_VERSION = $version
	$env:CYBERC_DLL = $compilerDll
	$env:CYBER_COMPILER = $compilerDll
	$env:CYBER_STDLIB = $stdlib
	$targetDir = if ($tool -eq 'cyber') { $buildDirectory } elseif ($tool -eq 'lumine') { Join-Path $release 'runtime' } else { $compilerDirectory }
	$app = Join-Path $targetDir ($tool + '.exe')
	$managed = Join-Path $targetDir ($tool + '.dll')
	if (Test-Path -LiteralPath $app -PathType Leaf) {
		& $app @args
	}
	elseif (Test-Path -LiteralPath $managed -PathType Leaf) {
		& dotnet $managed @args
	}
	else { throw "Executable for '$tool' not found in $targetDir" }
	if ($LASTEXITCODE -is [int]) { exit $LASTEXITCODE }
	exit 1
}
catch {
	[Console]::Error.WriteLine('Cyber SDK: ' + $_.Exception.Message)
	exit 1
}
