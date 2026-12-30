#!/usr/bin/env bash
# The import of an existing application, end to end (hub ADR 0017 and 0018), on the hub's sample shop: an application that `eolent new --tenancy multi --auth own` generates takes the shop's tables over with
# `eolent db import` (the owner's answers come from build/db-import/answer.py), the adoption scripts are run with the database's own tool, and then
#   - the shop goes on writing its tables (build/db-import/shop-writes.sql), and every row it writes has an identifier,
#   - the generated modules build with warnings as errors, their manifests match their code and their tests pass,
#   - the running application passes the hub's conformance categories bound tenant, imported entities and records over several tables.
# Then the shop's schema changes (a new table, a new column, a column that goes) and the path is taken again: `db import` says what changed and stops, a second `--generate` keeps the file that a person
# edited and writes its difference as a patch, `db adopt` runs the new scripts, the application builds and passes its tests, and the rollback takes away what the adoption added.
# Needs: Docker, python3, curl, Node.js 20 or later, and HUB, the folder of the hub at the commit of the workflow.
# Usage: HUB=<folder> build/check-db-import.sh postgresql|sqlserver   (from the repository root; it builds Release first)
set -euo pipefail
"$(dirname "$0")/build-release.sh"

provider="${1:-}"
[[ "$provider" == postgresql || "$provider" == sqlserver ]] || { echo "Usage: build/check-db-import.sh postgresql|sqlserver" >&2; exit 2; }
[[ -f "${HUB:-}/conformance/fixtures/sample-shop/$provider.sql" ]] || { echo "HUB must be a folder of the hub with conformance/fixtures/sample-shop." >&2; exit 2; }
command -v docker >/dev/null && docker info >/dev/null 2>&1 || { echo "Docker is not running." >&2; exit 1; }

root="$(pwd)"
hub="$(cd "$HUB" && pwd)"
scripts="$root/build/db-import"
work="$(mktemp -d)"
host_pid=""
container=""
cleanup() {
  [[ -z "$host_pid" ]] || { pkill -P "$host_pid" 2>/dev/null || true; kill "$host_pid" 2>/dev/null || true; }
  [[ -z "$container" ]] || docker rm -f "$container" >/dev/null 2>&1 || true
  rm -rf "$work" || { sleep 2; rm -rf "$work" || true; }
}
trap cleanup EXIT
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
dotnet tool install dotnet-ef --tool-path "$work/tools" >/dev/null
export PATH="$work/tools:$PATH"

tenant_a="6b1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e10"
tenant_b="c2d4e6f8-1a3b-4c5d-9e7f-0a1b2c3d4e5f"
user_a="11111111-1111-4111-8111-111111111111"
user_b="22222222-2222-4222-8222-222222222222"

step() { echo; echo "== $*"; }

step "A new application, from the packages of this build"
cd "$work"
"$eolent" new Acme --tenancy multi --auth own >/dev/null
cd Acme
cat > nuget.config <<NUGET
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
NUGET
program="src/Acme.Host/Program.cs"
if [[ "$provider" == sqlserver ]]; then
  python3 "$scripts/host.py" sqlserver "$program"
  dotnet add src/Acme.Host/Acme.Host.csproj package Eolent.Kernel.Data.SqlServer --version "$version" >/dev/null
fi
# The command line takes the SQL Server driver from a built application.
dotnet build -warnaserror -v q

step "The sample shop on $provider"
port=$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')
password="Throwaway-pw1!"
if [[ "$provider" == postgresql ]]; then
  container=$(docker run -d -e POSTGRES_PASSWORD="$password" -e POSTGRES_DB=shopdb -p "127.0.0.1:$port:5432" postgres:18-alpine)
  # Over TCP: the server that initialises the database listens on its socket only.
  sql() { docker exec -i -e PGPASSWORD="$password" "$container" psql -h 127.0.0.1 -U postgres -d shopdb -X -q -t -A -v ON_ERROR_STOP=1; }
  connection="Host=127.0.0.1;Port=$port;Username=postgres;Password=$password;Database=shopdb"
  ready="SELECT 1;"
  driver=()
else
  container=$(docker run -d -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD="$password" -p "127.0.0.1:$port:1433" mcr.microsoft.com/mssql/server:2022-latest)
  sql() { { cat; printf '\nGO\n'; } | docker exec -i -e SQLCMDPASSWORD="$password" "$container" /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -C -I -b -h -1 -W -d "${database:-shopdb}"; }
  connection="Server=127.0.0.1,$port;User Id=sa;Password=$password;Database=shopdb;TrustServerCertificate=true"
  ready="SELECT 1;"
  driver=(--provider sqlserver)
