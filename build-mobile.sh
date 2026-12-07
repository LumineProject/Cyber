#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "$0")" && pwd)"
if [[ $# -lt 1 ]]; then
  echo 'Usage: ./build-mobile.sh android-arm64|ios-arm64|ios-simulator-arm64|linux-x64 [project.cyberproj]' >&2
  exit 2
fi
TARGET="$1"
if [[ "$TARGET" == "doctor" ]]; then
  dotnet build "$ROOT/src/Cyber.Build/Cyber.Build.csproj" -c Release --nologo --verbosity quiet
  if [[ $# -ge 2 ]]; then
	exec dotnet "$ROOT/src/Cyber.Build/bin/Release/net10.0/cyber.dll" doctor "$2"
  else
	exec dotnet "$ROOT/src/Cyber.Build/bin/Release/net10.0/cyber.dll" doctor
  fi
fi
PROJECT="${2:-$ROOT/examples/android/ui-demo/Game.cyberproj}"
dotnet build "$ROOT/src/Cyber.Compiler/Cyber.Compiler.csproj" -c Release --nologo --verbosity quiet
dotnet build "$ROOT/src/Cyber.Build/Cyber.Build.csproj" -c Release --nologo --verbosity quiet
export CYBERC_DLL="$ROOT/src/Cyber.Compiler/bin/Release/net10.0/cyberc.dll"
dotnet "$ROOT/src/Cyber.Build/bin/Release/net10.0/cyber.dll" build "$PROJECT" --target "$TARGET" "${@:3}"
