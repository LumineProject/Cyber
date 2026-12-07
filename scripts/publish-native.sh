#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
RID="${1:-linux-x64}"
NATIVE_LIB="${2:-Shared}"
CONFIG="${3:-Release}"
OUT="${4:-$ROOT/artifacts/native/$RID/${NATIVE_LIB,,}}"

case "$RID" in linux-x64|linux-arm64|win-x64|win-arm64) ;; *) echo "unsupported RID: $RID" >&2; exit 2;; esac
case "$NATIVE_LIB" in Shared|Static) ;; *) echo "NativeLib must be Shared or Static" >&2; exit 2;; esac

VERSION="$(dotnet --version)"
[[ "$VERSION" == 10.* ]] || { echo "Lumine NativeAOT requires .NET 10 SDK; found $VERSION" >&2; exit 1; }
mkdir -p "$OUT"
dotnet publish "$ROOT/src/Lumine.Runtime.Native/Lumine.Runtime.Native.csproj" \
  -c "$CONFIG" -r "$RID" -p:NativeLib="$NATIVE_LIB" -p:PublishAot=true -o "$OUT"
cp "$ROOT/include/lumine_embed.h" "$OUT/"
cp "$ROOT/include/lumine_embed.hpp" "$OUT/"
cp "$ROOT/sdk/cmake/LumineEmbed.cmake" "$OUT/"
echo "Lumine NativeAOT package: $OUT"
