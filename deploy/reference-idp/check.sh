#!/usr/bin/env bash
# Asserts what the Eolent kernel and identity module rely on in a token of the reference identity provider. LOCAL USE ONLY.
#   ./check.sh          a token of admin@acme.test carries iss, aud, sub, tenant_id (the Acme tenant), email and email_verified, in the access token, the id token (tenant_id) and the userinfo response; the web application has the refresh token grant, the token lifetimes are finite, a refresh token is rotated and used once
#   ./check.sh --full   also: a second tenant gets its own tenant_id; an organisation WITHOUT tenant metadata and one that REPEATS Acme's tenant get no tenant_id (and otherwise a normal token); a call to the
#                       claim target without a signature is refused (401)
# shellcheck source=lib.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
refuse_unless_local
FAILED=0
ok() { echo "ok    $*"; }
bad() { echo "FAIL  $*" >&2; FAILED=1; }
expect() { # expect DESCRIPTION JQ-FILTER JSON
  if jq -e "$2" <<<"$3" >/dev/null; then ok "$1"; else bad "$1  (filter: $2)"; fi
}

BASE="$(base_url)"; PROJECT_ID="$(cat "$SECRETS/project-id")"; ACME="$(cat "$SECRETS/first-tenant-id")"

CLAIMS="$("$IDP_DIR/login.sh" admin@acme.test --claims)"
A="$(jq -c .access_token <<<"$CLAIMS")"
expect "access token iss is the issuer"              ".iss == \"$BASE\"" "$A"
expect "access token aud holds the project id"       ".aud | index(\"$PROJECT_ID\") != null" "$A"
expect "access token has sub"                        '.sub | type == "string" and length > 0' "$A"
expect "access token tenant_id is the Acme tenant"   ".tenant_id == \"$ACME\"" "$A"
expect "access token has the e-mail"                 '.email == "admin@acme.test"' "$A"
expect "access token has email_verified true"        '.email_verified == true' "$A"
expect "id token tenant_id is the Acme tenant"       ".id_token.tenant_id == \"$ACME\"" "$CLAIMS"
expect "userinfo tenant_id is the Acme tenant"       ".userinfo.tenant_id == \"$ACME\"" "$CLAIMS"

# the session of a web application renews with a refresh token (docs/plans/ui-gaps.md in eolent-react, GL2a): the application has the grant, the lifetimes are finite, a refresh token is rotated at every use and an old one is refused
ADMIN_FOR_SESSION="$(admin_token)"
APP="$(api "$ADMIN_FOR_SESSION" POST "/management/v1/projects/$PROJECT_ID/apps/_search" '{"queries":[{"nameQuery":{"name":"eolent-web","method":"TEXT_QUERY_METHOD_EQUALS"}}]}' | jq -c '.result[0]')"
expect "the web application has the refresh token grant" '.oidcConfig.grantTypes | index("OIDC_GRANT_TYPE_REFRESH_TOKEN") != null' "$APP"
OIDC_SETTINGS="$(api "$ADMIN_FOR_SESSION" GET /admin/v1/settings/oidc | jq -c .settings)"
expect "the post-logout redirect URIs include the origin of each redirect URI" '(.oidcConfig.redirectUris | map(sub("/callback$"; ""))) - .oidcConfig.postLogoutRedirectUris | length == 0' "$APP"
expect "the lifetimes of the tokens are finite (access, refresh idle, refresh absolute)" '(.accessTokenLifetime | rtrimstr("s") | tonumber) > 0 and (.refreshTokenIdleExpiration | rtrimstr("s") | tonumber) > 0 and (.refreshTokenExpiration | rtrimstr("s") | tonumber) > 0 and (.accessTokenLifetime | rtrimstr("s") | tonumber) <= 3600' "$OIDC_SETTINGS"
CLIENT_ID="$(cat "$SECRETS/client-id")"
refresh() { curl -sS -X POST "$BASE/oauth/v2/token" -d grant_type=refresh_token --data-urlencode "refresh_token=$1" --data-urlencode "client_id=$CLIENT_ID"; }
FIRST_REFRESH="$("$IDP_DIR/login.sh" admin@acme.test --refresh-token)"
RENEWED="$(refresh "$FIRST_REFRESH")"
expect "a refresh token renews the access token and issues a different refresh token" ".access_token != null and .refresh_token != null and .refresh_token != \"$FIRST_REFRESH\"" "$RENEWED"
expect "a refresh token that was used once is refused" '.error == "invalid_request"' "$(refresh "$FIRST_REFRESH")"

