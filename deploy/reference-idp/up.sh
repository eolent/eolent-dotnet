#!/usr/bin/env bash
# Starts the reference identity provider (ZITADEL) from ZITADEL's own compose files at the pinned version. LOCAL USE ONLY.
#   ./up.sh          start (first run: fetch and check the files, generate the secrets); then run ./bootstrap.sh
#   ./up.sh down     stop, keep the data
#   ./up.sh reset    stop and DELETE everything: data, generated secrets, claim target state
#   ./up.sh status   show the containers
#   ./up.sh logs     the logs of every container (for a failed run)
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
    mkdir -p "$STACK" "$SECRETS" "$CLAIMS_DIR" "$CLAIMS_STATE"
    [ -f "$STACK/project" ] || echo "$PROJECT" > "$STACK/project"
    # One stack at a time: they share the port 8080, the network name and the subnet. Say which other one runs instead of failing on a port.
    other="$(docker ps --format '{{.Label "com.docker.compose.project"}}|{{.Label "com.docker.compose.project.working_dir"}}' | awk -F'|' -v p="$PROJECT" '$1 ~ /^eolent-idp(-[0-9a-f]+)?$/ && $1 != p {print; exit}')"
    [ -z "$other" ] || die "another reference identity provider is running (compose project ${other%%|*}, stack ${other#*|}). Stop it with ./up.sh down in its folder first; its data is kept."
    # A stack stopped with docker stop (not ./up.sh down) keeps the network zitadel.
    net="$(docker network inspect zitadel --format '{{index .Labels "com.docker.compose.project"}}' 2>/dev/null || true)"
    [ -z "$net" ] || [ "$net" = "$PROJECT" ] || die "the network zitadel belongs to another reference identity provider (compose project $net), which was stopped without ./up.sh down. Run ./up.sh down in its folder first; its data is kept."
    refuse_copied_stack
    # ZITADEL's own files are fetched at the pinned tag and are not part of this repository (AGPL-3.0). A checksum file makes a changed tag fail loudly.
    for f in docker-compose.yml .env.example; do
      [ -f "$STACK/$f" ] || curl -fsSL -o "$STACK/$f" "$RAW/$f" || die "cannot fetch $RAW/$f"
    done
    (cd "$STACK" && sha256_check "$IDP_DIR/ZITADEL_FILES.sha256") >/dev/null || die "the downloaded files do not match ZITADEL_FILES.sha256 (version $VERSION). Do not use them. If you changed ZITADEL_VERSION on purpose, update the checksums after reading the diff."
    if [ ! -f "$STACK/.env" ]; then
      cp "$STACK/.env.example" "$STACK/.env"
      pg="$(random_hex 16)"
      set_env ZITADEL_VERSION "$VERSION"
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
    docker image rm eolent-reference-idp-claims:local >/dev/null 2>&1 || true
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
