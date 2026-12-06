#!/usr/bin/env bash
# Creates a verified human user in the host organisation of the reference identity provider (the organisation of the host operator, which carries no tenant_id), so a host can have a second host
# operator: for example one without the tenant-switching permission, which the conformance suite's `host` principal needs. LOCAL USE ONLY.
#   ./add-host-user.sh <e-mail>       prints the user's id: the subject of its tokens, which the host registers as a host operator (POST /api/v1/host/operators)
# The password is generated and written to .stack/secrets/users.tsv, so ./login.sh can sign in as the user. Safe to run again: a user that exists is not changed, and its id is printed.
# shellcheck source=lib.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"

[ "$#" -eq 1 ] || die "usage: add-host-user.sh <e-mail>"
MAIL="$1"
[[ "$MAIL" =~ ^[A-Za-z0-9._+-]+@[A-Za-z0-9.-]+$ ]] || die "not an e-mail address: $MAIL"

refuse_unless_local
[ -f "$SECRETS/project-id" ] || die "run ./bootstrap.sh first"
ADMIN="$(admin_token)"
ORG="$(find_org "$ADMIN" eolent-host)"
[ -n "$ORG" ] || die "cannot find the host organisation (eolent-host); run ./bootstrap.sh first"

touch "$SECRETS/users.tsv"; chmod 600 "$SECRETS/users.tsv"
ID="$(find_user "$ADMIN" "$ORG" "$MAIL")"
if [ -z "$ID" ]; then
  PASSWORD="$(new_password)"
  ID="$(api "$ADMIN" POST /v2/users/human "{\"organization\":{\"orgId\":\"$ORG\"},\"username\":\"$MAIL\",\"profile\":{\"givenName\":\"${MAIL%%@*}\",\"familyName\":\"Host\"},\"email\":{\"email\":\"$MAIL\",\"isVerified\":true},\"password\":{\"password\":\"$PASSWORD\",\"changeRequired\":false}}" | jq -r .userId)"
  [ -n "$ID" ] && [ "$ID" != "null" ] || die "could not create the user $MAIL"
  printf '%s\t%s\t%s\t%s\n' "$MAIL" "$PASSWORD" "$ORG" "" >> "$SECRETS/users.tsv"
  echo "created host user $MAIL (password in .stack/secrets/users.tsv)" >&2
fi
awk -F '\t' -v mail="$MAIL" '$1 == mail { found = 1 } END { exit !found }' "$SECRETS/users.tsv" || die "user $MAIL exists in ZITADEL but has no password in .stack/secrets/users.tsv; ./up.sh reset starts again"
echo "$ID"
