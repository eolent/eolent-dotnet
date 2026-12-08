#!/usr/bin/env bash
# Shared by up.sh, bootstrap.sh, add-tenant.sh, add-user.sh, password.sh and login.sh. LOCAL USE ONLY (see README.md).
# Source it; it sets strict mode, the paths and the helpers below.
set -euo pipefail

IDP_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
STACK="$IDP_DIR/.stack"
SECRETS="$STACK/secrets"
CLAIMS_DIR="$STACK/claims"
CLAIMS_STATE="$STACK/claims-state"
# The compose project of this stack, and so the names of its containers and volumes. Each folder gets its own (eolent-idp-<8 hex of its path>), kept in .stack/project, so that
# `up.sh reset` in one clone never deletes the data of another clone's stack on the same machine. A stack made before the file existed keeps the old shared name eolent-idp.
if [ -f "$STACK/project" ]; then
  PROJECT="$(tr -d '[:space:]' < "$STACK/project")"
  [ -n "$PROJECT" ] || { echo "error: $STACK/project is empty: write the compose project of this stack into it (docker ps -a shows it, eolent-idp or eolent-idp-<8 hex>)" >&2; exit 1; }
elif [ -f "$STACK/.env" ]; then
  PROJECT=eolent-idp
else
  PROJECT="eolent-idp-$(printf '%s' "$IDP_DIR" | openssl dgst -sha256 -r | cut -c1-8)"
fi

die() { echo "error: $*" >&2; exit 1; }

# A .stack copied from another folder carries that folder's project name, so up and reset would act on the other folder's containers and volumes: refuse.
refuse_copied_stack() {
  local owner
  owner="$(docker ps -a --filter "label=com.docker.compose.project=$PROJECT" --format '{{.Label "com.docker.compose.project.working_dir"}}' | sort -u | grep -vxF "$STACK" | head -n 1 || true)"
  [ -z "$owner" ] || die "the compose project $PROJECT of $STACK is the one of the stack $owner: this .stack was copied or moved from there. Moved: remove the old containers with docker compose -p $PROJECT down (it keeps the volumes) and run ./up.sh again. Copied: delete this folder's .stack by hand (not with ./up.sh reset, which would delete that stack's data) and run ./up.sh again."
}

# The setup is for a developer's machine. It refuses to run for a production environment or for any ZITADEL domain but localhost.
refuse_unless_local() {
  [ "${ASPNETCORE_ENVIRONMENT:-}" != "Production" ] || die "ASPNETCORE_ENVIRONMENT is Production: the reference identity provider is for local use only."
  [ "${DOTNET_ENVIRONMENT:-}" != "Production" ] || die "DOTNET_ENVIRONMENT is Production: the reference identity provider is for local use only."
  if [ -f "$STACK/.env" ]; then
    local domain
    domain="$(env_value ZITADEL_DOMAIN)"
    [ "$domain" = "localhost" ] || die "ZITADEL_DOMAIN is '$domain': the reference identity provider is for localhost only."
  fi
}

# env_value KEY: the value of KEY in .stack/.env
env_value() { sed -n "s/^$1=//p" "$STACK/.env" | head -n 1; }

# set_env KEY VALUE: set or add a line of .stack/.env (a temporary file keeps this portable between macOS and Linux)
set_env() {
  local key="$1" value="$2" tmp="$STACK/.env.tmp"
  if grep -q "^$key=" "$STACK/.env"; then
    awk -v k="$key" -v v="$value" 'BEGIN{FS=OFS="="} $1==k{print k "=" v; next} {print}' "$STACK/.env" > "$tmp"
  else
    cat "$STACK/.env" > "$tmp"; echo "$key=$value" >> "$tmp"
  fi
  mv "$tmp" "$STACK/.env"
}

sha256_check() { if command -v sha256sum >/dev/null 2>&1; then sha256sum -c "$@"; else shasum -a 256 -c "$@"; fi; }

random_hex() { openssl rand -hex "$1"; }

# The subnet of the compose network (fixed, so the deny list of ZITADEL's outbound HTTP client can open exactly this subnet and nothing else) and the ranges around it.
IDP_SUBNET="172.30.250.0/24"
# The default deny list of ZITADEL v4.20.6 (cmd/defaults.yaml, HTTPClient.DenyList) with 172.16.0.0/12 split so that IDP_SUBNET is the one range left open.
IDP_DENYLIST="localhost,0.0.0.0/8,10.0.0.0/8,100.64.0.0/10,127.0.0.0/8,169.254.0.0/16,172.16.0.0/13,172.24.0.0/14,172.28.0.0/15,172.31.0.0/16,172.30.0.0/17,172.30.128.0/18,172.30.192.0/19,172.30.224.0/20,172.30.240.0/21,172.30.252.0/22,172.30.248.0/23,172.30.251.0/24,192.168.0.0/16,198.18.0.0/15,::/128,::1/128,fc00::/7,fe80::/10"
# The wide list the spike used (everything of the default open except the cloud-metadata range). Used ONLY when EOLENT_IDP_WIDE_DENYLIST=yes is set by the developer.
IDP_WIDE_DENYLIST="169.254.0.0/16"

