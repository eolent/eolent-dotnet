#!/usr/bin/env bash
# The Parties and Invoicing modules and the sales-invoicing sample are frozen here: they live in their own repositories (eolent-parties-dotnet, eolent-invoicing-dotnet),
# and the copies in this repository only wait to be deleted. A change to them would be lost, so this check refuses it.
#
# Allowed under the frozen paths: CHANGELOG.md and packages.lock.json files (dependency updates), and the sample's OpenAPI golden file samples/erp/openapi.v1.json,
# which follows a change of the kernel's OpenAPI output; and a module.json whose only change is its "version" (the lockstep release), compared as JSON.
# A pull request that must change a frozen file anyway (a kernel change that breaks the copy's build) carries the label `frozen-copy-change`; the workflow then skips this check.
#
# Usage: build/check-frozen-copies.sh <base commit> <head commit>
#        build/check-frozen-copies.sh --self-test
set -euo pipefail

frozen=(src/Eolent.Parties/ src/Eolent.Invoicing/ tests/Eolent.Parties.Tests/ tests/Eolent.Invoicing.Tests/ tests/Shared/PartiesContract/ tests/Shared/InvoicingContract/ samples/erp/)

# Whether a module.json changed only in its "version".
version_only() { # <base> <head> <file>
  python3 -c '
import json, sys
before, after = (json.loads(t) if t.strip() else None for t in (sys.argv[1], sys.argv[2]))
if before is None or after is None:
    sys.exit(1)
before.pop("version", None)
after.pop("version", None)
sys.exit(0 if before == after else 1)
' "$(git show "$1:$3" 2>/dev/null || true)" "$(git show "$2:$3" 2>/dev/null || true)"
}

check() {
  local base=$1 head=$2 refused=() files
  # Both commits must exist: an empty or unknown one (a failed merge-base, a shallow checkout) stops the check instead of passing it. The list is a plain
  # assignment, not a process substitution, so that a failing git diff stops the script too (set -e).
  git rev-parse --quiet --verify "${base:-missing}^{commit}" > /dev/null || { echo "Unknown base commit: '$base'"; return 2; }
  git rev-parse --quiet --verify "${head:-missing}^{commit}" > /dev/null || { echo "Unknown head commit: '$head'"; return 2; }
  # NUL-separated and unquoted (-z), so a name with any character is compared as it is; into a file, so that a failing git diff stops the script (set -e).
  files=$(mktemp)
  git diff -z --no-renames --name-only "$base" "$head" > "$files" || { rm -f "$files"; return 2; }
  while IFS= read -r -d '' file; do
    local is_frozen=0
    for prefix in "${frozen[@]}"; do
      [[ "$file" == "$prefix"* ]] && is_frozen=1
    done
    [[ $is_frozen == 1 ]] || continue
    case "$(basename "$file")" in CHANGELOG.md | packages.lock.json) continue ;; esac
    [[ "$file" == "samples/erp/openapi.v1.json" ]] && continue
    if [[ "$(basename "$file")" == "module.json" ]]; then
      version_only "$base" "$head" "$file" && continue
    fi
    refused+=("$file")
  done < "$files"
  rm -f "$files"

  if ((${#refused[@]} > 0)); then
    echo "These files are frozen copies of add-on modules that live in their own repositories (eolent-parties-dotnet, eolent-invoicing-dotnet):"
    printf '  %s\n' "${refused[@]}"
    echo "Make the change there. If this pull request must change them anyway (the kernel broke their build), add the label frozen-copy-change."
    return 1
  fi
  echo "No change to the frozen add-on copies."
}

self_test() {
  local dir
  dir=$(mktemp -d)
  trap 'rm -rf "$dir"' RETURN
  (
    cd "$dir"
    git init -q
    git config user.email test@example.com
    git config user.name test
    mkdir -p src/Eolent.Parties/Eolent.Parties src/Eolent.Kernel samples/erp
    echo '{}' > src/Eolent.Parties/Eolent.Parties/packages.lock.json
    echo "class A {}" > src/Eolent.Parties/Eolent.Parties/A.cs
    echo "class K {}" > src/Eolent.Kernel/K.cs
    echo '{}' > samples/erp/openapi.v1.json
    printf '{\n  "name": "Parties",\n  "version": "0.2.0-alpha.5",\n  "description": "1 module"\n}\n' > src/Eolent.Parties/Eolent.Parties/module.json
    git add -A && git commit -q -m base
    base=$(git rev-parse HEAD)

    for bad in "" 0000000000000000000000000000000000000000; do
      if "$script" "$bad" HEAD > /dev/null; then echo "self-test failed: an unknown base ('$bad') passed"; exit 1; fi
    done

    expect() { # <0 pass | 1 refuse> <description>
      local got=0
      "$script" "$base" HEAD > /dev/null || got=1
      [[ $got == "$1" ]] || { echo "self-test failed: $2"; exit 1; }
      git reset -q --hard "$base"
    }

    echo "class K { int x; }" > src/Eolent.Kernel/K.cs && git commit -qam kernel
    expect 0 "a kernel change passes"
    echo '{"v":2}' > src/Eolent.Parties/Eolent.Parties/packages.lock.json && echo '{"v":2}' > samples/erp/openapi.v1.json && git commit -qam deps
    expect 0 "a lock file update and the golden file pass"
    sed -i.bak 's/0.2.0-alpha.5/0.2.0-alpha.6/' src/Eolent.Parties/Eolent.Parties/module.json && rm src/Eolent.Parties/Eolent.Parties/module.json.bak && git commit -qam release
    expect 0 "a module.json version change passes"
    sed -i.bak 's/"1 module"/"2 modules"/' src/Eolent.Parties/Eolent.Parties/module.json && rm src/Eolent.Parties/Eolent.Parties/module.json.bak && git commit -qam manifest
    expect 1 "another module.json change is refused"
    echo "class A { int y; }" > src/Eolent.Parties/Eolent.Parties/A.cs && git commit -qam feature
    expect 1 "a source change is refused"
    echo "## 0.2.0-alpha.6" > src/Eolent.Parties/CHANGELOG.md && git add -A && git commit -qm changelog
    expect 0 "a CHANGELOG.md under a frozen path passes"
    git mv src/Eolent.Parties/Eolent.Parties/A.cs src/Eolent.Kernel/A.cs && git commit -qm move
    expect 1 "a move out of a frozen path is refused"
    git rm -q src/Eolent.Parties/Eolent.Parties/A.cs && git commit -qm delete
    expect 1 "a deletion of a frozen file is refused"
    printf 'x' > "src/Eolent.Parties/Eolent.Parties/Přehled.cs" && git add -A && git commit -qm unicode
    expect 1 "a frozen file with a non-ASCII name is refused"
    echo x > samples/erp/Program.cs && git add -A && git commit -qm sample
    expect 1 "a new file in the sample is refused"
  ) || return 1
  echo "The frozen-copies check refuses what it should."
}

script=$(cd "$(dirname "$0")" && pwd)/$(basename "$0")
if [[ "${1:-}" == "--self-test" ]]; then
  self_test
else
  [[ $# == 2 ]] || { echo "usage: $0 <base> <head> | --self-test"; exit 2; }
  check "$1" "$2"
fi
