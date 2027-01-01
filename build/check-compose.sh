#!/usr/bin/env bash
# Proves the compose file of a generated application (docs/plans/deployment-kit.md, K3): the application is generated and gets its first migration, deploy/compose.yaml is valid, `postgres`, `migrate` and `host` come up in order
# (the migrations ran to completion before the host started, the host is ready, the first tenant of Tenants:Bootstrap exists in the database, nothing of the database or the host is published), and, when the kit tarballs are given,
# the web project is added and Caddy serves it: the index page, the single page application's fallback, the proxy to the API (401 without a token), the API description, and 404 for /health.
# The Eolent packages and the kit are not published yet: the packages go into a feed folder inside the application (.nuget-feed) and the kit's tarballs into web/kit.
# With CHECK_AUTH=own the application is generated with `eolent new --auth own`: no identity provider settings (TOKENS_SIGNINGKEY instead); without a kit folder Caddy only proxies /api and /openapi (profile api, everything else is 404), with one
# the web project signs in with a password form and the `web` profile serves it.
# Usage: [CHECK_AUTH=own] build/check-compose.sh [<folder with the kit tarballs>]   (from the repository root; it builds Release first; needs Docker with compose, and node 22 or later and network for the web part)
set -euo pipefail
"$(dirname "$0")/build-release.sh"

root="$(pwd)"
tarballs=""
[ -z "${1:-}" ] || tarballs="$(cd "$1" && pwd)"
auth="${CHECK_AUTH:-oidc}"
[[ "$auth" == oidc || "$auth" == own ]] || { echo "CHECK_AUTH is oidc or own." >&2; exit 2; }
work="$(mktemp -d)"
# The template engine keeps what `dotnet new install` adds under the CLI home: a home of its own leaves the templates installed on this machine alone, and goes away with $work.
export DOTNET_CLI_HOME="$work/home" DOTNET_GENERATE_ASPNET_CERTIFICATE=false
project="eolent-k3-$$"
. "$root/build/retry.sh"
# pull_app_images: the base images of the application's Dockerfiles and the images of its services that are not built,
# pulled with retries before `compose up --build` (which then pulls nothing).
pull_app_images() {
  (
    cd "$work/Tickets/deploy"
    pull_dockerfile_images ../Dockerfile
    [ ! -f ../web/Dockerfile ] || pull_dockerfile_images ../web/Dockerfile
    COMPOSE_PROJECT_NAME="$project" pull_compose_images --env-file .env
  )
}
compose() { (cd "$work/Tickets/deploy" && COMPOSE_PROJECT_NAME="$project" docker compose --env-file .env "$@"); }
cleanup() {
  local status=$?
  if [ "$status" != 0 ] && [ -d "$work/Tickets/deploy" ]; then { echo "--- compose ps"; compose ps -a; echo "--- logs"; compose logs --tail 25; } >&2 || true; fi
  [ ! -d "$work/Tickets/deploy" ] || compose down -v --remove-orphans >/dev/null 2>&1 || true
  docker image rm -f "tickets-host:$project" "tickets-web:$project" >/dev/null 2>&1 || true
  # A process that is still shutting down can write into the folder while it is removed ("Directory not empty"): that must not fail a check whose steps all passed.
  rm -rf "$work" || { sleep 2; rm -rf "$work" || true; }
}
trap cleanup EXIT
export NUGET_PACKAGES="$work/packages"
# With the kit, --web runs @eolent/web (docs/plans/web-delegation.md): the one packed with the kit, unless the caller names another.
if [ -n "${tarballs:-}" ]; then
  export EOLENT_WEB_PACKAGE="${EOLENT_WEB_PACKAGE:-$(ls "$tarballs"/eolent-web-*.tgz 2>/dev/null | head -n 1)}"
  [ -n "$EOLENT_WEB_PACKAGE" ] || { echo "No eolent-web-*.tgz in $tarballs: pack eolent-react with pnpm check:packages (it writes @eolent/web too)."; exit 1; }
fi

