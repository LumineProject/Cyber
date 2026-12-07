#!/bin/sh
# Portable launcher for a versioned SDK. Only process-local environment is changed.
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
case "${1:-}" in cyber|cyberc|lumine) tool=$1; shift ;; *) echo 'Unknown Cyber SDK tool' >&2; exit 2 ;; esac
version=${CYBER_VERSION:-}
if [ -z "$version" ]; then
	directory=$PWD
	for argument do
		case "$argument" in
			*.cyberproj) if [ -f "$argument" ]; then directory=$(CDPATH= cd -- "$(dirname -- "$argument")" && pwd); fi; break ;;
		esac
	done
	while :; do
		if [ -f "$directory/.cyber-version" ]; then
			version=$(tr -d '\r\n' < "$directory/.cyber-version")
			break
		fi
		[ "$directory" != / ] || break
		directory=$(dirname -- "$directory")
	done
fi
if [ -z "$version" ]; then
	[ -f "$root/current.txt" ] || { echo 'Missing SDK current.txt' >&2; exit 1; }
	version=$(tr -d '\r\n' < "$root/current.txt")
fi
printf '%s\n' "$version" | grep -Eq '^[0-9]+\.[0-9]+\.[0-9]+([-+][A-Za-z0-9.-]+)?$' || { echo 'Invalid Cyber SDK version' >&2; exit 1; }
release=$root/versions/$version
export CYBER_HOME="$root" CYBER_SDK_ROOT="$root" CYBER_VERSION="$version"
export CYBERC_DLL="$release/compiler/cyberc.dll" CYBER_COMPILER="$release/compiler/cyberc.dll" CYBER_STDLIB="$release/compiler/stdlib"
case "$tool" in cyber) directory=$release/build ;; cyberc) directory=$release/compiler ;; lumine) directory=$release/runtime ;; esac
[ -f "$directory/$tool.dll" ] && [ -f "$CYBER_STDLIB/core.cylib" ] || { echo "Incomplete Cyber SDK $version" >&2; exit 1; }
exec dotnet "$directory/$tool.dll" "$@"
