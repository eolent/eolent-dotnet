#!/usr/bin/env bash
# Starts the reference identity provider (ZITADEL) from ZITADEL's own compose files at the pinned version. LOCAL USE ONLY.
#   ./up.sh          start (first run: fetch and check the files, generate the secrets); then run ./bootstrap.sh
#   ./up.sh down     stop, keep the data
#   ./up.sh reset    stop and DELETE everything: data, generated secrets, claim target state
#   ./up.sh status   show the containers
#   ./up.sh logs     the logs of every container (for a failed run)
# A second stack on the same machine (its own project, network, subnet and port): README.md, "Two stacks".
#   EOLENT_IDP_PROJECT, EOLENT_IDP_NETWORK, EOLENT_IDP_SUBNET, EOLENT_IDP_PORT: set them for the first ./up.sh of a folder; they are kept (lib.sh)
[ "${1:-}" != "reset" ] || IDP_RESETTING=1
# shellcheck source=lib.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"

command -v docker >/dev/null || die "docker is required"
command -v curl >/dev/null || die "curl is required"
command -v openssl >/dev/null || die "openssl is required"

VERSION="$(tr -d '[:space:]' < "$IDP_DIR/ZITADEL_VERSION")"
RAW="https://raw.githubusercontent.com/zitadel/zitadel/$VERSION/deploy/compose"

wide_denylist() {
  rm -f "$STACK/wide-denylist"
  if [ "${EOLENT_IDP_WIDE_DENYLIST:-}" = "yes" ]; then
    export EOLENT_IDP_DENYLIST_EFFECTIVE="$IDP_WIDE_DENYLIST"
    : > "$STACK/wide-denylist"
    echo "WARNING: EOLENT_IDP_WIDE_DENYLIST=yes. ZITADEL's outbound HTTP client may now call EVERY private, loopback and benchmark range (only 169.254.0.0/16 stays denied). Local use only." >&2
  fi
}