version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -n 1)
dotnet pack Eolent.sln -c Release -o "$work/feed" --no-build > "$work/pack.log" 2>&1 || { tail -n 20 "$work/pack.log"; echo "dotnet pack failed."; exit 1; }
dotnet new install "$root/templates/eolent-app" >/dev/null
cd "$work"
dotnet tool install Eolent.Cli --tool-path "$work/tools" --add-source "$work/feed" --version "$version" >/dev/null
dotnet tool install dotnet-ef --tool-path "$work/tools" >/dev/null
export PATH="$work/tools:$PATH"

# A name with a dot (dotnet new accepts one) must not reach the compose project name or the image names: compose allows lowercase letters, digits, hyphens and underscores only.
mkdir "$work/slug" && (cd "$work/slug" && dotnet new eolent-app --tenancy multi -n Acme.Tickets >/dev/null)
grep -q '^name: ${COMPOSE_PROJECT_NAME:-acme-tickets}$' "$work/slug/Acme.Tickets/deploy/compose.yaml" || { echo "The compose project name of Acme.Tickets is not acme-tickets."; exit 1; }
grep -q 'image: acme-tickets-host:' "$work/slug/Acme.Tickets/deploy/compose.yaml" || { echo "The image name of Acme.Tickets is not acme-tickets-host."; exit 1; }
(cd "$work/slug" && dotnet new eolent-app --tenancy multi -n _Odd..Name_ >/dev/null)
grep -q '^name: ${COMPOSE_PROJECT_NAME:-odd-name}$' "$work/slug"/_Odd..Name_/deploy/compose.yaml || { echo "The compose project name of _Odd..Name_ is not odd-name."; exit 1; }
rm -rf "$work/slug"

echo "1. Generate the application${tarballs:+ with its web project}, give it its first migration."
"$work/tools/eolent" new Tickets --tenancy multi $([[ "$auth" == own ]] && echo "--auth own") ${tarballs:+--web} >/dev/null
cd Tickets
mkdir .nuget-feed && cp "$work/feed"/*.nupkg .nuget-feed/
cat > nuget.config <<'NUGET'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="./.nuget-feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
NUGET
dotnet restore src/Tickets.Host >/dev/null
"$work/tools/eolent" migrations add Initial > "$work/migrations.log" 2>&1 || { cat "$work/migrations.log"; echo "eolent migrations add Initial failed."; exit 1; }
if [ -n "$tarballs" ]; then
  # The web project against the kit's tarballs (the kit is not on npm yet), its lock file for `npm ci`, and the typed client from the host's description.
  mkdir web/kit && cp "$tarballs"/eolent-*.tgz web/kit/
  (cd web
    # Every @eolent package the generated project depends on, from the tarballs; one without a tarball stops the check.
    for package in $(jq -r '.dependencies | keys[] | select(startswith("@eolent/")) | sub("^@eolent/"; "")' package.json); do
      file="$(ls kit/eolent-"$package"-*.tgz 2>/dev/null | head -n 1 || true)"
      [[ -n "$file" ]] || { echo "The web project depends on @eolent/$package, and there is no tarball of it."; exit 1; }
      npm pkg set "dependencies.@eolent/$package=file:./$file" >/dev/null
    done
    npm install --no-audit --no-fund >/dev/null 2>&1) || { echo "The web project's dependencies did not install from the kit's tarballs (see the line above)."; exit 1; }
  dotnet build src/Tickets.Host --no-restore -c Release >/dev/null 2>&1 || { echo "The host does not build."; exit 1; }
  "$work/tools/eolent" web sync > "$work/sync.log" 2>&1 || { cat "$work/sync.log"; echo "eolent web sync failed."; exit 1; }
fi

echo "2. deploy/compose.yaml is valid and refuses an empty secret."
httpport=18080; httpsport=18443
if [[ "$auth" == own ]]; then
cat > deploy/.env <<ENV
SITE_ADDRESS=:80
COMPOSE_PROFILES=$([ -n "$tarballs" ] && echo web || echo api)
HTTP_PORT=$httpport
HTTPS_PORT=$httpsport
APP_VERSION=$project
POSTGRES_PASSWORD=$(openssl rand -hex 12)
TOKENS_SIGNINGKEY=$(openssl rand -base64 48 | tr -d '\n')
TENANT_BOOTSTRAP_ENABLED=true
# empty on purpose: the documented default is a generated id (the host logs it)
TENANT_ID=
TENANT_SLUG=acme
TENANT_NAME=Acme
ENV
else
cat > deploy/.env <<ENV
SITE_ADDRESS=:80
${tarballs:+COMPOSE_PROFILES=web}
HTTP_PORT=$httpport
HTTPS_PORT=$httpsport
APP_VERSION=$project
POSTGRES_PASSWORD=$(openssl rand -hex 12)
AUTHENTICATION_AUTHORITY=https://idp.invalid
AUTHENTICATION_AUDIENCE=tickets
WEB_CLIENT_ID=web-client
WEB_SCOPE=openid profile email offline_access
TENANT_BOOTSTRAP_ENABLED=true
TENANT_SLUG=acme
TENANT_NAME=Acme
TENANT_ADMINISTRATOR_EMAIL=admin@acme.test
ENV
fi
compose config -q || { echo "compose config failed."; exit 1; }
# The guard of the secret: the real .env with only POSTGRES_PASSWORD emptied must be refused, and the refusal must name it.
sed 's/^POSTGRES_PASSWORD=.*/POSTGRES_PASSWORD=/' deploy/.env > deploy/.env.empty
refusal="$(cd deploy && COMPOSE_PROJECT_NAME="$project" docker compose --env-file .env.empty config -q 2>&1 || true)"
rm -f deploy/.env.empty
grep -q 'set POSTGRES_PASSWORD' <<<"$refusal" || { echo "compose does not refuse an empty POSTGRES_PASSWORD with its message: $refusal"; exit 1; }

