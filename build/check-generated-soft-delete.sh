#!/usr/bin/env bash
# Proves that a soft delete works in an application the command line generated, on a real PostgreSQL (eolent-dotnet#413): an `--auth own` application with an entity written by `entity add --delete`, its host started,
# and one person who deletes a record, sees it in the deleted list with their own id as `deletedBy`, restores it, deletes it again and purges it. The sample (and the conformance suite that runs against it) owns entities
# of a record scope, so a delete there always has a caller of its own; an application with no owned entity does not, and a defect that left `deletedBy` empty went through every other check.
# Needs: Docker or a PostgreSQL on APP_CONNECTION, curl, python3. Usage: build/check-generated-soft-delete.sh   (from the repository root; it builds Release first)
set -euo pipefail
"$(dirname "$0")/build-release.sh"

root="$(pwd)"
work="$(mktemp -d)"
host_pid=""
db_name=""
cleanup() {
  [[ -z "$host_pid" ]] || { pkill -P "$host_pid" 2>/dev/null || true; kill "$host_pid" 2>/dev/null || true; }
  [[ -z "$db_name" ]] || docker rm -f "$db_name" >/dev/null 2>&1 || true
  rm -rf "$work" || { sleep 2; rm -rf "$work" || true; }
}
trap cleanup EXIT
# The template engine keeps what `dotnet new install` adds under the CLI home: a home of its own leaves the installed templates of the machine alone.
export DOTNET_CLI_HOME="$work/home"
export DOTNET_NOLOGO=1
feed="$work/feed"
mkdir -p "$feed"
export NUGET_PACKAGES="$work/packages"
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -n 1)
dotnet pack Eolent.sln -c Release -o "$feed" --no-build >/dev/null
dotnet new install "$feed/Eolent.Templates.$version.nupkg" >/dev/null
dotnet tool install Eolent.Cli --tool-path "$work/tools" --add-source "$feed" --version "$version" >/dev/null
eolent="$work/tools/eolent"

if [[ -n "${APP_CONNECTION:-}" ]]; then
  connection="$APP_CONNECTION"
else
  command -v docker >/dev/null && docker info >/dev/null 2>&1 || { echo "Docker is not running and APP_CONNECTION is not set." >&2; exit 1; }
  db_name="eolent-softdelete-check-$$"
  port=$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')
  docker run -d --name "$db_name" -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=app_dev -p "127.0.0.1:$port:5432" postgres:17-alpine >/dev/null
  connection="Host=127.0.0.1;Port=$port;Username=postgres;Password=postgres;Database=app_dev"
  for _ in $(seq 1 40); do docker exec "$db_name" pg_isready -U postgres >/dev/null 2>&1 && break; sleep 1; done
fi

cd "$work"
"$eolent" new Vault --auth own >/dev/null
cd Vault
cat > nuget.config <<NUGET
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="feed" value="$feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="feed"><package pattern="Eolent.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
NUGET
# No owned entity anywhere in this application: the delete below has no record scope, only the caller of the request.
"$eolent" module add Archive --entity Folder --plural Folders --field name:string:required >/dev/null
"$eolent" entity add Document --module Archive --plural Documents --field title:string:required:100 --delete >/dev/null
grep -q 'ISoftDeletable' src/Vault.Archive/Vault.Archive.Domain/Document.cs || { echo "Document (--delete) is not soft-deletable."; exit 1; }
! grep -rq 'IOwnedBy' src || { echo "The application has an owned entity: the check would not prove what it is for."; exit 1; }
dotnet restore Vault.slnx >/dev/null
dotnet build Vault.slnx --no-restore -c Release >/dev/null || { dotnet build Vault.slnx --no-restore -c Release | grep -E 'error' | sort -u | head -20; exit 1; }

