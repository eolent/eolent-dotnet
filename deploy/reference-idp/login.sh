#!/usr/bin/env bash
# A token of the reference identity provider for tests and manual calls. LOCAL USE ONLY.
#   ./login.sh <login name>             sign in as a user of .stack/secrets/users.tsv (authorization code with PKCE, without a browser) and print the ACCESS token
#   ./login.sh <login name> --claims    print the decoded claims of the access token, the id token and the userinfo response as JSON
#   ./login.sh <login name> --refresh-token   print the REFRESH token (asks for the scope offline_access)
#   ./login.sh --service <slug>         the access token of an organisation's machine user (client credentials), for example: ./login.sh --service acme
# shellcheck source=lib.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
refuse_unless_local
command -v jq >/dev/null || die "jq is required"
[ -f "$SECRETS/project-id" ] || die "run ./bootstrap.sh first"
BASE="$(base_url)"; PROJECT_ID="$(cat "$SECRETS/project-id")"; CLIENT_ID="$(cat "$SECRETS/client-id")"; REDIRECT="$(cat "$SECRETS/redirect-uri")"
SCOPE="openid profile email urn:zitadel:iam:org:project:id:$PROJECT_ID:aud urn:zitadel:iam:user:resourceowner"
[ "${2:-}" != "--refresh-token" ] || SCOPE="$SCOPE offline_access"
urlencode() { jq -rn --arg v "$1" '$v|@uri'; }
decode_jwt() { cut -d. -f2 <<<"$1" | tr '_-' '/+' | awk '{ while (length($0) % 4) $0 = $0 "="; print }' | base64 -d | jq -c .; }

if [ "${1:-}" = "--service" ]; then
  # shellcheck disable=SC1090
  source "$SECRETS/service-${2:?usage: login.sh --service <slug>}.env"
  curl -fsS -X POST "$BASE/oauth/v2/token" -u "$CLIENT_ID:$CLIENT_SECRET" -d grant_type=client_credentials --data-urlencode "scope=$SCOPE" | jq -r .access_token
  exit 0
fi

LOGIN="${1:?usage: login.sh <login name> [--claims]}"
[ "$(awk -F'\t' -v u="$LOGIN" '$1==u' "$SECRETS/users.tsv" | wc -l | tr -d ' ')" -le 1 ] || die "$LOGIN is in .stack/secrets/users.tsv more than once (in different organisations); add-user.sh keeps a login in one organisation, so remove the extra row (column 3 is the organisation)"
PASSWORD="$(awk -F'\t' -v u="$LOGIN" '$1==u{print $2}' "$SECRETS/users.tsv")"
[ -n "$PASSWORD" ] || die "no password for $LOGIN in .stack/secrets/users.tsv"
LOGIN_PAT="$(cat "$SECRETS/login-client.pat")"
VERIFIER="$(openssl rand -base64 48 | tr -d '=+/\n' | cut -c1-64)"
CHALLENGE="$(printf '%s' "$VERIFIER" | openssl dgst -sha256 -binary | openssl base64 -A | tr '+/' '-_' | tr -d '=')"

# 1. start the authorization request; ZITADEL redirects to its login UI with the request id
LOCATION="$(curl -sS -o /dev/null -D - -G "$BASE/oauth/v2/authorize" \
  --data-urlencode "client_id=$CLIENT_ID" --data-urlencode "redirect_uri=$REDIRECT" -d response_type=code \
  --data-urlencode "scope=$SCOPE" --data-urlencode "code_challenge=$CHALLENGE" -d code_challenge_method=S256 -d state=s \
  | awk 'tolower($1)=="location:"{print $2}' | tr -d '\r')"
AUTH_REQUEST="${LOCATION##*authRequest=}"
[ -n "$AUTH_REQUEST" ] && [ "$AUTH_REQUEST" != "$LOCATION" ] || die "ZITADEL did not start an authorization request (location: '$LOCATION')"

# 2. a session for the user (user name and password), then finalise the request with the login client's token (the bootstrap token is refused there)
SESSION="$(api "$LOGIN_PAT" POST /v2/sessions "{\"checks\":{\"user\":{\"loginName\":\"$LOGIN\"},\"password\":{\"password\":\"$PASSWORD\"}}}")"
FINAL="$(api "$LOGIN_PAT" POST "/v2/oidc/auth_requests/$AUTH_REQUEST" "{\"session\":{\"sessionId\":\"$(jq -r .sessionId <<<"$SESSION")\",\"sessionToken\":\"$(jq -r .sessionToken <<<"$SESSION")\"}}")"
CODE="$(jq -r .callbackUrl <<<"$FINAL" | sed 's/.*[?&]code=\([^&]*\).*/\1/')"

# 3. the token request
TOKENS="$(curl -fsS -X POST "$BASE/oauth/v2/token" -d grant_type=authorization_code --data-urlencode "code=$CODE" --data-urlencode "redirect_uri=$REDIRECT" \
  --data-urlencode "client_id=$CLIENT_ID" --data-urlencode "code_verifier=$VERIFIER")"
ACCESS="$(jq -r .access_token <<<"$TOKENS")"
if [ "${2:-}" = "--refresh-token" ]; then
  jq -er .refresh_token <<<"$TOKENS" || die "no refresh token in the token response (does the application have the refresh token grant? run ./bootstrap.sh)"
elif [ "${2:-}" = "--claims" ]; then
  jq -n --argjson access "$(decode_jwt "$ACCESS")" --argjson id "$(decode_jwt "$(jq -r .id_token <<<"$TOKENS")")" \
    --argjson userinfo "$(curl -fsS -H "Authorization: Bearer $ACCESS" "$BASE/oidc/v1/userinfo")" '{access_token:$access,id_token:$id,userinfo:$userinfo}'
else
  printf '%s\n' "$ACCESS"
fi
