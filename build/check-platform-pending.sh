#!/usr/bin/env bash
# The release gate for the pending list (docs/plans/coupled-pr-ci.md of the hub, section 4.5): build/platform-pending.txt may be non-empty on main, but a release must not be packed from it,
# because an operation on the list is not compared with the kit's description.
# Usage: build/check-platform-pending.sh [file]    (default build/platform-pending.txt; exits 1 and prints the ids when the file holds anything but blank lines and # comments)
#        build/check-platform-pending.sh --self-test    (runs the rule over a table of cases; CI runs it on every pull request)
set -euo pipefail

# Prints the lines of a file that are neither blank nor a comment.
entries() { grep -vE '^[[:space:]]*(#.*)?$' "$1" || true; }

if [[ "${1:-}" == "--self-test" ]]; then
  failed=0
  dir="$(mktemp -d)"
  trap 'rm -rf "$dir"' EXIT
  expect() { # expect <accepted|refused> <file content>
    local want="$1" got=accepted
    printf '%b' "$2" > "$dir/case.txt"
    [[ -z "$(entries "$dir/case.txt")" ]] || got=refused
    if [[ "$got" != "$want" ]]; then echo "FAIL: '$2' was $got, expected $want." >&2; failed=1; fi
  }
  expect accepted ''
  expect accepted '\n\n'
  expect accepted '# a comment\n'
  expect accepted '   \n\t\n  # an indented comment\n'
  expect accepted '# one\n\n# two'
  expect refused 'identityUsersResetSignIn\n'
  expect refused '# a comment\nidentityUsersResetSignIn'
  expect refused 'identityUsersResetSignIn # a trailing comment\n'
  expect refused '\n  tenantsList\n'
  expect refused '#\nx\n#'
  [[ "$failed" == 0 ]] && echo "The pending list gate behaves as written."
  exit "$failed"
fi

file="${1:-build/platform-pending.txt}"
[[ -f "$file" ]] || { echo "$file does not exist." >&2; exit 1; }
found="$(entries "$file")"
if [[ -n "$found" ]]; then
  echo "$file is not empty: these operations are not compared with the kit's description, and a release must not ship with that:" >&2
  echo "$found" >&2
  echo "Bump build/react-ref.txt to the kit that has the same change and remove the ids (docs/plans/coupled-pr-ci.md, section 4.4)." >&2
  exit 1
fi
echo "The pending list is empty."
