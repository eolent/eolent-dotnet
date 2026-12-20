#!/usr/bin/env bash
# Creates what the reference identity provider needs, through ZITADEL's API. Idempotent: run it again after ./up.sh. LOCAL USE ONLY.
#   - the project `eolent` and its web application `eolent-web` (authorization code with PKCE, no secret, JWT access tokens)
#   - the claim target: a read-only service user (instance role IAM_OWNER_VIEWER) for it, the target `eolent-tenant-claim` (restCall, signed) and its executions on the functions
#     `preaccesstoken` and `preuserinfo`; then the claim target container is built and started
#   - the first organisation (tenant `Acme`, UUID in .stack/secrets/first-tenant-id) through ./add-tenant.sh
#   - a check that a token of its administrator carries iss, aud, sub, tenant_id, email and email_verified
# Settings (environment): EOLENT_IDP_REDIRECT_URIS (comma separated; default the dev servers of a generated web application), EOLENT_FIRST_TENANT_ID (default: generated once).
# shellcheck source=lib.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
refuse_unless_local
command -v jq >/dev/null || die "jq is required"
[ -f "$STACK/.env" ] || die "run ./up.sh first"
mkdir -p "$SECRETS" "$CLAIMS_DIR" "$CLAIMS_STATE"
ADMIN="$(admin_token)"
[ -n "$ADMIN" ] || die "the bootstrap token of ZITADEL is not there yet (is ./up.sh finished?)"
REDIRECTS="${EOLENT_IDP_REDIRECT_URIS:-http://localhost:3000/callback,http://localhost:5173/callback}"

# --- project and application ------------------------------------------------------------------------------------------------------------------------------------------------------------
PROJECT_ID="$(api "$ADMIN" POST /management/v1/projects/_search '{"queries":[{"nameQuery":{"name":"eolent","method":"TEXT_QUERY_METHOD_EQUALS"}}]}' | jq -r '.result[0].id // empty')"
if [ -z "$PROJECT_ID" ]; then
  PROJECT_ID="$(api "$ADMIN" POST /management/v1/projects '{"name":"eolent","projectRoleAssertion":false,"projectRoleCheck":false,"hasProjectCheck":false}' | jq -r .id)"
  echo "created project eolent ($PROJECT_ID)"
fi
write_secret "$SECRETS/project-id" "$PROJECT_ID"

CLIENT_ID="$(api "$ADMIN" POST "/management/v1/projects/$PROJECT_ID/apps/_search" '{"queries":[{"nameQuery":{"name":"eolent-web","method":"TEXT_QUERY_METHOD_EQUALS"}}]}' | jq -r '.result[0].oidcConfig.clientId // empty')"
if [ -z "$CLIENT_ID" ]; then
  URIS="$(printf '%s' "$REDIRECTS" | jq -R 'split(",")')"
  LOGOUT_URIS="$(printf '%s' "$REDIRECTS" | jq -R 'split(",") | map(sub("/callback$"; ""))')"
  CLIENT_ID="$(api "$ADMIN" POST "/management/v1/projects/$PROJECT_ID/apps/oidc" "{\"name\":\"eolent-web\",\"redirectUris\":$URIS,\"postLogoutRedirectUris\":$LOGOUT_URIS,\"responseTypes\":[\"OIDC_RESPONSE_TYPE_CODE\"],\"grantTypes\":[\"OIDC_GRANT_TYPE_AUTHORIZATION_CODE\",\"OIDC_GRANT_TYPE_REFRESH_TOKEN\"],\"appType\":\"OIDC_APP_TYPE_USER_AGENT\",\"authMethodType\":\"OIDC_AUTH_METHOD_TYPE_NONE\",\"accessTokenType\":\"OIDC_TOKEN_TYPE_JWT\",\"devMode\":true,\"idTokenUserinfoAssertion\":true}" | jq -r .clientId)"
  echo "created application eolent-web ($CLIENT_ID)"
fi
write_secret "$SECRETS/client-id" "$CLIENT_ID"
# The web application renews its session with a refresh token (scope offline_access) and returns to its own address after a sign-out (the post-logout redirect URI is the origin of each redirect URI): an application made before that was added gets both now
# (the rest of its configuration is sent back unchanged).
# (ZITADEL's search reads a projection that lags behind a write: an application that was created a moment ago is found after a few tries.)
APP=null
for _ in $(seq 1 30); do
  APP="$(api "$ADMIN" POST "/management/v1/projects/$PROJECT_ID/apps/_search" '{"queries":[{"nameQuery":{"name":"eolent-web","method":"TEXT_QUERY_METHOD_EQUALS"}}]}' | jq -c '.result[0] // null')"
  [ "$APP" != null ] && break
  sleep 1