echo "3. docker compose up -d --build (the services of the profile: postgres, migrate, host${tarballs:+, caddy})."
pull_app_images
compose up -d --build > "$work/up.log" 2>&1 || { tail -n 40 "$work/up.log"; echo "compose up failed."; exit 1; }
migrated="$(compose ps -a --format '{{.Service}} {{.State}} {{.ExitCode}}' | awk '$1=="migrate"{print $2" "$3}')"
[ "$migrated" = "exited 0" ] || { echo "migrate did not finish successfully: $migrated"; exit 1; }
ready=0
for _ in $(seq 1 90); do
  if compose exec -T host wget -q -O - http://localhost:8080/health/ready 2>/dev/null | grep -q '"status":"ready"'; then ready=1; break; fi
  sleep 1
done
[ "$ready" = 1 ] || { echo "The host did not become ready."; exit 1; }
# The guide says `docker compose ps` shows the host as healthy: the image's HEALTHCHECK on /health/live is what makes it so.
healthy=0
for _ in $(seq 1 60); do
  [ "$(compose ps --format '{{.Service}} {{.Health}}' | awk '$1=="host"{print $2}')" = healthy ] && { healthy=1; break; }
  sleep 1
done
[ "$healthy" = 1 ] || { echo "docker compose ps does not show the host as healthy."; exit 1; }
tenant="$(compose exec -T postgres psql -U app -d app -tAc 'select "Slug" from tenants_tenants' | tr -d '[:space:]')"
[ "$tenant" = acme ] || { echo "The first tenant is not in the database (found '$tenant')."; exit 1; }
# A published port shows as "0.0.0.0:80->80/tcp" in the Publishers; a port that is only exposed on the network shows as "8080/tcp".
published="$(compose ps --format '{{.Service}} {{.Publishers}}' | awk '$1=="postgres" || $1=="host" || $1=="migrate"' | grep -c -e '->' || true)"
[ "$published" = 0 ] || { echo "The database or the host publishes a port."; exit 1; }
# And in the file itself, whatever address a port would be bound to: none of the three declares ports.
compose config --format json | jq -e '[.services.postgres, .services.migrate, .services.host] | all(has("ports") | not)' >/dev/null || { echo "compose.yaml declares ports for postgres, migrate or host."; exit 1; }