fi
for _ in $(seq 1 90); do echo "$ready" | database=master sql >/dev/null 2>&1 && break; sleep 2; done
[[ "$provider" == postgresql ]] || echo "CREATE DATABASE shopdb;" | database=master sql >/dev/null
sql < "$hub/conformance/fixtures/sample-shop/$provider.sql" >/dev/null

step "eolent db import: the report, the owner's answers, the modules"
export EOLENT_DB_CONNECTION="$connection"
import() {
  local module=$1 tables=$2
  "$eolent" db import --module "$module" --schema shop --tables "$tables" "${driver[@]+"${driver[@]}"}" >/dev/null
  python3 "$scripts/answer.py" "import/$module.import.json"
  "$eolent" db import --module "$module" --schema shop --tables "$tables" "${driver[@]+"${driver[@]}"}" >/dev/null
}
import Catalog categories
"$eolent" db import --module Catalog --generate >/dev/null
import Shop products,customers,orders,parties,party_customers,party_suppliers,party_persons,party_companies
"$eolent" db import --module Shop --generate >/dev/null

step "The adoption scripts, run by the database's own tool"
for module in Catalog Shop; do
  sql < "import/$module.adopt.$provider.sql" >/dev/null
  [[ ! -f "import/$module.adopt-window.$provider.sql" ]] || sql < "import/$module.adopt-window.$provider.sql" >/dev/null
done

step "The shop goes on writing"
sql < "$scripts/shop-writes.sql" >/dev/null
missing=$(echo "SELECT (SELECT COUNT(*) FROM shop.categories WHERE eolent_id IS NULL) + (SELECT COUNT(*) FROM shop.products WHERE eolent_id IS NULL) + (SELECT COUNT(*) FROM shop.parties WHERE eolent_id IS NULL) + (SELECT COUNT(*) FROM shop.orders WHERE eolent_id IS NULL);" | sql | tr -d '[:space:]')
[[ "$missing" == 0* ]] || { echo "Rows that the shop wrote have no identifier: $missing"; exit 1; }

step "The generated modules: build, manifests, tests"
export APP_CONNECTION="$connection"
export Eolent__BoundTenants__catalog="$tenant_a"
export Eolent__BoundTenants__shop="$tenant_a"
dotnet build -warnaserror -v q
for module in Catalog Shop; do dotnet test "tests/Acme.$module.Tests" --no-build; done
dotnet test tests/Acme.Architecture.Tests --no-build
# The host from here on runs in Development, where it has the development signing key and can mint a token.
export ASPNETCORE_ENVIRONMENT=Development
dotnet run --project src/Acme.Host --no-build --no-launch-profile -- --manifests=check

