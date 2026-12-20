#!/usr/bin/env bash
# The browser proof of the web project of an application (docs/plans/entity-add-ui.md, GL1d). LOCAL USE AND CI ONLY.
# It runs the generated application (host with a PostgreSQL, signing in at the reference identity provider of deploy/reference-idp) and its web project (the Vite dev server, which proxies /api to the host),
# gives the tenant Acme a read-only role and a user with it, and has Playwright sign in as a browser would: the administrator creates a ticket (a status of fixed values, a priority from the lookup's starting rows) and finds it again after a reload, then creates a comment by choosing a ticket in the picker (the detail names the ticket); the read-only user sees the
# ticket and has no create button; a person who signs in with a wrong password stays out.
# Usage: build/web-browser/run.sh <application folder>   (the application of build/check-web-template.sh: web/ installed and synced, the host built in Release; the reference provider up and bootstrapped; Docker)
# Optional:
#   EOLENT_BROWSER_RESULTS=<folder>    keeps traces and logs of a failure there
#   EOLENT_BROWSER_SKIP_INSTALL=1      skips `playwright install` when Chromium is there already
#   EOLENT_BROWSER_BEFORE=<command>    runs that command against the running application before the proof's tests, in the folder this script was started from, with the same environment and
#                                      ADMIN_TOKEN, the administrator's access token (valid for one hour, the lifetime bootstrap.sh sets; it is not renewed). eolent-react's CI takes the screenshots of
#                                      the web project this way (its plan DS1i), before the proof's tests add their records.
#   EOLENT_REFERENCE_IDP=<folder>      the reference provider of another clone (a worktree has no bootstrapped provider of its own, and only one can run)
set -euo pipefail

