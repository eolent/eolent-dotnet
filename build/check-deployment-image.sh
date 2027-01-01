#!/usr/bin/env bash
# Proves the image of a generated application (docs/plans/deployment-kit.md, K2): the application is generated with `eolent new`, gets its first migration (`eolent migrations add Initial`), the image builds from its Dockerfile,
# the image run with --migrate applies the migrations to an empty PostgreSQL (and a second run changes nothing), refuses a database that was made from the model, and the host in the image comes up healthy as an unprivileged user.
# The Eolent packages are not published yet, so they are packed into a feed folder INSIDE the application folder (.nuget-feed) and nuget.config names it: the Dockerfile copies the folder.
# Usage: build/check-deployment-image.sh   (from the repository root; it builds Release first; needs Docker and network)
set -euo pipefail
"$(dirname "$0")/build-release.sh"

root="$(pwd)"
work="$(mktemp -d)"
# The template engine keeps what `dotnet new install` adds under the CLI home: a home of its own leaves the templates installed on this machine alone, and goes away with $work.
export DOTNET_CLI_HOME="$work/home" DOTNET_GENERATE_ASPNET_CERTIFICATE=false
net="eolent-image-$$"
pg="eolent-image-pg-$$"
host="eolent-image-host-$$"
cleanup() {
  local status=$?
  if [ "$status" != 0 ]; then
    { echo "--- the host container's log"; docker logs "$host" 2>&1 | tail -n 40; } >&2 || true
    # The host has stopped a second after "Application started" with nothing in its log (a lost console buffer): its state says how it ended (ExitCode 137 a kill, OOMKilled, Error from the container runtime; 139 is an abort, which an unhandled .NET exception in this image also gives, so read it with the log).
    { echo "--- the host container's state"; docker inspect -f '{{json .State}}' "$host" 2>&1; } >&2 || true
  fi
  docker rm -f "$host" "$pg" >/dev/null 2>&1 || true
  docker network rm "$net" >/dev/null 2>&1 || true
  docker image rm -f "eolent-image-check:$$" >/dev/null 2>&1 || true
  # A process that is still shutting down can write into the folder while it is removed ("Directory not empty"): that must not fail a check whose steps all passed.
  rm -rf "$work" || { sleep 2; rm -rf "$work" || true; }
}
trap cleanup EXIT
export NUGET_PACKAGES="$work/packages"

version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -n 1)
dotnet pack Eolent.sln -c Release -o "$work/feed" --no-build > "$work/pack.log" 2>&1 || { tail -n 20 "$work/pack.log"; echo "dotnet pack failed."; exit 1; }
dotnet new install "$root/templates/eolent-app" >/dev/null
cd "$work"
dotnet tool install Eolent.Cli --tool-path "$work/tools" --add-source "$work/feed" --version "$version" >/dev/null
dotnet tool install dotnet-ef --tool-path "$work/tools" >/dev/null
export PATH="$work/tools:$PATH"