step "The application's own tables: a first migration, which leaves the shop's tables alone"
"$eolent" migrations add Initial --provider "$provider" >/dev/null
! grep -rqi '"shop"' src/Acme.Host/Migrations/*/*_Initial.cs || { echo "The migration touches the shop's schema."; exit 1; }
python3 "$scripts/host.py" conformance "$program" "$tenant_a" "$tenant_b"
dotnet build -warnaserror -v q
dotnet run --project src/Acme.Host --no-build --no-launch-profile -- --migrate

step "The hub's conformance: bound tenant, imported entities, records over several tables"
export Accounts__Administrators__0="$user_a"
export Accounts__Administrators__1="$user_b"
token() { dotnet run --project src/Acme.Host --no-build --no-launch-profile -- --mint-token "sub=$1" "tenant=$2" | tail -n 1; }
export EOLENT_TOKEN_TENANT_A="$(token "$user_a" "$tenant_a")"
export EOLENT_TOKEN_TENANT_B="$(token "$user_b" "$tenant_b")"
app_port=$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')
base="http://127.0.0.1:$app_port"
dotnet run --project src/Acme.Host --no-build --no-launch-profile -- --urls "$base" > "$work/host.log" 2>&1 &
host_pid=$!
for _ in $(seq 1 90); do
  [[ "$(curl -s -o /dev/null -w '%{http_code}' "$base/health/ready" || true)" == 200 ]] && break
  kill -0 "$host_pid" 2>/dev/null || break
  sleep 1
done
[[ "$(curl -s -o /dev/null -w '%{http_code}' "$base/health/ready" || true)" == 200 ]] || { echo "The application did not become ready:"; tail -n 60 "$work/host.log"; exit 1; }

python3 "$scripts/fixtures.py" "$hub/conformance/fixtures/example-shop.json" "$tenant_a" "$tenant_b" "$work/fixtures.json"
# The statements the suite runs as the other application: the database's own tool reads one from the standard input.
declare -f sql > "$work/shop-sql"
cat >> "$work/shop-sql" <<SQL
sql
SQL
export container password database=shopdb
export EOLENT_SQL_COMMAND="bash $work/shop-sql"
export EOLENT_BASE_URL="$base"
export EOLENT_FIXTURES="$work/fixtures.json"
(cd "$hub" && node --test --test-concurrency=1 --test-reporter=spec conformance/tests/bound-tenant.test.mjs conformance/tests/imported-entities.test.mjs conformance/tests/imported-records.test.mjs) | tee "$work/conformance.log" \
  || { echo "--- the application's log"; grep -iE 'fail|error|exception' "$work/host.log" | tail -n 40; exit 1; }
# EOLENT_REQUIRE_ALL_PRINCIPALS would ask for host principals too, which an application without an identity module has none of. So the skipped tests are counted instead: the one of the referrer, a
# tenant-scoped module of the application's own that refers to an imported entity, which this application has not.
grep -q '^ℹ skipped 1$' "$work/conformance.log" || { echo "Another number of conformance tests was skipped than the one of the referrer."; exit 1; }

step "The shop's schema changes: db adopt refuses the old script, db import says what changed"
pkill -P "$host_pid" 2>/dev/null || true
kill "$host_pid" 2>/dev/null || true
host_pid=""
# The shop's team adds a table and a column, and drops one that the application reads.
if [[ "$provider" == postgresql ]]; then
  key="integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY"
else
  key="int IDENTITY(1,1) PRIMARY KEY"
fi
sql <<SQL >/dev/null
ALTER TABLE shop.products ADD note varchar(100);
CREATE TABLE shop.brands (brand_id $key, name varchar(50) NOT NULL);
ALTER TABLE shop.customers DROP COLUMN full_name;
SQL
# refused <what has to be said> <command ...>: the command has to fail and to say it.
refused() {
  local said=$1
  shift
  if "$@" >"$work/refused.log" 2>&1; then echo "Should have failed: $*"; exit 1; fi
  grep -q "$said" "$work/refused.log" || { echo "Another refusal than \"$said\":"; cat "$work/refused.log"; exit 1; }
}
refused "changed since the import" "$eolent" db adopt --module Shop --apply --database shopdb
# A person's own change in a generated file.
edited=$(find . -name Product.cs -path '*Shop*' -not -path '*/obj/*' | head -n 1)
[[ -n "$edited" ]] || { echo "No Product.cs was generated."; exit 1; }
echo "// The owner's own line." >>"$edited"
tables=products,customers,orders,parties,party_customers,party_suppliers,party_persons,party_companies,brands
again=(db import --module Shop --schema shop --tables "$tables" "${driver[@]+"${driver[@]}"}")
refused "full_name" "$eolent" "${again[@]}"
python3 "$scripts/answer.py" import/Shop.import.json
refused "full_name" "$eolent" "${again[@]}"
grep -q "full_name" import/Shop.changes.md && grep -q "brands" import/Shop.changes.md || { echo "The changes are not all named:"; cat import/Shop.changes.md; exit 1; }

step "A second generate: the edited file is kept, its difference is a patch"
"$eolent" db import --module Shop --generate >/dev/null
grep -q "The owner's own line" "$edited" || { echo "The edited file was overwritten."; exit 1; }
[[ -f import/Shop.patch ]] || { echo "There is no patch."; exit 1; }
git apply import/Shop.patch
grep -q "Note" "$edited" && grep -q "The owner's own line" "$edited" || { echo "The patch did not give the edited file the new column."; exit 1; }
"$eolent" "${again[@]}" >/dev/null

step "db adopt runs the new scripts; the application builds and passes its tests"
# adopt <module> [--window | --rollback]: the statements it shows are kept, and what it says of a failure is printed.
adopt() {
  local module=$1
  shift
  "$eolent" db adopt --module "$module" "$@" --apply --database shopdb >"$work/adopt.log" 2>"$work/adopt.statements" \
    || { echo "db adopt $module $* failed:"; cat "$work/adopt.log"; exit 1; }
}
adopt Shop
[[ ! -f "import/Shop.adopt-window.$provider.sql" ]] || adopt Shop --window
dotnet build -warnaserror -v q
for module in Catalog Shop; do dotnet test "tests/Acme.$module.Tests" --no-build; done
dotnet test tests/Acme.Architecture.Tests --no-build
dotnet run --project src/Acme.Host --no-build --no-launch-profile -- --manifests=check

step "The rollback takes away what the adoption added"
for module in Shop Catalog; do adopt "$module" --rollback; done
left=$(echo "SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'shop' AND column_name LIKE 'eolent%';" | sql | tr -d '[:space:]')
[[ "$left" == 0* ]] || { echo "Columns of the adoption are left: $left"; exit 1; }

echo
echo "The import of the sample shop on $provider passes."
