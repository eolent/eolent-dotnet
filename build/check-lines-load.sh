#!/usr/bin/env bash
# Proves that the lines of a record work in an application the command line generated, and that their data can be loaded (hub spec/load.md section 5.5), on a real PostgreSQL: an `--auth own` application with
# `entity add --lines-of` builds with warnings as errors, is formatted and passes its tests; `load add` writes the load of the record and of its lines; a run loads them with the totals computed; a second run
# updates what changed in the old data, keeps what a person changed, and a third changes nothing.
# Needs: Docker, curl, python3. Usage: build/check-lines-load.sh   (from the repository root; it builds Release first)
set -euo pipefail
"$(dirname "$0")/build-release.sh"

work="$(mktemp -d)"
host_pid=""
db_name="eolent-linesload-check-$$"
cleanup() {
  [[ -z "$host_pid" ]] || { pkill -P "$host_pid" 2>/dev/null || true; kill "$host_pid" 2>/dev/null || true; }
  docker rm -f "$db_name" >/dev/null 2>&1 || true
  rm -rf "$work" || { sleep 2; rm -rf "$work" || true; }
}
trap cleanup EXIT
export DOTNET_CLI_HOME="$work/home" DOTNET_NOLOGO=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false
feed="$work/feed"
mkdir -p "$feed"
export NUGET_PACKAGES="$work/packages"
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -n 1)
dotnet pack Eolent.sln -c Release -o "$feed" --no-build >/dev/null
dotnet new install "$feed/Eolent.Templates.$version.nupkg" >/dev/null
dotnet tool install Eolent.Cli --tool-path "$work/tools" --add-source "$feed" --version "$version" >/dev/null
dotnet tool install dotnet-ef --tool-path "$work/tools" >/dev/null
export PATH="$work/tools:$PATH"
eolent="$work/tools/eolent"

port=$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')
docker run -d --name "$db_name" -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=app -p "127.0.0.1:$port:5432" postgres:17-alpine >/dev/null
connection="Host=127.0.0.1;Port=$port;Username=postgres;Password=postgres;Database=app"
for _ in $(seq 1 60); do docker exec "$db_name" pg_isready -h 127.0.0.1 -U postgres >/dev/null 2>&1 && break; sleep 1; done
sql() { docker exec -e PGPASSWORD=postgres "$db_name" psql -h 127.0.0.1 -U postgres -d "$1" -v ON_ERROR_STOP=1 -tAc "$2" >/dev/null; }

run() { echo "   eolent $*"; "$eolent" "$@" --json > "$work/step.json" || { cat "$work/step.json"; echo "eolent $* failed."; exit 1; }; }

cd "$work"
"$eolent" new Shop --auth own >/dev/null
cd Shop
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

echo "1. A record with lines."
run module add Sales --entity Order --plural Orders --field number:string:required
lines=(entity add OrderLine --module Sales --lines-of Order --field description:string:required --field quantity:decimal:required --field unitPrice:decimal:required --field extra:json --total 'total=quantity*unitPrice')
run "${lines[@]}"
run "${lines[@]}" # a repeat changes nothing and fails nothing
dotnet restore Shop.slnx >/dev/null
dotnet build Shop.slnx --no-restore -c Release -warnaserror >/dev/null || { dotnet build Shop.slnx --no-restore -c Release -warnaserror | grep -E 'error' | sort -u | head -40; exit 1; }
dotnet format Shop.slnx --verify-no-changes --no-restore || { echo "What the generator wrote does not pass dotnet format."; exit 1; }
dotnet test tests/Shop.Sales.Tests --no-build -c Release
dotnet test tests/Shop.Architecture.Tests --no-build -c Release

echo "2. The load of the record and its lines."
cat > names.json <<'JSON'
{
  "tables": {
    "orders": { "entity": "Order", "columns": { "number": { "property": "number" } } },
    "order_lines": { "entity": "OrderLine", "columns": { "order_id": { "property": "orderId" }, "description": { "property": "description" }, "quantity": { "property": "quantity" }, "unit_price": { "property": "unitPrice" } } }
  }
}
JSON
run load add --describe names.json
grep -q 'LoadWriter<Shop.Sales.Application.LoadOrderLine>' src/Shop.Load/Program.cs || { cat load/gaps.md; echo "load add wrote no writer for the lines."; exit 1; }
"$eolent" migrations add Initial > "$work/migrations.log" 2>&1 || { cat "$work/migrations.log"; echo "eolent migrations add failed."; exit 1; }
dotnet restore Shop.slnx >/dev/null
dotnet build Shop.slnx --no-restore -c Release >/dev/null || { dotnet build Shop.slnx --no-restore -c Release | grep -E 'error' | sort -u | head -40; exit 1; }

