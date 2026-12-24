#!/usr/bin/env bash
# The security probes of the first security review (GL7, the first security review of the maintainers) as a check: a generated application with a module, two tenants, a tenant administrator of each, a user
# without a role and the host operator, all signed in at the reference identity provider, attacked from outside. What held at the review must go on holding:
#   - a tenant administrator naming the ids of the other tenant gets 404 for read, change, delete, grant, disable and assign, and sees nothing of it in a list or in the audit log;
#   - a tenant header that names another tenant is refused, with a tenant token and without a token;
#   - every operation of the host's description, called without a token, answers 401, except the public localization resources;
#   - a host permission or an unknown one cannot be granted to a tenant role, the administrator role cannot be changed or deleted, an unknown property (isAdministrator) is ignored,
#     and a tenant administrator may not use the host operations;
#   - the same Idempotency-Key from two tenants gives each its own result;
#   - errors are problem details with a trace id and no stack, and the host sends no stack trace or internal name;
#   - a disabled user is refused on the next call with a token that is still valid.
#   - a grantor gives only what they hold: a role manager cannot grant a permission it lacks, nor give itself or anyone the administrator role (S1 of the review, ADR 0011).
# Usage: build/check-security-probes.sh   (from the repository root, after `dotnet build Eolent.sln -c Release`, with deploy/reference-idp/up.sh and bootstrap.sh done; Docker for a PostgreSQL; jq, curl)
# It creates the organisation Hooli, so a stack that has run it before is refused (up.sh reset, up.sh, bootstrap.sh).
set -euo pipefail

root="$(pwd)"
idp="${IDP:-$root/deploy/reference-idp}"
work="$(mktemp -d)"
pg="eolent-probes-pg-$$"
hostpid=""
failed=0
cleanup() {
  local status=$?
  if [ -n "$hostpid" ]; then pkill -P "$hostpid" 2>/dev/null || true; kill "$hostpid" 2>/dev/null || true; fi
  if [ "$status" != 0 ] || [ "$failed" != 0 ]; then [ -z "${hostlog:-}" ] || { echo "--- the host's log"; tail -n 60 "$hostlog" || true; } >&2; fi
  docker rm -f "$pg" >/dev/null 2>&1 || true
  dotnet new uninstall "$root/templates/eolent-app" >/dev/null 2>&1 || true
  dotnet new uninstall "$root/templates/eolent-module" >/dev/null 2>&1 || true
  # A process that is still shutting down can write into the folder while it is removed ("Directory not empty"): that must not fail a check whose steps all passed.
  rm -rf "$work" || { sleep 2; rm -rf "$work" || true; }
}
trap cleanup EXIT
ok() { echo "ok    $*"; }
bad() { echo "FAIL  $*" >&2; failed=1; }
# expect GOT WANTED DESCRIPTION
expect() { if [ "$1" = "$2" ]; then ok "$3 ($1)"; else bad "$3: expected $2, got $1"; fi; }

# shellcheck disable=SC1091
existing="$( source "$idp/lib.sh"; find_org "$(admin_token)" Hooli )" || { echo "Could not ask the identity provider whether the organisation Hooli exists (is the stack up and bootstrapped?)." >&2; exit 1; }
[ -z "$existing" ] || { echo "This stack has run the probes before (the organisation Hooli exists): run deploy/reference-idp/up.sh reset, up.sh and bootstrap.sh first." >&2; exit 1; }

