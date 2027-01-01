#!/usr/bin/env bash
# Time and peak memory of the commands of a load over a large old database, on PostgreSQL in a container (Docker needed).
# Usage: build/measure-load.sh [invoices]   (run from the repository root; a tenth as many customers; the default is 100000)
set -euo pipefail

rows="${1:-100000}"
project=tests/Eolent.Kernel.Data.PostgreSql.Tests
out="$(mktemp)"
trap 'rm -f "$out"' EXIT
dotnet build "$project" -c Release -v q -nologo >/dev/null
EOLENT_MEASURE_ROWS="$rows" EOLENT_MEASURE_OUTPUT="$out" dotnet test "$project" -c Release --no-build -nologo --filter "FullyQualifiedName~A_large_load_is_measured"
cat "$out"
