#!/usr/bin/env bash
# Drives the screens of a generated application in a browser. An application with the entities that people make (required text, long text, groups, a lookup with an order, a reference, a child section,
# soft delete, a department-owned entity, an import) is generated, its web project type-checked, tested and built, its host started on PostgreSQL behind a stand-in identity provider, and Playwright
# (build/web-browser/screens) works with it as an administrator and as a person who may only read. The other checks type the screens and test them with a client that is made up; this one presses the buttons.
# Needs: Docker or a PostgreSQL on APP_CONNECTION, curl, python3, jq, Node.js 22.18 or later. The kit (@eolent/*) is taken from the tarballs that `pnpm check:packages` of eolent-react writes.
# Usage: build/check-generated-screens.sh <folder with the kit tarballs>   (from the repository root, after a restore and a Release build)
# Optional: EOLENT_BROWSER_RESULTS=<folder> keeps the logs and traces of a failure there; EOLENT_BROWSER_SKIP_INSTALL=1 skips `playwright install`.
set -euo pipefail

root="$(pwd)"
tarballs="$(cd "${1:?usage: build/check-generated-screens.sh <folder with the kit tarballs>}" && pwd)"
work="$(mktemp -d)"
pids=()
db_name=""
cleanup() {
  local status=$?
  for pid in ${pids[@]+"${pids[@]}"}; do pkill -P "$pid" 2>/dev/null || true; kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; done
  if [[ "$status" != 0 && -n "${EOLENT_BROWSER_RESULTS:-}" ]]; then
    mkdir -p "$EOLENT_BROWSER_RESULTS" && cp -R "$work"/*.log "$work/results" "$EOLENT_BROWSER_RESULTS/" 2>/dev/null || true
  fi
  [[ -z "$db_name" ]] || docker rm -f "$db_name" >/dev/null 2>&1 || true
  rm -rf "$work" || { sleep 2; rm -rf "$work" || true; }
}
trap cleanup EXIT
export DOTNET_CLI_HOME="$work/home" DOTNET_NOLOGO=1 NUGET_PACKAGES="$work/packages"
export EOLENT_WEB_PACKAGE="${EOLENT_WEB_PACKAGE:-$(ls "$tarballs"/eolent-web-*.tgz | head -n 1)}"
feed="$work/feed"
mkdir -p "$feed"
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -n 1)
free_port() { python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])'; }

echo "1. Generate the application."
dotnet pack Eolent.sln -c Release -o "$feed" --no-build >/dev/null
dotnet new install "$feed/Eolent.Templates.$version.nupkg" >/dev/null
dotnet tool install Eolent.Cli --tool-path "$work/tools" --add-source "$feed" --version "$version" >/dev/null
eolent="$work/tools/eolent"
run() { "$eolent" "$@" > "$work/step.log" 2>&1 || { cat "$work/step.log"; echo "Failed: eolent $*"; exit 1; }; }
cd "$work"
# --auth proxy: the host checks the tokens of an identity provider and keeps users, roles and departments, and the web project holds no token, so the browser needs no sign-in pages.
run new Shop --auth proxy --web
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
run module add Work --entity Priority --plural Priorities --lookup --row Low --row Normal --row 'Urgent=Very urgent' --ui
run entity add Project --module Work --field name:string:required --field code:string:required:20 --key code --field summary:text --field 'status:string:required:20:values=Open|Done:default=Open' --field priorityId:guid:required:ref=Priority --field street:string:100:group=Address --field city:string:100:group=Address --field budget:decimal:precision=18,2 --field due:date --field billable:bool --ui --delete
run entity add Activity --plural Activities --module Work --field name:string:required --field notes:text --field position:int --field projectId:guid:required:ref=Project --ui --delete
run entity add Dossier --plural Dossiers --module Work --field name:string:required --field notes:string:200 --owned department --ui --delete
dotnet restore Shop.slnx >/dev/null
dotnet build Shop.slnx --no-restore -c Release > "$work/build.log" 2>&1 || { grep -E " error " "$work/build.log" | sort -u | head -20; exit 1; }

echo "2. The web project against the kit: type-check, tests, build."
cd web
for package in $(jq -r '.dependencies | keys[] | select(startswith("@eolent/")) | sub("^@eolent/"; "")' package.json); do
  npm pkg set "dependencies.@eolent/$package=file:$(ls "$tarballs"/eolent-"$package"-*.tgz | head -n 1)" >/dev/null
done
npm install --no-audit --no-fund > "$work/npm.log" 2>&1 || { tail -n 20 "$work/npm.log"; exit 1; }
cd ..
run web sync
cd web
npm run typecheck > "$work/web.log" 2>&1 && NO_COLOR=1 npm test >> "$work/web.log" 2>&1 && npm run build >> "$work/web.log" 2>&1 || { tail -n 40 "$work/web.log"; echo "The web project fails."; exit 1; }
cd ..

echo "3. Start the database, the identity provider, the host and the web server."
if [[ -n "${APP_CONNECTION:-}" ]]; then
  connection="$APP_CONNECTION"
else
  . "$root/build/retry.sh"
  pull_image postgres:17-alpine
  db_name="eolent-screens-check-$$"
  docker run -d --name "$db_name" -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=app_dev -p 127.0.0.1::5432 postgres:17-alpine >/dev/null
  connection="Host=127.0.0.1;Port=$(docker port "$db_name" 5432/tcp | head -n 1 | sed 's/.*://');Username=postgres;Password=postgres;Database=app_dev"
  for _ in $(seq 1 60); do docker exec "$db_name" psql -h 127.0.0.1 -U postgres -d app_dev -tAc 'select 1' >/dev/null 2>&1 && break; sleep 1; done
fi
issuer_port=$(free_port)
node "$root/build/web-browser/issuer.mjs" serve "$work/issuer.pem" "$issuer_port" > "$work/issuer.log" 2>&1 &
pids+=("$!")
token_of() { node "$root/build/web-browser/issuer.mjs" token "$work/issuer.pem" "$issuer_port" "$1" "$1@shop.test"; }
for _ in $(seq 1 30); do [[ -f "$work/issuer.pem" ]] && curl -fsS -o /dev/null "http://127.0.0.1:$issuer_port/jwks" 2>/dev/null && break; sleep 1; done
admin="$(token_of admin)"
reader="$(token_of reader)"

api="http://127.0.0.1:$(free_port)"
ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS="$api" APP_CONNECTION="$connection" \
  Authentication__Authority="http://127.0.0.1:$issuer_port" Authentication__Audience=shop Identity__Bootstrap__TenantAdministrators__0=admin@shop.test \
  dotnet run --project src/Shop.Host --no-build -c Release > "$work/host.log" 2>&1 &
pids+=("$!")
ready=0
for _ in $(seq 1 90); do
  curl -fsS -o /dev/null "$api/health/ready" 2>/dev/null && ready=1 && break
  kill -0 "${pids[1]}" 2>/dev/null || break
  sleep 1
done
[[ "$ready" = 1 ]] || { tail -n 40 "$work/host.log"; echo "The host did not become ready."; exit 1; }

call() { # token method path [body]: the answer is in $work/answer; anything but 2xx stops the check
  local status
  status=$(curl -sS -o "$work/answer" -w '%{http_code}' -X "$2" -H "Authorization: Bearer $1" -H 'Content-Type: application/json' ${4:+--data "$4"} "$api$3" || true) # no answer at all is 000, and is reported below
  [[ "$status" == 2* ]] || { tail -n 20 "$work/host.log"; echo "$2 $3: $status $(head -c 400 "$work/answer")"; exit 1; }
}
answer() { jq -r "$1" "$work/answer"; }
# The administrator signs in (the invitation of the start is bound), invites a reader with a role that reads, and both are members of the department Sales.
call "$admin" GET /api/v1/me/access
call "$admin" GET '/api/v1/users?limit=50'
admin_id=$(answer '.items[] | select(.email == "admin@shop.test") | .id')
call "$admin" POST /api/v1/roles '{"name":"Reader","description":"Reads the work"}'
role=$(answer .id)
call "$admin" POST "/api/v1/roles/$role/grants" '{"permissions":["Work.Priorities.Read","Work.Projects.Read","Work.Activities.Read","Work.Dossiers.Read"]}'
call "$admin" POST /api/v1/users "{\"email\":\"reader@shop.test\",\"displayName\":\"Reader\",\"roleIds\":[\"$role\"]}"
reader_id=$(answer .id)
call "$reader" GET /api/v1/me/access
call "$admin" POST /api/v1/departments '{"name":"Sales","code":"SAL"}'
department=$(answer .id)
call "$admin" PUT "/api/v1/departments/$department/members/$admin_id"
call "$admin" PUT "/api/v1/departments/$department/members/$reader_id"

web="http://127.0.0.1:$(free_port)"
(cd web && EOLENT_API_URL="$api" exec node_modules/.bin/vite preview --host 127.0.0.1 --port "${web##*:}" --strictPort) > "$work/vite.log" 2>&1 &
pids+=("$!")
for _ in $(seq 1 60); do curl -fsS -o /dev/null "$web/" 2>/dev/null && break; sleep 1; done

echo "4. The browser."
cd "$root/build/web-browser"
npm ci --no-audit --no-fund > "$work/playwright.log" 2>&1 || { tail -n 20 "$work/playwright.log"; exit 1; }
[[ -n "${EOLENT_BROWSER_SKIP_INSTALL:-}" ]] || npx playwright install --with-deps chromium > "$work/playwright.log" 2>&1 || { tail -n 20 "$work/playwright.log"; exit 1; }
ADMIN_TOKEN="$admin" READER_TOKEN="$reader" WEB_URL="$web" PLAYWRIGHT_OUTPUT="$work/results" npx playwright test --config screens.config.ts \
  || { grep -E "warn|fail|Exception" "$work/host.log" | tail -n 20; exit 1; }
echo "The generated screens work in a browser."
