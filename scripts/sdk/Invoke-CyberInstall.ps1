#Requires -Version 5.1
<#{
Cyber SDK installer launcher. Automatically asks for elevation for machine installs.
For non-elevated install, pass -User.
#>
[CmdletBinding()]
param(
	[Parameter(Mandatory = $true)][string]$ProjectRoot,
	[string]$Version,
	[switch]$User,
	[switch]$Replace,
	[switch]$NoBuild,
	[string]$LogPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Quote-PowerShellLiteral([string]$Value) {
	return "'" + $Value.Replace("'", "''") + "'"
}

function Test-RunningAsAdministrator {
	$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
	$principal = [Security.Principal.WindowsPrincipal]::new($identity)
	return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

$launcherPath = [IO.Path]::GetFullPath($MyInvocation.MyCommand.Path)
$projectDirectory = [IO.Path]::GetFullPath($ProjectRoot)
if ([string]::IsNullOrWhiteSpace($Version)) {
	[xml]$versions = Get-Content -LiteralPath (Join-Path $projectDirectory 'Directory.Build.props') -Raw
	$Version = $versions.SelectSingleNode('/Project/PropertyGroup/CyberVersion').InnerText
}
$installer = Join-Path (Split-Path -Parent $launcherPath) 'Install-CyberSdk.ps1'
if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) {
	Write-Host "Cyber SDK installer not found: $installer" -ForegroundColor Red
	exit 1
}

# Elevate before running time-consuming builds; the elevated process performs
# the installation and writes a transcript that the caller can inspect.
if (-not $User -and -not (Test-RunningAsAdministrator)) {
	if ([string]::IsNullOrWhiteSpace($LogPath)) {
		$LogPath = Join-Path $env:TEMP ('Cyber-SDK-install-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.log')
	}
	$invocation = '& ' + (Quote-PowerShellLiteral $launcherPath) +
		' -ProjectRoot ' + (Quote-PowerShellLiteral $projectDirectory) +
		' -Version ' + (Quote-PowerShellLiteral $Version) +
		' -LogPath ' + (Quote-PowerShellLiteral $LogPath)
	if ($Replace) { $invocation += ' -Replace' }
	if ($NoBuild) { $invocation += ' -NoBuild' }

	$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($invocation))
	Write-Host 'Cyber SDK: requesting administrator privileges for Program Files ...'
	try {
		$process = Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -Verb RunAs `
			-ArgumentList ('-NoProfile -ExecutionPolicy Bypass -EncodedCommand ' + $encoded) `
			-Wait -PassThru
	}
	catch {
		Write-Host ('Elevation cancelled or failed: ' + $_.Exception.Message) -ForegroundColor Red
		Write-Host 'Alternative: run install.cmd --user (installs into LOCALAPPDATA without elevation).'
		exit 1
	}

	if ($process.ExitCode -ne 0) {
		Write-Host "Cyber SDK installation failed (exit $($process.ExitCode))." -ForegroundColor Red
		if (Test-Path -LiteralPath $LogPath -PathType Leaf) {
			Write-Host "Install log: $LogPath"
			Get-Content -LiteralPath $LogPath -Tail 50
		}
		exit $process.ExitCode
	}
	Write-Host 'Cyber SDK installation completed successfully.' -ForegroundColor Green
	if (Test-Path -LiteralPath $LogPath -PathType Leaf) { Write-Host "Install log: $LogPath" }
	Write-Host 'Open a NEW terminal and run: cyber --version'
	exit 0
}

$transcriptStarted = $false
$exitCode = 0
try {
	if (-not [string]::IsNullOrWhiteSpace($LogPath)) {
		Start-Transcript -LiteralPath $LogPath -Force -ErrorAction Stop | Out-Null
		$transcriptStarted = $true
	}
	$arguments = @{
		Version = $Version
		ProjectRoot = $projectDirectory
		SetDefault = $true
		Scope = $(if ($User) { 'User' } else { 'Machine' })
	}
	if ($User) {
		if ([string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
			throw 'LOCALAPPDATA is not available for a user-only installation.'
		}
		$arguments.InstallRoot = Join-Path $env:LOCALAPPDATA 'Cyber'
	}
	if ($Replace) { $arguments.Replace = $true }
	if (-not $NoBuild) { $arguments.Build = $true }
	& $installer @arguments
	if (-not $?) { throw 'Cyber SDK installer reported failure.' }
}
catch {
	Write-Host ('Cyber SDK installation failed: ' + $_.Exception.Message) -ForegroundColor Red
	$exitCode = 1
}
finally {
	if ($transcriptStarted) { Stop-Transcript | Out-Null }
}
exit $exitCode
