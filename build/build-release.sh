#!/usr/bin/env bash
# The check scripts that pack with --no-build test what is in bin/Release, so they build it first: a binary older than
# the sources would pass or fail for code that is no longer there. After a fresh build (as in CI) this changes nothing.
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet build Eolent.sln -c Release --nologo -v q
