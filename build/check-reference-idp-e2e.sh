#!/usr/bin/env bash
# The end-to-end check of the reference identity provider (plan GL4a step 3): an application generated with `eolent new` accepts the tokens of the reference ZITADEL, signs people in through the identity
# module with Identity:AutoProvision OFF (the first administrator by the invitation of Tenants:Bootstrap, a second user by an invitation from the administrator), answers GET /api/v1/me/access, and keeps two
# tenants apart. A host operator creates the second tenant and add-tenant.sh gives it an organisation with that tenant's id.
# It creates the organisation Globex, so it needs a stack that has not run it before (`up.sh reset`, `up.sh`, `bootstrap.sh`): a second run is refused by add-tenant.sh because the claim target has bound Globex to the first run's tenant.
# Usage: build/check-reference-idp-e2e.sh   (from the repository root; it builds Release first, with deploy/reference-idp/up.sh and bootstrap.sh done; Docker for a PostgreSQL)
set -euo pipefail
"$(dirname "$0")/build-release.sh"

root="$(pwd)"
idp="$root/deploy/reference-idp"
work="$(mktemp -d)"
# The template engine keeps what `dotnet new install` adds under the CLI home: a home of its own leaves the templates installed on this machine alone, and goes away with $work.
export DOTNET_CLI_HOME="$work/home" DOTNET_GENERATE_ASPNET_CERTIFICATE=false
pg="eolent-e2e-pg-$$"
hostpid=""
cleanup() {
  local status=$?
  if [ -n "$hostpid" ]; then pkill -P "$hostpid" 2>/dev/null || true; kill "$hostpid" 2>/dev/null || true; fi
  if [ "$status" != 0 ] || [ "$failed" != 0 ]; then [ -z "${hostlog:-}" ] || { echo "--- the host's log"; tail -n 80 "$hostlog" || true; } >&2; fi
  docker rm -f "$pg" >/dev/null 2>&1 || true
  # A process that is still shutting down can write into the folder while it is removed ("Directory not empty"): that must not fail a check whose steps all passed.
  rm -rf "$work" || { sleep 2; rm -rf "$work" || true; }
}
failed=0
trap cleanup EXIT
ok() { echo "ok    $*"; }
bad() { echo "FAIL  $*" >&2; failed=1; }
# expect STATUS EXPECTED DESCRIPTION
expect() { if [ "$1" = "$2" ]; then ok "$3 ($1)"; else bad "$3: expected $2, got $1"; fi; }

# This check creates the organisation Globex, so a stack that has run it before is refused up front (the host's database is new each run, but the claim target has bound Globex to the earlier tenant).
# shellcheck disable=SC1091
existing="$( source "$idp/lib.sh"; find_org "$(admin_token)" Globex )" || { echo "Could not ask ZITADEL whether the organisation Globex exists (is the stack up and bootstrapped?)." >&2; exit 1; }
[ -z "$existing" ] || { echo "This stack has run the check before (the organisation Globex exists): run deploy/reference-idp/up.sh reset, up.sh and bootstrap.sh first." >&2; exit 1; }

# --- 1. the application, from packages of this checkout -------------------------------------------------------------------------------------------------------------------------------------
feed="$work/feed"; mkdir -p "$feed"
export NUGET_PACKAGES="$work/packages"
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -n 1)
dotnet pack Eolent.sln -c Release -o "$feed" --no-build >/dev/null 2>&1
dotnet new install "$root/templates/eolent-app" >/dev/null
cd "$work"
dotnet tool install Eolent.Cli --tool-path "$work/tools" --add-source "$feed" --version "$version" >/dev/null
"$work/tools/eolent" new Tickets --tenancy multi >/dev/null
cd Tickets
cat > nuget.config <<NUGET
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
NUGET
dotnet restore src/Tickets.Host >/dev/null
dotnet build src/Tickets.Host --no-restore -c Release 2>&1 | grep -E "error|Build succeeded" | sort -u

# --- 2. a PostgreSQL and the host, configured by deploy/reference-idp/host-env.sh ----------------------------------------------------------------------------------------------------
image="$(sed -n 's/^POSTGRES_IMAGE=//p' "$idp/.stack/.env")"
. "$root/build/retry.sh"
pull_image "$image"
docker run -d --name "$pg" -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=tickets_e2e -p 127.0.0.1::5432 "$image" >/dev/null
port="$(docker port "$pg" 5432/tcp | head -n 1 | sed 's/.*://')"
# Ready means a query over TCP works: the temporary server of the image's first start listens on the socket only, so a socket check (pg_isready) can pass before the real server is up.
ready=0
for _ in $(seq 1 90); do
  if docker exec -e PGPASSWORD=postgres "$pg" psql -h 127.0.0.1 -U postgres -d tickets_e2e -tAc 'select 1' >/dev/null 2>&1; then ready=1; break; fi
  sleep 1
done
[ "$ready" = 1 ] || { echo "PostgreSQL did not answer over TCP within 90 seconds" >&2; exit 1; }
# A separate assignment, so that a failing host-env.sh stops the script here (export would hide its exit status).
settings="$("$idp/host-env.sh")"
# shellcheck disable=SC2086
export $settings
export APP_CONNECTION="Host=127.0.0.1;Port=$port;Username=postgres;Password=postgres;Database=tickets_e2e"
export ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5189
# Telemetry is on for this host (nothing listens at the endpoint: the exporter must not get in the way of the host).
export OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:4317
hostlog="$work/host.log"
dotnet run --project src/Tickets.Host --no-build -c Release >"$hostlog" 2>&1 &
hostpid=$!
base="http://127.0.0.1:5189"
for _ in $(seq 1 90); do
  curl -fsS -o /dev/null "$base/openapi/v1.json" 2>/dev/null && break
  kill -0 "$hostpid" 2>/dev/null || { echo "the host exited while starting" >&2; exit 1; }
  sleep 1
