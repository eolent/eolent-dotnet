#!/usr/bin/env bash
# Adds a person to an EXISTING organisation of the reference identity provider (one made by bootstrap.sh or add-tenant.sh): a verified human user with a generated password. LOCAL USE ONLY.
#   ./add-user.sh <e-mail> [organisation]      (default organisation: Acme, the first tenant)
# The password goes to .stack/secrets/users.tsv (./password.sh <e-mail> copies it, ./login.sh <e-mail> signs in). Safe to run again: a user that exists is not changed.
# The person can sign in to the application only after the application invites the same e-mail (the Users page, or POST /api/v1/users) and gives them a role.
# For a new tenant's organisation use ./add-tenant.sh; for a person of the host organisation, ./add-host-user.sh.
# shellcheck source=lib.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"

[ "$#" -ge 1 ] && [ "$#" -le 2 ] || die "usage: add-user.sh <e-mail> [organisation]"
MAIL="$1"; NAME="${2:-Acme}"
[[ "$MAIL" =~ ^[A-Za-z0-9._+-]+@[A-Za-z0-9.-]+$ ]] || die "not an e-mail address: $MAIL"
[[ "$NAME" =~ ^[A-Za-z0-9][A-Za-z0-9\ ._-]*$ ]] || die "the organisation name may contain letters, digits, spaces, dot, underscore and dash only"
refuse_unless_local
[ -f "$SECRETS/project-id" ] || die "run ./bootstrap.sh first"
ADMIN="$(admin_token)"
ORG="$(find_org "$ADMIN" "$NAME")"
[ -n "$ORG" ] || die "there is no organisation '$NAME'; ./add-tenant.sh <tenant-id> \"$NAME\" $MAIL creates one for a tenant of your application"
# The metadata is read here, not with org_tenant, so that a failed call stops with its error instead of looking like an organisation without a tenant.
METADATA="$(api "$ADMIN" POST "/v2/organizations/$ORG/metadata/search" '{}')" || die "cannot read the metadata of the organisation '$NAME' ($ORG)"
TENANT="$(jq -r '.metadata[]? | select(.key=="tenant_id") | .value' <<<"$METADATA" | head -n 1 | tr '_-' '/+' | base64 -d 2>/dev/null || true)"
[ -n "$TENANT" ] || die "the organisation '$NAME' has no tenant_id (the host organisation?); use ./add-host-user.sh for a person of the host"
# add-tenant.sh with the organisation's own tenant changes nothing that exists and adds the user
OUT="$("$IDP_DIR/add-tenant.sh" "$TENANT" "$NAME" "$MAIL")"
printf '%s\n' "$OUT" | grep -v "carries tenant_id" || true
awk -F '\t' -v mail="$MAIL" -v org="$ORG" '$1 == mail && $3 == org { found = 1 } END { exit !found }' "$SECRETS/users.tsv" || die "user $MAIL exists in ZITADEL but has no password for the organisation '$NAME' in .stack/secrets/users.tsv; ./up.sh reset starts again"
echo "next: invite $MAIL in the application (Users page) and give them a role; ./password.sh $MAIL puts the password on the clipboard" >&2