# --- the application, from packages of this checkout -----------------------------------------------------------------------------------------------------------------------------------------
feed="$work/feed"; mkdir -p "$feed"
export NUGET_PACKAGES="$work/packages"
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -n 1)
# Without --no-build: the checks that ran before this one in the same job left the build state in a way that makes a --no-build pack of the solution fail on a project that is not packable; a pack that builds is what the tutorial does too.
dotnet pack Eolent.sln -c Release -o "$feed" > "$work/pack.log" 2>&1 || { tail -n 20 "$work/pack.log"; echo "dotnet pack failed."; exit 1; }
dotnet new uninstall "$root/templates/eolent-app" >/dev/null 2>&1 || true
dotnet new uninstall "$root/templates/eolent-module" >/dev/null 2>&1 || true
dotnet new install "$root/templates/eolent-app" "$root/templates/eolent-module" >/dev/null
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
"$work/tools/eolent" module add Tracker --entity Ticket --plural Tickets --field title:string:required --field status:string:20:required >/dev/null
dotnet restore src/Tickets.Host >/dev/null
dotnet build src/Tickets.Host --no-restore -c Release >"$work/build.log" 2>&1 || { grep -E 'error' "$work/build.log" | sort -u >&2; echo "The generated application does not build." >&2; exit 1; }

# --- a PostgreSQL and the host, configured by deploy/reference-idp/host-env.sh ------------------------------------------------------------------------------------------------------------
image="$(sed -n 's/^POSTGRES_IMAGE=//p' "$idp/.stack/.env")"
. "$root/build/retry.sh"
pull_image "$image"
docker run -d --name "$pg" -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=probes -p 127.0.0.1::5432 "$image" >/dev/null
port="$(docker port "$pg" 5432/tcp | head -n 1 | sed 's/.*://')"
ready=0
for _ in $(seq 1 90); do
  if docker exec -e PGPASSWORD=postgres "$pg" psql -h 127.0.0.1 -U postgres -d probes -tAc 'select 1' >/dev/null 2>&1; then ready=1; break; fi
  sleep 1
done
[ "$ready" = 1 ] || { echo "PostgreSQL did not answer over TCP within 90 seconds" >&2; exit 1; }
settings="$("$idp/host-env.sh")"
# shellcheck disable=SC2086
export $settings
export APP_CONNECTION="Host=127.0.0.1;Port=$port;Username=postgres;Password=postgres;Database=probes"
export ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5192
hostlog="$work/host.log"
dotnet run --project src/Tickets.Host --no-build -c Release >"$hostlog" 2>&1 &
hostpid=$!
base="http://127.0.0.1:5192"
for _ in $(seq 1 90); do
  curl -fsS -o /dev/null "$base/openapi/v1.json" 2>/dev/null && break
  kill -0 "$hostpid" 2>/dev/null || { echo "the host exited while starting" >&2; exit 1; }
  sleep 1
done
curl -fsS -o /dev/null "$base/openapi/v1.json" 2>/dev/null || { echo "the host did not answer on $base within 90 seconds" >&2; failed=1; exit 1; }