user="11111111-1111-4111-8111-111111111111"   # the development administrator of appsettings.Development.json
url="http://127.0.0.1:$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')"
export ASPNETCORE_ENVIRONMENT=Development APP_CONNECTION="$connection"
token=$(dotnet run --project src/Vault.Host --no-build -c Release -- --mint-token "sub=$user" tenant=none | tail -n 1)
[[ -n "$token" ]] || { echo "No development token was minted."; exit 1; }
ASPNETCORE_URLS="$url" dotnet run --project src/Vault.Host --no-build -c Release > "$work/host.log" 2>&1 &
host_pid=$!
ready=0
for _ in $(seq 1 90); do
  curl -fsS -o /dev/null "$url/health/ready" 2>/dev/null && ready=1 && break
  kill -0 "$host_pid" 2>/dev/null || { cat "$work/host.log"; echo "The host exited while starting."; exit 1; }
  sleep 1
done
[[ "$ready" = 1 ]] || { cat "$work/host.log"; echo "The host was not ready within 90 seconds."; exit 1; }

# One request: prints "<status> <body>" with the ETag header on a line of its own first.
call() { # method path [body] [if-match]
  local args=(-sSg -o "$work/body" -D "$work/headers" -w '%{http_code}' -X "$1" -H "Authorization: Bearer $token" -H 'Content-Type: application/json')
  [[ -z "${3:-}" ]] || args+=(--data "$3")
  [[ -z "${4:-}" ]] || args+=(-H "If-Match: $4")
  status=$(curl "${args[@]}" "$url$2") || { tail -n 30 "$work/host.log"; echo "curl failed: $1 $2"; exit 1; }
}
etag() { grep -i '^etag:' "$work/headers" | head -n 1 | sed 's/^[^:]*: *//; s/\r$//'; }
json() { python3 -c 'import json,sys; d=json.load(open(sys.argv[1])); print(eval(sys.argv[2]))' "$work/body" "$1"; }
expect() { [[ "$status" == "$1" ]] || { cat "$work/host.log" | tail -n 30; echo "$2: expected $1, got $status: $(head -c 400 "$work/body")"; exit 1; }; }

echo "1. Create, delete as the caller."
call POST /api/v1/documents '{"title":"first"}'; expect 201 "create"
id=$(json 'd["id"]')
call GET "/api/v1/documents/$id"; expect 200 "read"
call DELETE "/api/v1/documents/$id" "" "$(etag)"; expect 204 "delete"
call GET "/api/v1/documents/$id"; expect 404 "read of a deleted record"

echo "2. The deleted list shows who deleted it."
call GET '/api/v1/documents?filter[deleted]=true'; expect 200 "deleted list"
by=$(json "next((i.get('deletedBy') for i in d['items'] if i['id']=='$id'), 'MISSING')")
at=$(json "next((i.get('deletedAt') for i in d['items'] if i['id']=='$id'), 'MISSING')")
[[ "$by" == "$user" ]] || { echo "deletedBy is '$by', expected the caller $user (a delete in an application with no owned entity)."; exit 1; }
[[ "$at" != "None" && "$at" != "MISSING" ]] || { echo "deletedAt is '$at'."; exit 1; }

echo "3. Restore, delete again, purge."
call POST "/api/v1/documents/$id/actions/restore"; expect 200 "restore"
[[ "$(json 'd["title"]')" == "first" ]] || { echo "The restored record has other values."; exit 1; }
call GET "/api/v1/documents/$id"; expect 200 "read after restore"
call DELETE "/api/v1/documents/$id" "" "$(etag)"; expect 204 "second delete"
call POST "/api/v1/documents/$id/actions/purge"; expect 204 "purge"
call GET '/api/v1/documents?filter[deleted]=true'; expect 200 "deleted list after purge"
[[ "$(json "any(i['id']=='$id' for i in d['items'])")" == "False" ]] || { echo "A purged record is still in the deleted list."; exit 1; }

echo "A soft delete in a generated application stamps the caller, restores and purges."