done

# --- 3. calls ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------
# call TOKEN METHOD PATH [JSON] [extra curl args...]: prints the status, leaves the body in $work/body
call() {
  local token="$1" method="$2" path="$3" data="${4:-}"
  shift $(( $# < 4 ? $# : 4 ))
  local args=(-sS -o "$work/body" -w '%{http_code}' -X "$method" -H "Authorization: Bearer $token" -H "Content-Type: application/json")
  [ -z "$data" ] || args+=(-d "$data")
  curl "${args[@]}" "$@" "$base$path"
}

echo "-- the health endpoints (no token, no tenant)"
expect "$(curl -sS -o "$work/body" -w '%{http_code}' "$base/health/live")" 200 "GET /health/live"
expect "$(curl -sS -o "$work/body" -w '%{http_code}' "$base/health/ready")" 200 "GET /health/ready"
[ "$(jq -r .status "$work/body")" = ready ] && ok "the readiness body says ready" || bad "unexpected readiness body: $(cat "$work/body")"

acme_admin="$("$idp/login.sh" admin@acme.test)"
acme_user="$("$idp/login.sh" user@acme.test)"

echo "-- the first administrator (invitation from Tenants:Bootstrap, AutoProvision off)"
code=000
for _ in $(seq 1 30); do code="$(call "$acme_admin" GET /api/v1/me/access)" || code=000; [ "$code" = 200 ] && break; sleep 1; done
expect "$code" 200 "admin@acme.test signs in and reads /api/v1/me/access"
[ "$(jq -r '.tenantName // empty' "$work/body")" = "Acme" ] && ok "the access response names the tenant (tenantName)" || bad "the access response has no tenantName Acme: $(cat "$work/body")"
grep -q 'Identity.Users.Invite' "$work/body" && ok "the administrator holds Identity.Users.Invite" || bad "the administrator's access lacks Identity.Users.Invite: $(cat "$work/body")"

echo "-- a person without an invitation (AutoProvision off)"
expect "$(call "$acme_user" GET /api/v1/me/access)" 401 "user@acme.test has no invitation yet"

echo "-- the administrator invites a user; the first sign-in binds the invitation"
expect "$(call "$acme_admin" POST /api/v1/users '{"email":"user@acme.test","displayName":"Acme user"}' -H "Idempotency-Key: e2e-invite-user-1")" 201 "the administrator invites user@acme.test"
expect "$(call "$acme_user" GET /api/v1/me/access)" 200 "user@acme.test signs in after the invitation"
grep -q 'Identity.Users.Invite' "$work/body" && bad "the invited user holds Identity.Users.Invite without a role" || ok "the invited user holds no administrator permission"
expect "$(call "$acme_user" GET /api/v1/users)" 403 "the user without a role cannot list users"

echo "-- the host operator creates a second tenant; add-tenant.sh gives it an organisation with that tenant's id"
operator="$("$idp/login.sh" zitadel-admin@eolent-host.localhost)"
expect "$(call "$operator" GET /api/v1/tenants)" 200 "the host operator lists the tenants"
expect "$(call "$operator" POST /api/v1/tenants '{"slug":"globex","name":"Globex","administrator":{"email":"admin@globex.test"}}')" 201 "the host operator creates the tenant Globex"
globex_id="$(jq -r .id "$work/body")"
[ -n "$globex_id" ] && [ "$globex_id" != null ] || { bad "no tenant id in: $(cat "$work/body")"; exit 1; }
"$idp/add-tenant.sh" "$globex_id" Globex admin@globex.test >/dev/null
globex_admin="$("$idp/login.sh" admin@globex.test)"
code=000
for _ in $(seq 1 30); do code="$(call "$globex_admin" GET /api/v1/me/access)" || code=000; [ "$code" = 200 ] && break; sleep 1; done
expect "$code" 200 "admin@globex.test signs in to the new tenant"
[ "$(jq -r '.tenantName // empty' "$work/body")" = "Globex" ] && ok "the access response of the new tenant names it (Globex)" || bad "the access response of Globex has no tenantName Globex: $(cat "$work/body")"

echo "-- two tenants stay apart"
expect "$(call "$globex_admin" GET /api/v1/users)" 200 "the Globex administrator lists the users of Globex"
grep -q 'admin@globex.test' "$work/body" && ok "the Globex user list holds the Globex administrator" || bad "the Globex user list lacks the Globex administrator: $(cat "$work/body")"
if grep -q 'acme.test' "$work/body"; then bad "the Globex user list shows an Acme user"; else ok "the Globex user list holds no Acme user"; fi
acme_id="$(cat "$idp/.stack/secrets/first-tenant-id")"
expect "$(call "$globex_admin" GET /api/v1/users "" -H "X-Eolent-Tenant: $acme_id")" 403 "the Globex administrator naming the Acme tenant is refused"
expect "$(call "$acme_admin" GET /api/v1/tenants)" 403 "a tenant administrator cannot use the host operations"

exit "$failed"
