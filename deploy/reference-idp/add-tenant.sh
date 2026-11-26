#!/usr/bin/env bash
# Creates an organisation of the reference identity provider for an EXISTING Eolent tenant: the organisation's metadata holds the tenant id (the claim target puts it into every token), and the
# organisation gets one verified human user per e-mail address and one machine user for service calls. LOCAL USE ONLY.
#   ./add-tenant.sh <tenant-id (UUID)> <name> [e-mail ...]       (default user: admin@<name>.test)
# Passwords and the machine user's secret are generated and written to .stack/secrets/ (users.tsv, service-<slug>.env). Safe to run again: nothing that exists is changed. Refused: an organisation that
# belongs to another tenant, a tenant that the claim target has already bound to another organisation (and the reverse).
# shellcheck source=lib.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"

[ "$#" -ge 2 ] || die "usage: add-tenant.sh <tenant-id (UUID)> <name> [e-mail ...]"
TENANT="$1"; NAME="$2"; shift 2
is_uuid "$TENANT" || die "the tenant id must be a lower-case UUID (the id of a tenant of your Eolent application), got '$TENANT'"
[[ "$NAME" =~ ^[A-Za-z0-9][A-Za-z0-9\ ._-]*$ ]] || die "the name may contain letters, digits, spaces, dot, underscore and dash only"
SLUG="$(printf '%s' "$NAME" | tr 'A-Z' 'a-z' | sed 's/[^a-z0-9]/-/g')"
[ "$#" -gt 0 ] || set -- "admin@$SLUG.test"
for MAIL in "$@"; do [[ "$MAIL" =~ ^[A-Za-z0-9._+-]+@[A-Za-z0-9.-]+$ ]] || die "not an e-mail address: $MAIL"; done

refuse_unless_local
[ -f "$SECRETS/project-id" ] || die "run ./bootstrap.sh first"
ADMIN="$(admin_token)"

ORG="$(find_org "$ADMIN" "$NAME")"
# The claim target keeps the first binding of each tenant (.stack/claims-state/bindings.json). Refuse here what it would refuse later in every token (no tenant_id, a 401 from the kernel).
BINDINGS="$CLAIMS_STATE/bindings.json"
if [ -s "$BINDINGS" ]; then
  BOUND_TO="$(jq -r --arg t "$TENANT" '.Organisations | to_entries[] | select(.value==$t) | .key' "$BINDINGS" | head -n 1)"
  if [ -n "$BOUND_TO" ] && [ "$BOUND_TO" != "$ORG" ]; then die "tenant $TENANT is already bound to organisation $BOUND_TO; the claim target would give no tenant_id to '$NAME'. Use another tenant id, or ./up.sh reset."; fi
  if [ -n "$ORG" ]; then
    BOUND_TENANT="$(jq -r --arg o "$ORG" '.Organisations[$o] // empty' "$BINDINGS")"
    if [ -n "$BOUND_TENANT" ] && [ "$BOUND_TENANT" != "$TENANT" ]; then die "organisation '$NAME' is bound to tenant $BOUND_TENANT in the claim target; it would refuse $TENANT. Use that tenant id, or ./up.sh reset."; fi
  fi
fi
if [ -n "$ORG" ]; then
  EXISTING="$(org_tenant "$ADMIN" "$ORG")"
  if [ -n "$EXISTING" ] && [ "$EXISTING" != "$TENANT" ]; then die "organisation '$NAME' already belongs to tenant $EXISTING, not $TENANT"; fi
else
  ORG="$(api "$ADMIN" POST /management/v1/orgs "{\"name\":\"$NAME\"}" | jq -r .id)"
  echo "created organisation '$NAME' ($ORG)"
fi
api "$ADMIN" POST "/v2/organizations/$ORG/metadata" "{\"metadata\":[{\"key\":\"tenant_id\",\"value\":\"$(b64 "$TENANT")\"}]}" >/dev/null
echo "organisation '$NAME' ($ORG) carries tenant_id $TENANT"

touch "$SECRETS/users.tsv"; chmod 600 "$SECRETS/users.tsv"
for MAIL in "$@"; do
  if [ -n "$(find_user "$ADMIN" "$ORG" "$MAIL")" ]; then echo "user $MAIL exists"; continue; fi
  PASSWORD="$(new_password)"
  api "$ADMIN" POST /v2/users/human "{\"organization\":{\"orgId\":\"$ORG\"},\"username\":\"$MAIL\",\"profile\":{\"givenName\":\"${MAIL%%@*}\",\"familyName\":\"$NAME\"},\"email\":{\"email\":\"$MAIL\",\"isVerified\":true},\"password\":{\"password\":\"$PASSWORD\",\"changeRequired\":false}}" >/dev/null
  printf '%s\t%s\t%s\t%s\n' "$MAIL" "$PASSWORD" "$ORG" "$TENANT" >> "$SECRETS/users.tsv"
  echo "created user $MAIL (password in .stack/secrets/users.tsv)"
done

SERVICE="$SLUG-service"
if [ -z "$(find_user "$ADMIN" "$ORG" "$SERVICE")" ]; then
  ID="$(api "$ADMIN" POST /management/v1/users/machine "{\"userName\":\"$SERVICE\",\"name\":\"$NAME service\",\"accessTokenType\":\"ACCESS_TOKEN_TYPE_JWT\"}" "$ORG" | jq -r .userId)"
  SECRET="$(api "$ADMIN" PUT "/management/v1/users/$ID/secret" '{}' "$ORG")"
  write_secret "$SECRETS/service-$SLUG.env" "CLIENT_ID=$(jq -r .clientId <<<"$SECRET")
CLIENT_SECRET=$(jq -r .clientSecret <<<"$SECRET")
TENANT_ID=$TENANT"
  echo "created machine user $SERVICE (credentials in .stack/secrets/service-$SLUG.env)"
fi
