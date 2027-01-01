#!/usr/bin/env bash
# Runs the documents (docs/getting-started.md, then docs/tutorial-ticket-tracker.md, then docs/single-deployment.md) the way a reader follows them (plan GL5): every command in a block marked `bash run` is executed in order on a clean folder,
# against the reference identity provider, and where a document shows the output of a command the script compares it. build/run-tutorial.py says what the blocks are and which ones are documented only.
# The packages and the templates come from this checkout (the documents' own step 2 packs and installs them), into a work folder; the global state it touches (the installed templates) is removed at the end.
# Needs: Docker, jq, curl, python3, Node.js, a clone of the hub (HUB) at the commit of build/hub-ref.txt, the .NET SDK of global.json, and the reference identity provider up and bootstrapped (deploy/reference-idp/up.sh and bootstrap.sh) and not used by the second part of this script before:
# the tutorial creates the organisation Initech and the single-deployment page the organisation Contoso, which add-tenant.sh refuses to create twice (up.sh reset, up.sh, bootstrap.sh for another run).
# The conformance suite runs twice: against the tutorial's multi application and against the single application of docs/single-deployment.md (with EOLENT_REQUIRE_ALL_PRINCIPALS=1).
# Usage: build/check-tutorial.sh   (from the repository root)
set -euo pipefail

root="$(pwd)"
[ -f "$root/docs/getting-started.md" ] && [ -d "$root/deploy/reference-idp" ] || { echo "Run build/check-tutorial.sh from the repository root." >&2; exit 2; }
work="$(mktemp -d)"
# The template engine keeps what `dotnet new install` adds under the CLI home: a home of its own leaves the templates installed on this machine alone, and goes away with $work.
export DOTNET_CLI_HOME="$work/home" DOTNET_GENERATE_ASPNET_CERTIFICATE=false
cleanup() {
  docker rm -f tickets-pg helpdesk-pg >/dev/null 2>&1 || true
  # A process that is still shutting down can write into the folder while it is removed ("Directory not empty"): that must not fail a check whose steps all passed.
  rm -rf "$work" || { sleep 2; rm -rf "$work" || true; }
}
trap cleanup EXIT

export EOLENT_DOTNET="$root"
export WORK="$work"
# The reference provider's folder may be another checkout's (the one whose stack is up): IDP says so.
export IDP="${IDP:-$root/deploy/reference-idp}"
# A package cache of this run only: the feed is packed under a version that an earlier run may have packed too, and NuGet would keep the old copy.
export NUGET_PACKAGES="$work/packages"

# The conformance part of the tutorial runs the hub's suite: a clone of eolent/eolent at the commit of build/hub-ref.txt, and Node.js.
export HUB="${HUB:-}"
[ -n "$HUB" ] && [ -d "$HUB/conformance/tests" ] || { echo "Set HUB to a clone of eolent/eolent at the commit in build/hub-ref.txt: it holds the conformance suite that the tutorial runs." >&2; exit 1; }
[ "$(git -C "$HUB" rev-parse HEAD 2>/dev/null)" = "$(tr -d '[:space:]' < "$root/build/hub-ref.txt")" ] || { echo "HUB is not at the commit of build/hub-ref.txt: git -C \"\$HUB\" checkout \$(cat build/hub-ref.txt)" >&2; exit 1; }
command -v node >/dev/null || { echo "Node.js (22 or later) is needed for the conformance suite." >&2; exit 1; }
"$IDP/login.sh" admin@acme.test >/dev/null 2>&1 || { echo "The reference identity provider is not up and bootstrapped (deploy/reference-idp/up.sh, bootstrap.sh)." >&2; exit 1; }
docker info >/dev/null 2>&1 || { echo "Docker is not running." >&2; exit 1; }
# The documents start their databases with `docker run ... postgres:17-alpine`: the image is pulled first, with retries, so that those commands find it locally.
. "$root/build/retry.sh"
pull_image postgres:17-alpine
for port in 5190 5191; do
  if ss -ltn 2>/dev/null | grep -q ":$port " || (command -v lsof >/dev/null && lsof -iTCP:$port -sTCP:LISTEN >/dev/null 2>&1); then echo "Port $port is in use: the documents run their hosts on 5190 and 5191." >&2; exit 1; fi
done

python3 build/run-tutorial.py docs/getting-started.md docs/tutorial-ticket-tracker.md docs/single-deployment.md