done
[ "$APP" != null ] || die "the application eolent-web was created but ZITADEL does not list it after 30 seconds"
WANT_LOGOUT="$(jq -c '.oidcConfig.redirectUris | map(sub("/callback$"; ""))' <<<"$APP")"
if ! jq -e --argjson want "$WANT_LOGOUT" '(.oidcConfig.grantTypes | index("OIDC_GRANT_TYPE_REFRESH_TOKEN")) != null and ($want - .oidcConfig.postLogoutRedirectUris | length) == 0' <<<"$APP" >/dev/null; then
  api "$ADMIN" PUT "/management/v1/projects/$PROJECT_ID/apps/$(jq -r .id <<<"$APP")/oidc_config" "$(jq -c --argjson want "$WANT_LOGOUT" '.oidcConfig | {redirectUris, responseTypes, grantTypes: ((.grantTypes + ["OIDC_GRANT_TYPE_REFRESH_TOKEN"]) | unique), appType, authMethodType, postLogoutRedirectUris: ((.postLogoutRedirectUris + $want) | unique), devMode, accessTokenType, accessTokenRoleAssertion, idTokenRoleAssertion, idTokenUserinfoAssertion, clockSkew, additionalOrigins}' <<<"$APP")" >/dev/null
  echo "gave the application eolent-web the refresh token grant and the post-logout redirect URIs"
fi
# Lifetimes of the tokens, finite and short for a browser: an access token of one hour, a refresh token that is dropped after a week without use and after thirty days in any case. (Instance settings of ZITADEL: they apply to every application of this local instance.)
# (ZITADEL answers 400 "No changes" when the values are the ones it has already: that is the idempotent case.)
if ! LIFETIMES_ERROR="$(api "$ADMIN" PUT /admin/v1/settings/oidc '{"accessTokenLifetime":"3600s","idTokenLifetime":"3600s","refreshTokenIdleExpiration":"604800s","refreshTokenExpiration":"2592000s"}' 2>&1 >/dev/null)"; then
  grep -q "No changes" <<<"$LIFETIMES_ERROR" || die "could not set the token lifetimes: $LIFETIMES_ERROR"
fi
# The login test helper authorises with the first redirect URI
write_secret "$SECRETS/redirect-uri" "${REDIRECTS%%,*}"
write_secret "$SECRETS/login-client.pat" "$(read_volume_file login-client.pat | tr -d '[:space:]')"

# --- the claim target ------------------------------------------------------------------------------------------------------------------------------------------------------------------------
# A service user that may only READ: the instance role IAM_OWNER_VIEWER reads organisation metadata and cannot write it (checked with ZITADEL v4.20.6: writes of metadata, settings and members and the
# creation of targets and organisations answer 403). Its token is reachable from the compose network, so it must not be able to change a tenant binding.
CLAIM_USER="$(find_user "$ADMIN" "" eolent-claims)"
if [ -z "$CLAIM_USER" ]; then
  CLAIM_USER="$(api "$ADMIN" POST /management/v1/users/machine '{"userName":"eolent-claims","name":"Eolent claim target (read only)","accessTokenType":"ACCESS_TOKEN_TYPE_BEARER"}' | jq -r .userId)"
  echo "created service user eolent-claims ($CLAIM_USER)"
fi
if [ "$(api "$ADMIN" POST /admin/v1/members/_search '{}' | jq -r --arg u "$CLAIM_USER" '[.result[] | select(.userId==$u)] | length')" = "0" ]; then
  api "$ADMIN" POST /admin/v1/members "{\"userId\":\"$CLAIM_USER\",\"roles\":[\"IAM_OWNER_VIEWER\"]}" >/dev/null
  echo "gave eolent-claims the read-only instance role IAM_OWNER_VIEWER"
fi
if [ ! -s "$CLAIMS_DIR/token" ]; then
  write_secret "$CLAIMS_DIR/token" "$(api "$ADMIN" POST "/management/v1/users/$CLAIM_USER/pats" '{"expirationDate":"2099-01-01T00:00:00Z"}' | jq -r .token)"
