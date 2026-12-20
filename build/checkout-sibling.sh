#!/usr/bin/env bash
# Checks out a sibling repository of the eolent organisation at the commit named in a file of this repository (docs/plans/coupled-pr-ci.md of the hub, section 3.1).
# The file holds one 40 character commit; anything else stops the job. The fetch is by commit over https with no token: the sibling repositories are public.
# Usage: build/checkout-sibling.sh <sibling repository name, e.g. eolent-react> <ref file, e.g. build/react-ref.txt> <target folder>
set -euo pipefail

[[ $# -eq 3 ]] || { echo "Usage: build/checkout-sibling.sh <sibling repository name> <ref file> <target folder>" >&2; exit 2; }
sibling="$1" file="$2" target="$3"
[[ "$sibling" =~ ^eolent-[a-z0-9-]+$ ]] || { echo "The sibling must be the name of an eolent repository (eolent-react, ...), not '$sibling'." >&2; exit 2; }
[[ -f "$file" ]] || { echo "$file does not exist." >&2; exit 1; }
ref=$(tr -d '[:space:]' < "$file")
[[ "$ref" =~ ^[0-9a-f]{40}$ ]] || { echo "$file must hold the 40 character commit of eolent/$sibling." >&2; exit 1; }
git init -q "$target"
git -C "$target" fetch -q --depth 1 "https://github.com/eolent/$sibling.git" "$ref"
git -C "$target" checkout -q FETCH_HEAD
echo "$sibling at $ref in $target."