# the web service passes WEB_CONNECT_ORIGINS on (empty unless set), so an operator's .env reaches the image (hub ADR 0022)
# One service is rendered per variant (web with own tokens, caddy with an identity provider), so the check reads the one this run generated.
web_service=web; [[ "$auth" == own ]] || web_service=caddy
origins() { COMPOSE_PROFILES=web compose config --format json | jq -r --arg s "$web_service" '.services[$s].environment.WEB_CONNECT_ORIGINS // empty'; }
unset_value="$(origins)" || { echo "compose config failed."; exit 1; }
[ -z "$unset_value" ] || { echo "WEB_CONNECT_ORIGINS is not empty when it is not set."; exit 1; }
# set in the shell, and set in the operator's .env file (the line is removed again)
set_value="$(WEB_CONNECT_ORIGINS="https://maps.example.com" origins)" || { echo "compose config failed."; exit 1; }
[ "$set_value" = "https://maps.example.com" ] || { echo "The $web_service service does not pass WEB_CONNECT_ORIGINS on (shell)."; exit 1; }
echo "WEB_CONNECT_ORIGINS=https://files.example.com" >> "$work/Tickets/deploy/.env"
env_value="$(origins)" || { echo "compose config failed."; exit 1; }
sed -i.bak '/^WEB_CONNECT_ORIGINS=/d' "$work/Tickets/deploy/.env" && rm -f "$work/Tickets/deploy/.env.bak"
[ "$env_value" = "https://files.example.com" ] || { echo "The $web_service service does not pass WEB_CONNECT_ORIGINS on (.env)."; exit 1; }

if [ -n "$tarballs" ]; then
  echo "4. Caddy serves the web project and proxies the API."
  base="http://localhost:$httpport"
  up=0
  for _ in $(seq 1 60); do curl -fsS -o /dev/null "$base/" 2>/dev/null && { up=1; break; }; sleep 1; done
  [ "$up" = 1 ] || { echo "Caddy does not answer on $base."; exit 1; }
  curl -fsS "$base/" | grep -q "<title>Tickets</title>" || { echo "The index page of the web project is not served."; exit 1; }
  curl -fsS "$base/tickets/0198c4a2-6f1e-7b3a-9c52-3d5e8f1a2b4c" | grep -q "<title>Tickets</title>" || { echo "A record's address does not fall back to the index page."; exit 1; }
  curl -fsS "$base/callback?code=x" | grep -q "<title>Tickets</title>" || { echo "/callback does not fall back to the index page."; exit 1; }
  # a host with its own tokens has no identity module, so no access endpoint until the application's module maps one: its tenants list answers 401 without a token
  apipath=/api/v1/me/access; [[ "$auth" == own ]] && apipath=/api/v1/tenants
  [ "$(curl -s -o /dev/null -w '%{http_code}' "$base$apipath")" = 401 ] || { echo "The API through Caddy did not answer 401 without a token."; exit 1; }
  [ "$(curl -s -o /dev/null -w '%{http_code}' "$base/openapi/v1.json")" = 200 ] || { echo "The API description is not served through Caddy."; exit 1; }
  # the public service has a health check, and it reports healthy (a check that cannot reach Caddy's admin endpoint would report a working proxy unhealthy)
  proxy=caddy; [[ "$auth" == own ]] && proxy=web
  healthy=0
  for _ in $(seq 1 60); do
    [ "$(compose ps --format '{{.Service}} {{.Health}}' | awk -v s="$proxy" '$1==s{print $2}')" = healthy ] && { healthy=1; break; }
    sleep 1
  done
  [ "$healthy" = 1 ] || { echo "docker compose ps does not show $proxy as healthy."; exit 1; }
  [ "$(curl -s -o /dev/null -w '%{http_code}' "$base/health/ready")" = 404 ] || { echo "/health/ready is reachable from outside."; exit 1; }
  # the token lives in sessionStorage: no script of the page may be inline, and the policy must not allow one
  curl -fsS "$base/" | python3 -c 'import re,sys; bad=[t for t in re.findall(r"<script\b([^>]*)>(.*?)</script>", sys.stdin.read(), re.S|re.I) if "src=" not in t[0] or t[1].strip()]; sys.exit("The page has an inline script: " + str(bad[:1])) if bad else None' || { echo "The served index page has an inline script."; exit 1; }
  ! curl -sI "$base/" | grep -i "^content-security-policy:" | grep -qiE "script-src[^;]*unsafe|default-src[^;]*unsafe" || { echo "The Content-Security-Policy allows inline or eval script."; exit 1; }
  curl -sI "$base/" | grep -i "^content-security-policy:" | grep -qi "default-src 'self'" || { echo "The Content-Security-Policy has no default-src 'self'."; exit 1; }
  if [[ "$auth" == own ]]; then
    curl -sI "$base/" | grep -qi "^content-security-policy:.*connect-src 'self';" || { echo "The Content-Security-Policy of the own variant does not allow this site only."; exit 1; }
    ! curl -sI "$base/" | grep -qi "idp.invalid" || { echo "The Content-Security-Policy of the own variant names an identity provider."; exit 1; }
  else
    curl -sI "$base/" | grep -qi "^content-security-policy:.*connect-src 'self' https://idp.invalid" || { echo "The Content-Security-Policy does not allow the identity provider."; exit 1; }
  fi
  curl -sI "$base/" | grep -qi "^x-content-type-options: nosniff" || { echo "No X-Content-Type-Options header."; exit 1; }