echo "1. Generate an application, give it its first migration."
"$work/tools/eolent" new Tickets --tenancy multi >/dev/null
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
# Before the first migration exists --migrate must fail, not report a current schema (it needs no database for that: the check comes first).
dotnet build src/Tickets.Host --no-restore -c Release >/dev/null 2>&1 || { echo "The host does not build."; exit 1; }
set +e
out="$(APP_CONNECTION='Host=127.0.0.1;Port=1;Database=none' dotnet run --project src/Tickets.Host --no-build -c Release -- --migrate 2>&1)"
code=$?
set -e
[ "$code" = 1 ] && grep -q "has no migration yet" <<<"$out" || { echo "$out"; echo "--migrate without a migration must exit 1 and say so (exit $code)."; exit 1; }
"$work/tools/eolent" migrations add Initial > "$work/migrations.log" 2>&1 || { cat "$work/migrations.log"; echo "eolent migrations add Initial failed."; exit 1; }
ls src/Tickets.Host/Migrations/PostgreSql/*_Initial.cs >/dev/null 2>&1 || { echo "The first migration was not written."; exit 1; }
# The new migration changed the project's restore inputs (none) and the lock files are there to be committed.
dotnet restore src/Tickets.Host >/dev/null
test -f src/Tickets.Host/packages.lock.json || { echo "The restore did not write the lock file."; exit 1; }

echo "2. The image builds."
# The base images of the Dockerfile and the two images the later steps run are pulled first, with retries (build/retry.sh).
. "$root/build/retry.sh"
pull_dockerfile_images Dockerfile
pull_image postgres:17-alpine
pull_image curlimages/curl
docker build -t "eolent-image-check:$$" . > "$work/docker-build.log" 2>&1 || { grep -E "error|warn" "$work/docker-build.log" | sort -u | head -15; echo "docker build failed."; exit 1; }
[ "$(docker run --rm --entrypoint id "eolent-image-check:$$" -u)" != 0 ] || { echo "The image runs as root."; exit 1; }

echo "3. --migrate on an empty PostgreSQL, twice."
docker network create "$net" >/dev/null
docker run -d --name "$pg" --network "$net" -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=tickets postgres:17-alpine >/dev/null
ready=0
for _ in $(seq 1 60); do
  if docker exec -e PGPASSWORD=postgres "$pg" psql -h 127.0.0.1 -U postgres -d tickets -tAc 'select 1' >/dev/null 2>&1; then ready=1; break; fi
  sleep 1
done
[ "$ready" = 1 ] || { echo "PostgreSQL did not answer within 60 seconds."; exit 1; }
connection="Host=$pg;Username=postgres;Password=postgres;Database=tickets"
migrate() { docker run --rm --network "$net" -e APP_CONNECTION="$1" "eolent-image-check:$$" --migrate; }
out="$(migrate "$connection" 2>&1)" || { echo "$out"; echo "--migrate failed on an empty database."; exit 1; }
grep -q "The database is up to date" <<<"$out" || { echo "$out"; echo "--migrate did not say that the database is up to date."; exit 1; }
migrate "$connection" >/dev/null 2>&1 || { echo "A second --migrate failed."; exit 1; }
rows="$(docker exec -e PGPASSWORD=postgres "$pg" psql -h 127.0.0.1 -U postgres -d tickets -tAc 'select count(*) from __eolent_migrations')"
[ "$rows" = 1 ] || { echo "Expected one row in the migration history, found $rows."; exit 1; }
tables="$(docker exec -e PGPASSWORD=postgres "$pg" psql -h 127.0.0.1 -U postgres -d tickets -tAc "select count(*) from information_schema.tables where table_schema = 'public' and table_name like 'tenants%'")"
[ "$tables" -ge 1 ] || { echo "The tenants tables were not created."; exit 1; }

echo "4. A database that was made from the model is refused, and nothing is changed."
docker exec -e PGPASSWORD=postgres "$pg" psql -h 127.0.0.1 -U postgres -tAc 'create database modelmade' >/dev/null
docker exec -e PGPASSWORD=postgres "$pg" psql -h 127.0.0.1 -U postgres -d modelmade -tAc 'create table leftover (id int)' >/dev/null
set +e
out="$(migrate "Host=$pg;Username=postgres;Password=postgres;Database=modelmade" 2>&1)"
code=$?
set -e
[ "$code" != 0 ] || { echo "--migrate accepted a database that was made from the model."; exit 1; }
grep -q "created from the model" <<<"$out" || { echo "$out"; echo "The refusal does not say what is wrong."; exit 1; }
[ "$(docker exec -e PGPASSWORD=postgres "$pg" psql -h 127.0.0.1 -U postgres -d modelmade -tAc "select count(*) from information_schema.tables where table_schema = 'public'")" = 1 ] || { echo "The refused database was changed."; exit 1; }

echo "5. The host in the image comes up healthy."
docker run -d --name "$host" --network "$net" -e APP_CONNECTION="$connection" \
  -e Authentication__Authority=https://idp.invalid -e Authentication__Audience=tickets \
  -e Logging__LogLevel__Microsoft.AspNetCore=Information "eolent-image-check:$$" >/dev/null
healthy=0
for _ in $(seq 1 60); do
  if docker exec "$host" wget -q -O - http://localhost:8080/health/ready 2>/dev/null | grep -q '"status":"ready"'; then healthy=1; break; fi
  [ "$(docker inspect -f '{{.State.Running}}' "$host")" = true ] || break
  sleep 1
done
if [ "$healthy" != 1 ]; then
  if [ "$(docker inspect -f '{{.State.Running}}' "$host")" != true ]; then
    echo "The host did not become ready: its container stopped (exit code $(docker inspect -f '{{.State.ExitCode}}' "$host"), OOMKilled $(docker inspect -f '{{.State.OOMKilled}}' "$host"))."
  else
    echo "The host did not become ready: $(docker exec "$host" wget -S -q -O - http://localhost:8080/health/ready 2>&1 | tr -d '\n' | cut -c1-300)"
  fi
  exit 1
fi
# A call without a token is refused (401), and the trace id that its problem details quote is in the JSON log lines of the host.
body="$(docker run --rm --network "$net" curlimages/curl -s -w '\n%{http_code}' "http://$host:8080/api/v1/me/access")"
[ "$(tail -n 1 <<<"$body")" = 401 ] || { echo "An unauthenticated call did not answer 401: $body"; exit 1; }
trace="$(head -n 1 <<<"$body" | sed -n 's/.*"traceId":"\([0-9a-f]\{32\}\)".*/\1/p')"
[ -n "$trace" ] || { echo "The problem details of the 401 carry no trace id: $body"; exit 1; }
# (The default level for Microsoft.AspNetCore is Warning, so this host runs with Information to have lines of the request; the JSON console writes the scopes of a line, among them the trace id.)
# The host writes the line of the request to its console a moment after the response has gone out: look for up to 10 seconds before saying that it is not there.
logged=0
for _ in $(seq 1 20); do
  # The log is read first and searched after: grep -q leaves a pipe early, and under pipefail the writer's SIGPIPE would make a found line look missing.
  lines="$(docker logs "$host" 2>&1)"
  if grep -q "$trace" <<<"$lines"; then logged=1; break; fi
  sleep 0.5
done
[ "$logged" = 1 ] || { echo "No JSON log line of the host carries the trace id $trace that the 401 quoted."; exit 1; }
echo "The image of the generated application works."
