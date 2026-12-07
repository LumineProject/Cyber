param(
	[ValidateSet('win-x64','linux-x64','win-arm64','linux-arm64')]
	[string]$RuntimeIdentifier = 'win-x64',
	[ValidateSet('Shared','Static')]
	[string]$NativeLib = 'Shared',
	[ValidateSet('Debug','Release')]
	[string]$Configuration = 'Release',
	[string]$OutputDirectory = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $OutputDirectory) {
	$OutputDirectory = Join-Path $root "artifacts/native/$RuntimeIdentifier/$($NativeLib.ToLowerInvariant())"
}

$version = (& dotnet --version).Trim()
if (-not $version.StartsWith('10.')) {
	throw "Lumine NativeAOT requires .NET 10 SDK; found '$version'."
}

New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$project = Join-Path $root 'src/Lumine.Runtime.Native/Lumine.Runtime.Native.csproj'
& dotnet publish $project -c $Configuration -r $RuntimeIdentifier `
	-p:NativeLib=$NativeLib -p:PublishAot=true -o $OutputDirectory
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

Copy-Item (Join-Path $root 'include/lumine_embed.h') $OutputDirectory -Force
Copy-Item (Join-Path $root 'include/lumine_embed.hpp') $OutputDirectory -Force
Copy-Item (Join-Path $root 'sdk/cmake/LumineEmbed.cmake') $OutputDirectory -Force
Write-Host "Lumine NativeAOT package: $OutputDirectory"