case "${1:-up}" in
  up)
    refuse_unless_local
    # Say which other stack is in the way (the same network name, subnet or port) instead of failing in Docker. Stacks with their own network, subnet and port do not meet (README.md, "Two stacks").
    hint="Give this folder's stack its own values (EOLENT_IDP_NETWORK, EOLENT_IDP_SUBNET, EOLENT_IDP_PORT, see README.md, \"Two stacks\"), or stop the other one with ./up.sh down in its folder (its data is kept)."
    # A stack stopped with docker stop (not ./up.sh down) keeps its network.
    net="$(docker network inspect "$NETWORK" --format '{{index .Labels "com.docker.compose.project"}}' 2>/dev/null || true)"
    [ -z "$net" ] || [ "$net" = "$PROJECT" ] || die "the network $NETWORK belongs to another compose project ($net): it is running, or was stopped with docker stop instead of ./up.sh down. $hint"
    for id in $(docker network ls -q); do
      sub="$(docker network inspect "$id" --format '{{.Name}}|{{range .IPAM.Config}}{{.Subnet}} {{end}}' 2>/dev/null || true)"
      [ "${sub%%|*}" = "$NETWORK" ] && continue
      for other_subnet in ${sub#*|}; do
        ! subnets_overlap "$IDP_SUBNET" "$other_subnet" || die "the subnet $IDP_SUBNET overlaps $other_subnet, which the Docker network ${sub%%|*} uses. $hint"
      done
    done
    port="${EOLENT_IDP_PORT:-}"
    if [ -f "$STACK/.env" ]; then
      [ -z "$port" ] || [ "$port" = "$(env_value ZITADEL_EXTERNALPORT)" ] || die "EOLENT_IDP_PORT is $port but the stack of $STACK uses $(env_value ZITADEL_EXTERNALPORT). The port is fixed when the stack is created: run ./up.sh reset first to start again with the new value."
      port="$(env_value PROXY_HTTP_PUBLISHED_PORT)"
    else
      port="${port:-8080}"
      [[ "$port" =~ ^[0-9]+$ ]] && [ "$port" -ge 1024 ] && [ "$port" -le 65535 ] || die "EOLENT_IDP_PORT '$port' is not a port from 1024 to 65535"
    fi
    taken="$(docker ps --filter "publish=$port" --format '{{.Names}}|{{.Label "com.docker.compose.project"}}' | awk -F'|' -v p="$PROJECT" '$2 != p {print $1 " (compose project " $2 ")"; exit}' || true)"
    [ -z "$taken" ] || die "the port $port is already published by the container $taken. $hint"
    refuse_copied_stack
    mkdir -p "$STACK" "$SECRETS" "$CLAIMS_DIR" "$CLAIMS_STATE"
    # Kept only now that nothing refused the values: they are fixed from here on (lib.sh)
    [ -f "$STACK/project" ] || echo "$PROJECT" > "$STACK/project"
    [ -f "$STACK/network" ] || echo "$NETWORK" > "$STACK/network"
    [ -f "$STACK/subnet" ] || echo "$IDP_SUBNET" > "$STACK/subnet"
    # ZITADEL's own files are fetched at the pinned tag and are not part of this repository (AGPL-3.0). A checksum file makes a changed tag fail loudly.
    for f in docker-compose.yml .env.example; do
      # raw.githubusercontent.com answers an error now and then (a 503 on 2026-12-25): try again (only errors that can pass: 408, 429, 5xx, a dropped connection) before the run fails
      [ -f "$STACK/$f" ] || curl -fsSL --retry 5 --retry-delay 10 -o "$STACK/$f" "$RAW/$f" || die "cannot fetch $RAW/$f"
    done
    (cd "$STACK" && sha256_check "$IDP_DIR/ZITADEL_FILES.sha256") >/dev/null || die "the downloaded files do not match ZITADEL_FILES.sha256 (version $VERSION). Do not use them. If you changed ZITADEL_VERSION on purpose, update the checksums after reading the diff."
    if [ ! -f "$STACK/.env" ]; then
      cp "$STACK/.env.example" "$STACK/.env"
      pg="$(random_hex 16)"
      set_env ZITADEL_VERSION "$VERSION"
      set_env ZITADEL_EXTERNALPORT "$port"
      set_env PROXY_HTTP_PUBLISHED_PORT "$port"
      set_env ZITADEL_MASTERKEY "$(random_hex 16)"
      set_env LOGIN_SESSION_COOKIE_SECRET "$(random_hex 24)"
      set_env POSTGRES_ADMIN_PASSWORD "$pg"
      set_env ZITADEL_DATABASE_POSTGRES_DSN "postgresql://postgres:$pg@postgres:5432/zitadel?sslmode=disable"
      echo "generated .stack/.env with new local secrets"
    fi
    refuse_unless_local
    [ -f "$SECRETS/host-operator.password" ] || { umask 077; echo "Aa1!$(random_hex 12)" > "$SECRETS/host-operator.password"; }
    wide_denylist
    # The claim target is not started here: bootstrap.sh writes its key and token first.
    pull_stack_images
    dc up -d --wait zitadel-api zitadel-login proxy postgres
    echo "ZITADEL $VERSION is up at $(base_url). Next: ./bootstrap.sh"
    ;;
  down)
    [ -f "$STACK/.env" ] || { echo "nothing to stop"; exit 0; }
    dc down
    ;;
  reset)
    refuse_copied_stack
    if [ -f "$STACK/.env" ]; then dc down -v --remove-orphans || true; fi
    # Only this stack's own image tag. The shared tag :local of earlier versions goes only when no container of any stack is left that uses it.
    docker image rm "eolent-reference-idp-claims:$PROJECT" >/dev/null 2>&1 || true
    [ -n "$(docker ps -a -q --filter ancestor=eolent-reference-idp-claims:local 2>/dev/null)" ] || docker image rm eolent-reference-idp-claims:local >/dev/null 2>&1 || true
    rm -rf "$STACK"
    echo "reset: the stack (compose project $PROJECT), its data and its generated secrets are gone"
    ;;
  status)
    [ -f "$STACK/.env" ] || die "not started (run ./up.sh)"
    dc ps
    ;;
  logs)
    [ -f "$STACK/.env" ] || die "not started (run ./up.sh)"
    dc logs --no-color --tail 200
    ;;
  *) die "usage: up.sh [up|down|reset|status|logs]" ;;
esac
