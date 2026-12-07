#!/bin/sh
set -eu
ROOT=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
[ "$#" -gt 0 ] || set -- build
exec "${PYTHON:-python3}" "$ROOT/scripts/release.py" "$@"