# The wide list is in effect when up.sh was started with EOLENT_IDP_WIDE_DENYLIST=yes (it leaves a marker so later scripts compose the same stack)
[ ! -e "$STACK/wide-denylist" ] || EOLENT_IDP_DENYLIST_EFFECTIVE="$IDP_WIDE_DENYLIST"

# dc ARGS: docker compose for this stack (ZITADEL's own compose file, the Eolent override, the claims profile)
dc() {
  EOLENT_REPO_ROOT="$(cd "$IDP_DIR/../.." && pwd)" \
  EOLENT_STACK_DIR="$STACK" \
  EOLENT_IDP_SUBNET="$IDP_SUBNET" \
  EOLENT_IDP_DENYLIST="${EOLENT_IDP_DENYLIST_EFFECTIVE:-$IDP_DENYLIST}" \
  EOLENT_IDP_HOST_PASSWORD="$(cat "$SECRETS/host-operator.password" 2>/dev/null || echo unset)" \
  docker compose -p "$PROJECT" --project-directory "$STACK" --env-file "$STACK/.env" \
    -f "$STACK/docker-compose.yml" -f "$IDP_DIR/compose.override.yml" --profile claims "$@"
}

# The base URL of ZITADEL for the host (same as the issuer)
base_url() { echo "http://$(env_value ZITADEL_DOMAIN):$(env_value ZITADEL_EXTERNALPORT)"; }

# read_volume_file FILE: a file of the bootstrap volume (ZITADEL's image has no shell, so a throwaway container reads it)
read_volume_file() {
  docker run --rm -v "${PROJECT}_zitadel-bootstrap:/b:ro" "$(env_value POSTGRES_IMAGE)" cat "/b/$1"
}

# api TOKEN METHOD PATH [JSON] [ORG_ID]: a call to ZITADEL with a bearer token; prints the body, fails (and prints it to stderr) on an HTTP error
api() {
  local token="$1" method="$2" path="$3" body="${4:-}" org="${5:-}"
  local args=(-sS -X "$method" -H "Authorization: Bearer $token" -H "Content-Type: application/json" -w '\n%{http_code}')
  [ -z "$org" ] || args+=(-H "x-zitadel-orgid: $org")
  [ -z "$body" ] || args+=(-d "$body")
  local out code
  out="$(curl "${args[@]}" "$(base_url)$path")" || die "cannot reach ZITADEL at $(base_url) (is it up? run up.sh)"
  code="${out##*$'\n'}"; out="${out%$'\n'*}"
  if [ "$code" -ge 400 ]; then echo "$method $path -> $code: $out" >&2; return 1; fi
  printf '%s' "$out"
}

# --- ZITADEL objects (idempotent helpers) -------------------------------------------------------------------------------------------------------------------------------------------------

b64() { printf '%s' "$1" | base64 | tr -d '\n'; }

new_uuid() { if command -v uuidgen >/dev/null 2>&1; then uuidgen | tr 'A-Z' 'a-z'; else cat /proc/sys/kernel/random/uuid; fi; }

is_uuid() { [[ "$1" =~ ^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$ ]]; }

# A password that meets ZITADEL's default complexity (upper, lower, digit, symbol)
new_password() { echo "Aa1!$(random_hex 12)"; }

# admin_token: the PAT of the bootstrap machine user (kept in ZITADEL's volume, never copied into the repository)
admin_token() { read_volume_file admin.pat | tr -d '[:space:]'; }

# find_org TOKEN NAME: the id of the organisation with this name, or nothing
find_org() {
  api "$1" POST /admin/v1/orgs/_search "{\"queries\":[{\"nameQuery\":{\"name\":\"$2\",\"method\":\"TEXT_QUERY_METHOD_EQUALS\"}}]}" | jq -r '.result[0].id // empty'
}

# org_metadata TOKEN ORG_ID: the organisation's metadata as ZITADEL answers it; fails when the call fails
org_metadata() { api "$1" POST "/v2/organizations/$2/metadata/search" '{}'; }

# tenant_of_metadata: the tenant_id (decoded) in the metadata read from stdin, or nothing
tenant_of_metadata() { jq -r '.metadata[]? | select(.key=="tenant_id") | .value' | head -n 1 | tr '_-' '/+' | base64 -d 2>/dev/null || true; }

# org_tenant TOKEN ORG_ID: the tenant_id metadata of the organisation (decoded), or nothing (also when the call fails)
org_tenant() { org_metadata "$1" "$2" | tenant_of_metadata || true; }

# find_user TOKEN ORG_ID USERNAME: the id of the user in the organisation, or nothing
find_user() {
  api "$1" POST /management/v1/users/_search "{\"queries\":[{\"userNameQuery\":{\"userName\":\"$3\",\"method\":\"TEXT_QUERY_METHOD_EQUALS\"}}]}" "$2" | jq -r '.result[0].id // empty'
}

# write_secret FILE VALUE: a file only the developer can read. An empty or null value is refused: it usually means a command substitution failed, and an empty file would look like a finished step later.
write_secret() {
  [ -n "$2" ] && [ "$2" != "null" ] || die "refusing to write an empty secret to $1 (the call that should have produced it failed)"
  ( umask 077; printf '%s\n' "$2" > "$1" )
}