# call TOKEN METHOD PATH [JSON] [extra curl args...]: prints the status, leaves the body in $work/body. An empty TOKEN sends none.
call() {
  local token="$1" method="$2" path="$3" data="${4:-}"
  shift $(( $# < 4 ? $# : 4 ))
  local args=(-sS -o "$work/body" -w '%{http_code}' -X "$method" -H "Content-Type: application/json")
  [ -z "$token" ] || args+=(-H "Authorization: Bearer $token")
  [ -z "$data" ] || args+=(-d "$data")
  curl "${args[@]}" "$@" "$base$path"
}
retry_until_200() { local code=000; for _ in $(seq 1 30); do code="$(call "$1" GET /api/v1/me/access)" || code=000; [ "$code" = 200 ] && return 0; sleep 1; done; return 1; }

# --- two tenants, a user without a role -----------------------------------------------------------------------------------------------------------------------------------------------------
acme_admin="$("$idp/login.sh" admin@acme.test)"
retry_until_200 "$acme_admin" || { echo "The administrator of Acme cannot sign in." >&2; exit 1; }
acme_id="$(jq -r .tenantId "$work/body")"
operator="$("$idp/login.sh" zitadel-admin@eolent-host.localhost)"
[ "$(call "$operator" POST /api/v1/tenants '{"slug":"hooli","name":"Hooli","administrator":{"email":"admin@hooli.test"}}')" = 201 ] || { echo "The host operator could not create Hooli: $(cat "$work/body")" >&2; exit 1; }
hooli_id="$(jq -r .id "$work/body")"
"$idp/add-tenant.sh" "$hooli_id" Hooli admin@hooli.test >/dev/null
hooli_admin="$("$idp/login.sh" admin@hooli.test)"
retry_until_200 "$hooli_admin" || { echo "The administrator of Hooli cannot sign in." >&2; exit 1; }
call "$acme_admin" POST /api/v1/users '{"email":"user@acme.test","displayName":"Limited"}' -H "Idempotency-Key: probe-user" >/dev/null
limited="$("$idp/login.sh" user@acme.test)"
retry_until_200 "$limited" || { echo "The user of Acme cannot sign in." >&2; exit 1; }
call "$acme_admin" GET /api/v1/users >/dev/null
acme_user_id="$(jq -r '.items[]|select(.email=="user@acme.test").id' "$work/body")"

expect "$(call "$acme_admin" POST /api/v1/tickets '{"title":"acme secret","status":"open"}' -H 'Idempotency-Key: probe-ticket')" 201 "Acme creates a ticket"
ticket="$(jq -r .id "$work/body")"
call "$acme_admin" POST /api/v1/roles '{"name":"Acme only","description":"x"}' >/dev/null
role="$(jq -r .id "$work/body")"
call "$hooli_admin" POST /api/v1/roles '{"name":"Hooli role","description":"x"}' >/dev/null
hooli_role="$(jq -r .id "$work/body")"
call "$hooli_admin" GET /api/v1/users >/dev/null
hooli_user_id="$(jq -r '.items[0].id' "$work/body")"
call "$acme_admin" GET "/api/v1/audit-logs?limit=5" >/dev/null
audit_id="$(jq -r '.items[0].id' "$work/body")"
[ -n "$ticket" ] && [ -n "$role" ] && [ -n "$hooli_role" ] && [ -n "$acme_user_id" ] && [ -n "$hooli_user_id" ] && [ -n "$audit_id" ] || { echo "The set-up did not leave the ids the probes need." >&2; exit 1; }
merge='Content-Type: application/merge-patch+json'

echo "-- the owner of those records reaches them (so that a 404 below means the boundary, not a route that is not there)"
expect "$(call "$acme_admin" GET "/api/v1/tickets/$ticket")" 200 "Acme reads its ticket"
version="$(jq -r .version "$work/body")"
expect "$(call "$acme_admin" PATCH "/api/v1/tickets/$ticket" '{"status":"in progress"}' -H "If-Match: \"$version\"" -H "$merge")" 200 "Acme changes its ticket"
expect "$(call "$acme_admin" GET "/api/v1/roles/$role")" 200 "Acme reads its role"
expect "$(call "$acme_admin" POST "/api/v1/roles/$role/grants" '{"permissions":["Tracker.Tickets.Read"]}')" 200 "Acme grants to its role"
expect "$(call "$acme_admin" PUT "/api/v1/users/$acme_user_id/roles/$role")" 200 "Acme gives its user its role"
expect "$(call "$acme_admin" GET "/api/v1/users/$acme_user_id")" 200 "Acme reads its user"
expect "$(call "$acme_admin" GET "/api/v1/audit-logs/$audit_id")" 200 "Acme reads its audit entry"
expect "$(call "$hooli_admin" PUT "/api/v1/users/$hooli_user_id/roles/$hooli_role")" 200 "Hooli gives its user its role"

echo "-- the administrator of Hooli naming the ids of Acme: 404 for each of them"
expect "$(call "$hooli_admin" GET "/api/v1/tickets/$ticket")" 404 "read a ticket"
expect "$(call "$hooli_admin" PATCH "/api/v1/tickets/$ticket" '{"status":"closed"}' -H 'If-Match: "x"' -H "$merge")" 404 "change a ticket"
expect "$(call "$hooli_admin" GET "/api/v1/roles/$role")" 404 "read a role"
expect "$(call "$hooli_admin" PATCH "/api/v1/roles/$role" '{"name":"hacked"}' -H 'If-Match: "x"' -H "$merge")" 404 "change a role"
expect "$(call "$hooli_admin" DELETE "/api/v1/roles/$role")" 404 "delete a role"
expect "$(call "$hooli_admin" POST "/api/v1/roles/$role/grants" '{"permissions":["Tracker.Tickets.Read"]}')" 404 "grant to a role"
expect "$(call "$hooli_admin" GET "/api/v1/users/$acme_user_id")" 404 "read a user"
expect "$(call "$hooli_admin" PATCH "/api/v1/users/$acme_user_id" '{"displayName":"x"}' -H 'If-Match: "x"' -H "$merge")" 404 "change a user"
expect "$(call "$hooli_admin" POST "/api/v1/users/$acme_user_id/actions/disable")" 404 "disable a user"
expect "$(call "$hooli_admin" PUT "/api/v1/users/$hooli_user_id/roles/$role")" 404 "give a user of Hooli a role of Acme"
expect "$(call "$acme_admin" PUT "/api/v1/users/$acme_user_id/roles/$hooli_role")" 404 "give a user of Acme a role of Hooli"
expect "$(call "$hooli_admin" GET "/api/v1/audit-logs/$audit_id")" 404 "read an audit entry"

echo "-- what a list shows (each query first as the owner, to see that it finds the record at all)"
call "$acme_admin" GET /api/v1/tickets >/dev/null
expect "$(jq -r --arg t "$ticket" '[.items[].id] | index($t) | if . == null then "absent" else "present" end' "$work/body")" present "the owner's tickets hold the ticket (control)"
call "$hooli_admin" GET /api/v1/tickets >/dev/null
expect "$(jq -r --arg t "$ticket" '[.items[].id] | index($t) | if . == null then "absent" else "present" end' "$work/body")" absent "the ticket of Acme in the tickets of Hooli"
call "$acme_admin" GET "/api/v1/audit-logs?limit=200" >/dev/null
expect "$(jq -r --arg t "$ticket" '[.items[] | select(.resource.id == $t)] | length | if . > 0 then "found" else "none" end' "$work/body")" found "the owner's audit log holds entries about the ticket (control)"
call "$hooli_admin" GET "/api/v1/audit-logs?limit=200" >/dev/null
expect "$(jq -r --arg t "$ticket" '[.items[] | select(.resource.id == $t)] | length' "$work/body")" 0 "entries about the ticket of Acme in the audit log of Hooli"
call "$acme_admin" GET /api/v1/users >/dev/null
expect "$(jq -r '[.items[].email | select(endswith("acme.test"))] | length | if . > 0 then "found" else "none" end' "$work/body")" found "the users of Acme hold users of acme.test (control)"
call "$hooli_admin" GET /api/v1/users >/dev/null
expect "$(jq -r '[.items[].email | select(endswith("acme.test"))] | length' "$work/body")" 0 "users of Acme in the users of Hooli"

echo "-- the tenant of a call is the one in the token"
expect "$(call "$hooli_admin" GET /api/v1/tickets "" -H "X-Eolent-Tenant: $acme_id")" 403 "a Hooli token naming Acme"
expect "$(call "" GET /api/v1/tickets "" -H "X-Eolent-Tenant: $acme_id")" 401 "no token naming an existing tenant"
expect "$(call "" GET /api/v1/tickets "" -H "X-Eolent-Tenant: 01a21e36-0000-7000-8000-000000000000")" 401 "no token naming an unknown tenant"
expect "$(call "$acme_admin" GET /api/v1/tenants)" 403 "a tenant administrator using the tenants of the host"
expect "$(call "$acme_admin" GET /api/v1/host/roles)" 403 "a tenant administrator using the host roles"
expect "$(call "$acme_admin" POST /api/v1/tenants '{"slug":"x1","name":"X","administrator":{"email":"a@x.test"}}')" 403 "a tenant administrator creating a tenant"

echo "-- no token: every operation of the description answers 401, except the public localization resources"
curl -fsS "$base/openapi/v1.json" > "$work/openapi.json"
operations=0; unexpected=""
while read -r method path; do
  operations=$((operations + 1))
  filled="$(sed -E 's/\{[A-Za-z]+\}/01a21e36-0000-7000-8000-000000000000/g' <<<"$path")"
  code="$(call "" "$method" "$filled" '{}')"
  case "$path" in /api/v1/localization/*) continue ;; esac
  [ "$code" = 401 ] || unexpected="$unexpected $method $path=$code"
done < <(jq -r '.paths | to_entries[] | .key as $p | .value | to_entries[] | select(.key | test("^(get|post|put|patch|delete)$")) | "\(.key | ascii_upcase) \($p)"' "$work/openapi.json")
[ "$operations" -eq 61 ] && ok "the description has $operations operations, the 61 of this host" || bad "the description has $operations operations, this host had 61 when the count was last set (42, the 8 of the settings module, the report of the mapping, the 8 of the departments, the reset of a sign-in and the names-only list of people): if an operation was added or removed on purpose, update the count here"
[ -z "$unexpected" ] && ok "no operation answers a call without a token with anything but 401" || bad "answered without a token:$unexpected"
expect "$(call "" GET /health/live)" 200 "GET /health/live without a token"
expect "$(call "" GET /health/ready)" 200 "GET /health/ready without a token"

echo "-- privilege paths"
expect "$(call "$acme_admin" POST "/api/v1/roles/$role/grants" '{"permissions":["Tenants.Tenants.Create"]}')" 400 "granting a host permission to a tenant role"
expect "$(call "$acme_admin" POST "/api/v1/roles/$role/grants" '{"permissions":["Nope.Nothing.Read"]}')" 400 "granting an unknown permission"
call "$acme_admin" GET /api/v1/roles >/dev/null
admin_role="$(jq -r '.items[] | select(.isAdministrator) | .id' "$work/body")"
# With the role's real version, so that the only reason left to refuse is the protection of the administrator role.
call "$acme_admin" GET "/api/v1/roles/$admin_role" >/dev/null
admin_version="$(jq -r .version "$work/body")"
expect "$(call "$acme_admin" PATCH "/api/v1/roles/$admin_role" '{"name":"x"}' -H "If-Match: \"$admin_version\"" -H "$merge")" 409 "changing the administrator role, with its current version"
expect "$(call "$acme_admin" DELETE "/api/v1/roles/$admin_role")" 409 "deleting the administrator role"
expect "$(call "$acme_admin" POST /api/v1/roles '{"name":"sneaky","description":"x","isAdministrator":true}')" 201 "creating a role with an isAdministrator property"
expect "$(jq -r .isAdministrator "$work/body")" false "the property isAdministrator of that role"

echo "-- an idempotency key belongs to a tenant"
call "$acme_admin" POST /api/v1/tickets '{"title":"A body","status":"open"}' -H 'Idempotency-Key: shared-key' >/dev/null; a="$(jq -r .id "$work/body")"
call "$hooli_admin" POST /api/v1/tickets '{"title":"H body","status":"open"}' -H 'Idempotency-Key: shared-key' >/dev/null
expect "$(jq -r .title "$work/body")" "H body" "the answer to Hooli with the key of Acme"
[ "$(jq -r .id "$work/body")" != "$a" ] && ok "Hooli does not get the ticket of Acme" || bad "Hooli got the ticket of Acme through a shared idempotency key"

echo "-- errors say what they must and nothing else"
expect "$(call "$acme_admin" POST /api/v1/tickets '{bad' -H 'Idempotency-Key: e1')" 400 "a malformed body"
jq -e '.code and .traceId and (.type | startswith("urn:eolent:error:"))' "$work/body" >/dev/null && ok "the error is problem details with a code and a trace id" || bad "the error is not problem details: $(cat "$work/body")"
expect "$(call "$acme_admin" GET /api/v1/tickets/not-a-guid)" 404 "an id that is not an id"
expect "$(call "$acme_admin" GET /api/v1/nothing)" 404 "an unknown route"
if grep -qiE 'stack|exception|   at |System\.|Microsoft\.|npgsql|select ' "$work/body"; then bad "an error body names an internal: $(cat "$work/body")"; else ok "no internal name in the error body"; fi
expect "$(call "$acme_admin" TRACE /api/v1/tickets)" 405 "a method that is not allowed"

expect "$(call "$limited" POST "/api/v1/users/$acme_user_id/actions/disable")" 403 "the user may not disable users before it is made a role manager (control; the user already holds the tracker permission that the earlier steps gave it, so a permission of the tracker would prove nothing here)"
echo "-- a grantor gives only what they hold (finding S1 of the review, ADR 0011): a role manager cannot reach a permission it lacks (the permission to disable users), nor the administrator role"
call "$acme_admin" POST /api/v1/roles '{"name":"Role manager","description":"manages roles, may not disable users"}' -H "Idempotency-Key: probe-s1-manager" >/dev/null
manager_role="$(jq -r .id "$work/body")"
expect "$(call "$acme_admin" POST "/api/v1/roles/$manager_role/grants" '{"permissions":["Identity.Roles.Create","Identity.Roles.Read","Identity.Roles.Grant","Identity.Users.AssignRoles","Identity.Users.Invite","Identity.Users.Read"]}')" 200 "the administrator makes a role manager"
expect "$(call "$acme_admin" PUT "/api/v1/users/$acme_user_id/roles/$manager_role")" 200 "the administrator gives the user the role manager role"
# The grants of a user are cached for up to 30 seconds: the first call that needs them is repeated until they are seen.
manager_ready=0
for attempt in $(seq 1 45); do
  if [ "$(call "$limited" POST /api/v1/roles "{\"name\":\"Made by the manager $attempt\"}" -H "Idempotency-Key: probe-s1-role-$attempt")" = 201 ]; then manager_ready=1; break; fi
  sleep 1
done
[ "$manager_ready" = 1 ] && ok "the role manager can create a role (control)" || bad "the role manager could not create a role: $(cat "$work/body")"
own_role="$(jq -r .id "$work/body")"
expect "$(call "$limited" POST "/api/v1/roles/$own_role/grants" '{"permissions":["Identity.Users.Disable"]}')" 403 "a role manager granting a permission it does not hold"
expect "$(jq -r .code "$work/body")" Eolent.PermissionNotHeld "the refusal says that the permission is not held"
expect "$(jq -r '.errors | length' "$work/body")" 1 "one item for the one permission"
expect "$(call "$limited" PUT "/api/v1/users/$acme_user_id/roles/$admin_role")" 403 "a role manager making itself an administrator"
expect "$(jq -r .code "$work/body")" Eolent.PermissionNotHeld "the refusal of the administrator role says the same"
expect "$(call "$limited" POST "/api/v1/users/$acme_user_id/actions/disable")" 403 "the role manager still may not disable users (what it could not grant itself)"
expect "$(call "$limited" POST /api/v1/users '{"email":"escalated@acme.test","roleIds":["'"$admin_role"'"]}' -H "Idempotency-Key: probe-s1-invite")" 403 "a role manager inviting a user with the administrator role"
expect "$(jq -r .code "$work/body")" Eolent.PermissionNotHeld "the refusal of the invitation says that the permission is not held (not that the invitation is forbidden)"

echo "-- a disabled user is refused on the next call, with a token that is still valid"
expect "$(call "$limited" GET /api/v1/me/access)" 200 "the user before"
expect "$(call "$acme_admin" POST "/api/v1/users/$acme_user_id/actions/disable")" 200 "the administrator disables the user"
expect "$(call "$limited" GET /api/v1/me/access)" 401 "the user with the same token after"

[ "$failed" = 0 ] && echo "What held at the review still holds." || { echo "A probe failed." >&2; exit 1; }