fi

# The target is started BEFORE ZITADEL is told its address: ZITADEL checks the address when the target is created (the name must resolve to an address its deny list allows). Until the signing key
# and the token exist, the target answers 503.
echo "building and starting the claim target"
pull_dockerfile_images "$IDP_DIR/claims/Dockerfile"
dc up -d --build claims
for _ in $(seq 1 60); do
  [ "$(dc ps --status running --services 2>/dev/null | grep -c '^claims$')" = "1" ] && break
  sleep 1
done

TARGET_ID="$(api "$ADMIN" POST /v2/actions/targets/search '{"filters":[{"targetNameFilter":{"targetName":"eolent-tenant-claim","method":"TEXT_FILTER_METHOD_EQUALS"}}]}' | jq -r '.targets[0].id // empty')"
if [ -n "$TARGET_ID" ] && [ ! -s "$CLAIMS_DIR/signing-key" ]; then
  # The signing key is shown once, when the target is created: without the file the target is recreated.
  api "$ADMIN" DELETE "/v2/actions/targets/$TARGET_ID" >/dev/null
  TARGET_ID=""
fi
if [ -z "$TARGET_ID" ]; then
  if ! CREATED="$(api "$ADMIN" POST /v2/actions/targets '{"name":"eolent-tenant-claim","endpoint":"http://claims:9999/","timeout":"5s","restCall":{"interruptOnError":true}}' 2>"$STACK/target.err")"; then
    cat "$STACK/target.err" >&2
    if grep -q "DeniedURL" "$STACK/target.err"; then
      die "ZITADEL refused the claim target's address (its HTTP client deny list). The reference setup opens exactly the compose subnet $IDP_SUBNET and nothing else; this ZITADEL did not accept that list. Do NOT widen it silently: see README.md (\"What it loosens\") and, to accept the wide list on purpose, set EOLENT_IDP_WIDE_DENYLIST=yes before ./up.sh."
    fi
    die "could not create the claim target"
  fi
  TARGET_ID="$(jq -r .id <<<"$CREATED")"
  write_secret "$CLAIMS_DIR/signing-key" "$(jq -r .signingKey <<<"$CREATED")"
  echo "created target eolent-tenant-claim ($TARGET_ID)"
fi
for FN in preaccesstoken preuserinfo; do
  api "$ADMIN" PUT /v2/actions/executions "{\"condition\":{\"function\":{\"name\":\"$FN\"}},\"targets\":[\"$TARGET_ID\"]}" >/dev/null
done

# The host operator (the human user of the first organisation) is listed with the other users so ./login.sh can sign in as it
HOST_LOGIN="zitadel-admin@eolent-host.localhost"
touch "$SECRETS/users.tsv"; chmod 600 "$SECRETS/users.tsv"
grep -q "^$HOST_LOGIN	" "$SECRETS/users.tsv" || printf '%s\t%s\t%s\t%s\n' "$HOST_LOGIN" "$(cat "$SECRETS/host-operator.password")" "$(find_org "$ADMIN" eolent-host)" "" >> "$SECRETS/users.tsv"

# --- the first organisation -------------------------------------------------------------------------------------------------------------------------------------------------------------
[ -s "$SECRETS/first-tenant-id" ] || write_secret "$SECRETS/first-tenant-id" "${EOLENT_FIRST_TENANT_ID:-$(new_uuid)}"
"$IDP_DIR/add-tenant.sh" "$(cat "$SECRETS/first-tenant-id")" Acme admin@acme.test user@acme.test

echo "checking a token of admin@acme.test"
"$IDP_DIR/check.sh"
cat <<DONE

The reference identity provider is ready.
  issuer     $(base_url)
  audience   $PROJECT_ID   (the project id; clients ask for it with the scope urn:zitadel:iam:org:project:id:$PROJECT_ID:aud)
  client id  $CLIENT_ID   (redirect URIs: $REDIRECTS)
  tenant     Acme = $(cat "$SECRETS/first-tenant-id")
  users      .stack/secrets/users.tsv   (login name, password, organisation, tenant); the host operator is zitadel-admin@eolent-host.localhost
  a token    ./login.sh admin@acme.test
  sign in    open the web project (http://localhost:5173), not this provider's own pages; ./password.sh admin@acme.test puts the password on the clipboard
  a person   ./add-user.sh new.person@acme.test, then invite the same e-mail in the application
DONE