caller="$(pwd)"
app="$(cd "${1:?usage: build/web-browser/run.sh <application folder>}" && pwd)"
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
idp="$(cd "${EOLENT_REFERENCE_IDP:-$here/../../deploy/reference-idp}" && pwd)"
work="$(mktemp -d)"
pg="eolent-browser-pg-$$"
hostpid=""
webpid=""
hostlog="$work/host.log"
weblog="$work/web.log"
cleanup() {
  local status=$?
  for pid in "$hostpid" "$webpid"; do
    if [ -n "$pid" ]; then pkill -P "$pid" 2>/dev/null || true; kill "$pid" 2>/dev/null || true; fi
  done
  if [ "$status" != 0 ]; then
    { echo "--- the host's log (warnings, errors and the last lines that are not SQL)"; grep -vE "^ +|Microsoft.EntityFrameworkCore.Database.Command" "$hostlog" 2>/dev/null | tail -n 40; echo "--- the web server's log"; tail -n 30 "$weblog" 2>/dev/null; } >&2 || true
    [ -z "${EOLENT_BROWSER_RESULTS:-}" ] || { mkdir -p "$EOLENT_BROWSER_RESULTS" && cp "$hostlog" "$weblog" "$EOLENT_BROWSER_RESULTS/" 2>/dev/null || true; }
    # What Playwright kept (traces, screenshots) for a person to open; CI uploads this folder.
    if [ -d "$work/results" ] && [ -n "${EOLENT_BROWSER_RESULTS:-}" ]; then mkdir -p "$EOLENT_BROWSER_RESULTS" && cp -R "$work/results/." "$EOLENT_BROWSER_RESULTS/" || true; fi
  fi
  docker rm -f "$pg" >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT

[ -s "$idp/.stack/secrets/client-id" ] || { echo "The reference identity provider is not bootstrapped: run deploy/reference-idp/up.sh and bootstrap.sh." >&2; exit 1; }
for port in 5189 5173; do
  if curl -fsS -o /dev/null --max-time 2 "http://127.0.0.1:$port/" 2>/dev/null || curl -fsS -o /dev/null --max-time 2 "http://localhost:$port/" 2>/dev/null; then
    echo "Something already answers on port $port." >&2; exit 1
  fi
done

# --- the host -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------
image="$(sed -n 's/^POSTGRES_IMAGE=//p' "$idp/.stack/.env")"
. "$(dirname "${BASH_SOURCE[0]}")/../retry.sh"
pull_image "$image"
docker run -d --name "$pg" -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=tickets_browser -p 127.0.0.1::5432 "$image" >/dev/null
port="$(docker port "$pg" 5432/tcp | head -n 1 | sed 's/.*://')"
ready=0
for _ in $(seq 1 90); do
  if docker exec -e PGPASSWORD=postgres "$pg" psql -h 127.0.0.1 -U postgres -d tickets_browser -tAc 'select 1' >/dev/null 2>&1; then ready=1; break; fi
  sleep 1
done
[ "$ready" = 1 ] || { echo "PostgreSQL did not answer over TCP within 90 seconds" >&2; exit 1; }
settings="$("$idp/host-env.sh")"
cd "$app"
(
  # shellcheck disable=SC2086
  export $settings
  export APP_CONNECTION="Host=127.0.0.1;Port=$port;Username=postgres;Password=postgres;Database=tickets_browser"
  export ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5189
  exec dotnet run --project src/Tickets.Host --no-build -c Release
) >"$hostlog" 2>&1 &
hostpid=$!
api="http://127.0.0.1:5189"
answered=0
for _ in $(seq 1 90); do
  if curl -fsS -o /dev/null "$api/openapi/v1.json" 2>/dev/null; then answered=1; break; fi
  kill -0 "$hostpid" 2>/dev/null || { echo "the host exited while starting" >&2; exit 1; }
  sleep 1
done
[ "$answered" = 1 ] || { echo "The host did not answer at $api within 90 seconds" >&2; exit 1; }

# --- the tenant's data: a read-only role and a user with it ---------------------------------------------------------------------------------------------------------------------------------------
call() { # call TOKEN METHOD PATH [JSON]: prints the status, leaves the body in $work/body
  local token="$1" method="$2" path="$3" data="${4:-}"
  local args=(-sS -o "$work/body" -w '%{http_code}' -X "$method" -H "Authorization: Bearer $token" -H "Content-Type: application/json")
  [ -z "$data" ] || args+=(-d "$data")
  curl "${args[@]}" "$api$path"
}
need() { # need STATUS EXPECTED WHAT
  [ "$1" = "$2" ] || { echo "$3: expected $2, got $1: $(cat "$work/body")" >&2; exit 1; }
}
admin="$("$idp/login.sh" admin@acme.test)"
code=000
for _ in $(seq 1 30); do code="$(call "$admin" GET /api/v1/me/access)" || code=000; [ "$code" = 200 ] && break; sleep 1; done
need "$code" 200 "The administrator of Acme cannot sign in to the host"
grep -q 'Tracker.Tickets.Create' "$work/body" || { echo "The administrator does not hold Tracker.Tickets.Create: $(cat "$work/body")" >&2; exit 1; }
need "$(call "$admin" POST /api/v1/roles '{"name":"Ticket reader","description":"Reads tickets, creates none"}')" 201 "The role was not created"
role="$(jq -r .id "$work/body")"
need "$(call "$admin" POST "/api/v1/roles/$role/grants" '{"permissions":["Tracker.Tickets.Read","Tracker.Priorities.Read"]}')" 200 "The role was not given Tracker.Tickets.Read and Tracker.Priorities.Read (the ticket's priority is a select of the Priority lookup)"
status="$(call "$admin" POST /api/v1/users "{\"email\":\"user@acme.test\",\"displayName\":\"Acme reader\",\"roleIds\":[\"$role\"]}")"
need "$status" 201 "The reader was not invited"

# The reader signs in to the host once here (the first sign-in binds the invitation), so that a failure of the browser test is not a failure of the setup.
reader="$("$idp/login.sh" user@acme.test)"
code=000
for _ in $(seq 1 30); do code="$(call "$reader" GET /api/v1/me/access)" || code=000; [ "$code" = 200 ] && break; sleep 1; done
need "$code" 200 "The reader cannot sign in to the host"
grep -q 'Tracker.Tickets.Read' "$work/body" && ! grep -q 'Tracker.Tickets.Create' "$work/body" || { echo "The reader's access is not read-only: $(cat "$work/body")" >&2; exit 1; }

# --- the web project -----------------------------------------------------------------------------------------------------------------------------------------------------------------------------
cd "$app/web"
"$idp/web-env.sh" > .env.local
EOLENT_API_URL="$api" npx vite --host localhost --port 5173 --strictPort >"$weblog" 2>&1 &
webpid=$!
answered=0
for _ in $(seq 1 60); do
  if curl -fsS -o /dev/null "http://localhost:5173/" 2>/dev/null; then answered=1; break; fi
  kill -0 "$webpid" 2>/dev/null || { echo "the web server exited while starting" >&2; exit 1; }
  sleep 1
done
[ "$answered" = 1 ] || { echo "The web server did not answer at http://localhost:5173/ within 60 seconds" >&2; exit 1; }

# --- the browser ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------
cd "$here"
npm ci --no-audit --no-fund 2>&1 | tail -2
if [ -z "${EOLENT_BROWSER_SKIP_INSTALL:-}" ]; then
  npx playwright install --with-deps chromium 2>&1 | tail -2
fi
password_of() { awk -F'\t' -v u="$1" '$1 == u { print $2 }' "$idp/.stack/secrets/users.tsv"; }
IDP_URL="$(bash -c 'source "$1/lib.sh" && base_url' _ "$idp")"; export IDP_URL
export WEB_URL="http://localhost:5173" API_URL="$api" PLAYWRIGHT_OUTPUT="$work/results"
export ADMIN_EMAIL=admin@acme.test ADMIN_PASSWORD="$(password_of admin@acme.test)"
export READER_EMAIL=user@acme.test READER_PASSWORD="$(password_of user@acme.test)"
[ -n "$ADMIN_PASSWORD" ] && [ -n "$READER_PASSWORD" ] || { echo "The passwords of the Acme users are not in users.tsv." >&2; exit 1; }
if [ -n "${EOLENT_BROWSER_BEFORE:-}" ]; then
  echo "The caller's browser checks (EOLENT_BROWSER_BEFORE), before the proof's own tests."
  # set -e would stop here too; the message says which part failed, so a failure of the caller's checks is not read as one of the proof.
  (cd "$caller" && ADMIN_TOKEN="$admin" bash -c "$EOLENT_BROWSER_BEFORE") || { echo "The caller's command (EOLENT_BROWSER_BEFORE) failed; the proof's own tests did not run." >&2; exit 1; }
fi
npx playwright test
echo "The browser proof passed."
