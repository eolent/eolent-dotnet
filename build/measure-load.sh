#!/usr/bin/env bash
# Time and peak memory of `check` and `duplicates` over a load of many records, on PostgreSQL in a container (Docker needed). About a minute.
# Usage: build/measure-load.sh [rows]   (run from the repository root; the default is 1000000)
set -euo pipefail

rows="${1:-1000000}"
project=tests/Eolent.Kernel.Data.PostgreSql.Tests
out="$(mktemp)"
trap 'rm -f "$out"' EXIT
dotnet build "$project" -c Release -v q -nologo >/dev/null
EOLENT_MEASURE_ROWS="$rows" EOLENT_MEASURE_OUTPUT="$out" dotnet test "$project" -c Release --no-build -nologo --filter "FullyQualifiedName~A_large_load_is_measured"
cat "$out"