fi
if [[ "$auth" == own && -z "$tarballs" ]]; then
  echo "4. Caddy proxies the API of a host with its own tokens and nothing else."
  base="http://localhost:$httpport"
  up=0
  for _ in $(seq 1 60); do [ "$(curl -s -o /dev/null -w '%{http_code}' "$base/openapi/v1.json" 2>/dev/null)" = 200 ] && { up=1; break; }; sleep 1; done
  [ "$up" = 1 ] || { echo "The API description is not served through Caddy on $base."; exit 1; }
  [ "$(curl -s -o /dev/null -w '%{http_code}' "$base/api/v1/tenants")" = 401 ] || { echo "The API through Caddy did not answer 401 without a token."; exit 1; }
  [ "$(curl -s -o /dev/null -w '%{http_code}' -H 'Authorization: Bearer not.a.token' "$base/api/v1/tenants")" = 401 ] || { echo "A bad token was not refused with 401."; exit 1; }
  [ "$(curl -s -o /dev/null -w '%{http_code}' "$base/health/ready")" = 404 ] || { echo "/health/ready is reachable from outside."; exit 1; }
  # the proxy has a health check like the web service: compose ps reports it healthy
  healthy=0
  for _ in $(seq 1 60); do
    [ "$(compose ps --format '{{.Service}} {{.Health}}' | awk '$1=="caddy"{print $2}')" = healthy ] && { healthy=1; break; }
    sleep 1
  done
  [ "$healthy" = 1 ] || { echo "docker compose ps does not show the proxy (caddy) as healthy."; exit 1; }
  [ "$(curl -s -o /dev/null -w '%{http_code}' "$base/")" = 404 ] || { echo "The root of a host with no web project did not answer 404."; exit 1; }
  curl -sI "$base/" | grep -qi "^x-content-type-options: nosniff" || { echo "No X-Content-Type-Options header."; exit 1; }
  # The host in the image is a Production host: the development token command refuses there (it is Development only, and there is no endpoint for it).
  refusal="$(compose exec -T host dotnet Tickets.Host.dll --mint-token sub=11111111-0000-4000-8000-000000000001 tenant=none 2>&1 || true)"
  grep -q "works in the Development environment only" <<<"$refusal" || { echo "--mint-token did not refuse in the image: $refusal"; exit 1; }
fi
echo "The compose file of the generated application works."