sql app 'CREATE DATABASE old'
sql old 'CREATE TABLE orders (id int PRIMARY KEY, number text NOT NULL)'
sql old 'CREATE TABLE order_lines (id int PRIMARY KEY, order_id int NOT NULL REFERENCES orders(id), description text NOT NULL, quantity numeric(18,2) NOT NULL, unit_price numeric(18,2) NOT NULL)'
sql old "INSERT INTO orders VALUES (1, 'A-1')"
sql old "INSERT INTO order_lines VALUES (10, 1, 'first', 2, 3.50), (11, 1, 'second', 1, 10)"

user="11111111-1111-4111-8111-111111111111"   # the development administrator of appsettings.Development.json
url="http://127.0.0.1:$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')"
export ASPNETCORE_ENVIRONMENT=Development APP_CONNECTION="$connection"
export EOLENT_LOAD_SOURCE="Host=127.0.0.1;Port=$port;Username=postgres;Password=postgres;Database=old"
set -a; . load/load-key.env; set +a
token=$(dotnet run --project src/Shop.Host --no-build -c Release -- --mint-token "sub=$user" tenant=none | tail -n 1)
[[ -n "$token" ]] || { echo "No development token was minted."; exit 1; }
ASPNETCORE_URLS="$url" dotnet run --project src/Shop.Host --no-build -c Release > "$work/host.log" 2>&1 &
host_pid=$!
ready=0
for _ in $(seq 1 90); do
  curl -fsS -o /dev/null "$url/health/ready" 2>/dev/null && ready=1 && break
  kill -0 "$host_pid" 2>/dev/null || { cat "$work/host.log"; echo "The host exited while starting."; exit 1; }
  sleep 1
done
[[ "$ready" = 1 ]] || { cat "$work/host.log"; echo "The host was not ready within 90 seconds."; exit 1; }

load() { dotnet run --project src/Shop.Load --no-build -c Release -- "$@" > "$work/load.log" 2>&1 || { cat "$work/load.log"; echo "load $* failed."; exit 1; }; cat "$work/load.log"; }
call() { # method path [body] [if-match]
  local args=(-sSg -o "$work/body" -D "$work/headers" -w '%{http_code}' -X "$1" -H "Authorization: Bearer $token" -H 'Content-Type: application/json')
  [[ -z "${3:-}" ]] || args+=(--data "$3")
  [[ -z "${4:-}" ]] || args+=(-H "If-Match: $4")
  status=$(curl "${args[@]}" "$url$2") || { tail -n 30 "$work/host.log"; echo "curl failed: $1 $2"; exit 1; }
}
etag() { grep -i '^etag:' "$work/headers" | head -n 1 | sed 's/^[^:]*: *//; s/\r$//'; }
json() { python3 -c 'import json,sys; d=json.load(open(sys.argv[1])); print(eval(sys.argv[2]))' "$work/body" "$1"; }
expect() { [[ "$status" == "$1" ]] || { tail -n 30 "$work/host.log"; echo "$2: expected $1, got $status: $(head -c 600 "$work/body")"; exit 1; }; }
order() { call GET "/api/v1/orders/$id"; expect 200 "read"; }
is() { local got; got=$(json "$1"); [[ "$got" == "$2" ]] || { cat "$work/body"; echo; echo "$3: expected $2, got $got."; exit 1; }; }

echo "3. The first run."
load run
call GET /api/v1/orders; expect 200 "list"
is 'len(d["items"])' 1 "orders loaded"
id=$(json 'd["items"][0]["id"]')
order
is '[l["description"] for l in d["lines"]]' "['first', 'second']" "the lines in the order of their keys"
is 'float(d["total"])' 17.0 "the total computed by the load"
is '[float(l["amount"]) for l in d["lines"]]' "[7.0, 10.0]" "the amounts computed by the load"
load check

echo "4. A person changes the second line; the old data changes both; a second run updates the first and keeps the second."
body=$(json 'json.dumps({"lines": [{"id": l["id"], "description": "changed by a person" if l["description"] == "second" else l["description"], "quantity": l["quantity"], "unitPrice": l["unitPrice"]} for l in d["lines"]]})')
call PATCH "/api/v1/orders/$id" "$body" "$(etag)"; expect 200 "change of a person"
sql old 'UPDATE order_lines SET quantity = 4 WHERE id = 10'
sql old "UPDATE order_lines SET description = 'changed in the old system' WHERE id = 11"
load run
order
is '[l["description"] for l in d["lines"]]' "['first', 'changed by a person']" "what a person changed is kept"
is '[float(l["quantity"]) for l in d["lines"]]' "[4.0, 1.0]" "the line nobody changed is updated"
is 'float(d["total"])' 24.0 "the total after the update"

echo "5. A third run changes nothing."
before=$(etag)
load run
order
[[ "$(etag)" == "$before" ]] || { echo "A run with nothing new changed the record."; exit 1; }

echo "The lines of a generated application are saved with their record and their data loads."