if [ "${1:-}" = "--full" ]; then
  ADMIN="$(admin_token)"

  # the host operator belongs to no tenant: a normal token with a verified e-mail and no tenant_id
  H="$("$IDP_DIR/login.sh" zitadel-admin@eolent-host.localhost --claims | jq -c .access_token)"
  expect "host operator: a normal token (sub, aud, verified e-mail)" ".sub != null and (.aud | index(\"$PROJECT_ID\") != null) and .email_verified == true" "$H"
  expect "host operator: no tenant_id" 'has("tenant_id") | not' "$H"

  # a second tenant gets its own tenant id
  [ -s "$SECRETS/second-tenant-id" ] || write_secret "$SECRETS/second-tenant-id" "$(new_uuid)"
  BETA="$(cat "$SECRETS/second-tenant-id")"
  "$IDP_DIR/add-tenant.sh" "$BETA" Beta admin@beta.test >/dev/null
  B="$("$IDP_DIR/login.sh" admin@beta.test --claims | jq -c .access_token)"
  expect "Beta's token carries Beta's tenant" ".tenant_id == \"$BETA\"" "$B"
  expect "Beta's tenant is not Acme's"        ".tenant_id != \"$ACME\"" "$B"

  # organisations the claim target must NOT give a tenant: no metadata, and metadata that repeats Acme's tenant
  check_org() { # check_org NAME USER METADATA_TENANT_OR_EMPTY DESCRIPTION
    local org user_id password
    org="$(find_org "$ADMIN" "$1")"
    [ -n "$org" ] || org="$(api "$ADMIN" POST /management/v1/orgs "{\"name\":\"$1\"}" | jq -r .id)"
    [ -z "$3" ] || api "$ADMIN" POST "/v2/organizations/$org/metadata" "{\"metadata\":[{\"key\":\"tenant_id\",\"value\":\"$(b64 "$3")\"}]}" >/dev/null
    if [ -z "$(find_user "$ADMIN" "$org" "$2")" ]; then
      password="$(new_password)"
      api "$ADMIN" POST /v2/users/human "{\"organization\":{\"orgId\":\"$org\"},\"username\":\"$2\",\"profile\":{\"givenName\":\"check\",\"familyName\":\"$1\"},\"email\":{\"email\":\"$2\",\"isVerified\":true},\"password\":{\"password\":\"$password\",\"changeRequired\":false}}" >/dev/null
      printf '%s\t%s\t%s\t%s\n' "$2" "$password" "$org" "" >> "$SECRETS/users.tsv"
    fi
    local claims
    claims="$("$IDP_DIR/login.sh" "$2" --claims | jq -c .access_token)"
    expect "$4: a normal token (sub, aud)" ".sub != null and (.aud | index(\"$PROJECT_ID\") != null)" "$claims"
    expect "$4: no tenant_id" 'has("tenant_id") | not' "$claims"
  }
  check_org eolent-check-nometa nometa@check.test "" "organisation without metadata"
  check_org eolent-check-clash clash@check.test "$ACME" "organisation repeating Acme's tenant"

  # the deny list of ZITADEL's HTTP client still refuses private addresses outside the compose subnet (nothing is created: ZITADEL rejects the targets)
  if [ -e "$STACK/wide-denylist" ]; then
    echo "skip  the deny list probes: this stack was started with EOLENT_IDP_WIDE_DENYLIST=yes (ZITADEL may call every private range but 169.254.0.0/16)"
  else
  # The addresses just below and just above this stack's subnet stand for "inside the old 172.16.0.0/12 range but not the compose subnet". A neighbour outside 172.16.0.0/12 (a subnet at the edge
  # of the range) is a public address that ZITADEL rightly accepts, so it is not probed.
  SUBNET_BASE="$(ip_to_int "${IDP_SUBNET%/*}")"; SUBNET_SIZE=$(( 1 << (32 - ${IDP_SUBNET#*/}) ))
  PROBES=(10.0.0.1 192.168.1.1 127.0.0.1)
  for N in $(( SUBNET_BASE - 1 )) $(( SUBNET_BASE + SUBNET_SIZE )); do
    [ $(( N >> 20 )) -ne $(( $(ip_to_int 172.16.0.0) >> 20 )) ] || PROBES+=("$(int_to_ip "$N")")
  done
  for ADDRESS in "${PROBES[@]}"; do
    if REFUSED="$(api "$ADMIN" POST /v2/actions/targets "{\"name\":\"eolent-check-denied\",\"endpoint\":\"http://$ADDRESS:9999/\",\"timeout\":\"5s\",\"restCall\":{\"interruptOnError\":true}}" 2>&1)"; then
      bad "ZITADEL accepted an action target at $ADDRESS: its deny list is wider than the compose subnet"
      api "$ADMIN" DELETE "/v2/actions/targets/$(jq -r .id <<<"$REFUSED")" >/dev/null || true
    elif grep -q DeniedURL <<<"$REFUSED"; then ok "ZITADEL refuses an action target at $ADDRESS (deny list)"; else bad "an action target at $ADDRESS failed for another reason: $REFUSED"; fi
  done
  fi

  # the target refuses an unsigned call (from inside the compose network; the target is not published)
  ensure_image "$(env_value POSTGRES_IMAGE)"
  STATUS="$(docker run --rm --network "$NETWORK" "$(env_value POSTGRES_IMAGE)" sh -c "wget -S -q -O /dev/null --post-data='{}' http://claims:9999/ 2>&1 || true")"
  if grep -Eq 'HTTP/[0-9.]+ 401' <<<"$STATUS"; then ok "the claim target refuses an unsigned call (401)"; else bad "the claim target answered an unsigned call with: $STATUS"; fi
fi
exit "$FAILED"
