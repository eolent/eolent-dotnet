#!/usr/bin/env bash
# Proves the web project of an application (docs/plans/entity-add-ui.md, GL1): an application is generated with `eolent new --web`, its host describes its API with --openapi, `eolent web sync` types the
# client from that description, and the web project type-checks, passes its tests and builds against the kit packages.
# The kit (@eolent/*) is not on npm yet (GL3), so the packages are the tarballs that `pnpm check:packages` of eolent-react writes (artifacts/*.tgz).
# With --browser it goes on (GL1d): the application runs against a PostgreSQL and the reference identity provider, and a browser (Playwright) signs in, creates a record and checks a read-only user (build/web-browser).
# With CHECK_AUTH=own the application is generated with `eolent new --auth own --web`: a host with its own tokens and a web project that signs in with a password form (no identity screens; no --browser).
# Usage: [CHECK_AUTH=own] build/check-web-template.sh <folder with the kit tarballs> [--browser]   (run from the repository root; it builds Release first; needs node 22 or later, npm and network for the other npm packages;
#        --browser also needs Docker and a reference identity provider that is up and bootstrapped: deploy/reference-idp/up.sh, bootstrap.sh)
set -euo pipefail
"$(dirname "$0")/build-release.sh"

root="$(pwd)"
tarballs="$(cd "${1:?usage: build/check-web-template.sh <folder with the kit tarballs> [--browser]}" && pwd)"
browser=no
[ -z "${2:-}" ] || [ "${2:-}" = "--browser" ] || { echo "Unknown argument: ${2}. Usage: build/check-web-template.sh <folder with the kit tarballs> [--browser]" >&2; exit 2; }
[ "${2:-}" != "--browser" ] || browser=yes
[ $# -le 2 ] || { echo "Too many arguments. Usage: build/check-web-template.sh <folder with the kit tarballs> [--browser]" >&2; exit 2; }
auth="${CHECK_AUTH:-oidc}"
[[ "$auth" == oidc || "$auth" == own ]] || { echo "CHECK_AUTH is oidc or own." >&2; exit 2; }
[[ "$auth" == oidc || "$browser" == no ]] || { echo "--browser signs in at the reference identity provider: CHECK_AUTH=own has none." >&2; exit 2; }
# The web commands run @eolent/web (docs/plans/web-delegation.md): the one packed with the kit, unless the caller names another.
export EOLENT_WEB_PACKAGE="${EOLENT_WEB_PACKAGE:-$(ls "$tarballs"/eolent-web-*.tgz 2>/dev/null | head -n 1)}"
[ -n "$EOLENT_WEB_PACKAGE" ] || { echo "No eolent-web-*.tgz in $tarballs: pack eolent-react with pnpm check:packages (it writes @eolent/web too)."; exit 1; }
work="$(mktemp -d)"
# The template engine keeps what `dotnet new install` adds under the CLI home: a home of its own leaves the templates installed on this machine alone, and goes away with $work.
export DOTNET_CLI_HOME="$work/home" DOTNET_GENERATE_ASPNET_CERTIFICATE=false
# A process that is still shutting down can write into the folder while it is removed ("Directory not empty"): that must not fail a check whose steps all passed.
trap 'rm -rf "$work" || { sleep 2; rm -rf "$work" || true; }' EXIT
feed="$work/feed"; mkdir -p "$feed"
export NUGET_PACKAGES="$work/packages"

version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -n 1)
for template in eolent-app; do
  default=$(sed -n 's/.*"defaultValue": "\([^"]*\)".*/\1/p' "templates/$template/.template.config/template.json" | head -n 1)
  [[ "$default" == "$version" ]] || { echo "The Eolent version in the $template template ($default) is not the version of the repository ($version): update it."; exit 1; }
done

dotnet pack Eolent.sln -c Release -o "$feed" --no-build >/dev/null 2>&1
dotnet new install "$root/templates/eolent-app" "$root/templates/eolent-module" >/dev/null
cd "$work"
dotnet tool install Eolent.Cli --tool-path "$work/tools" --add-source "$feed" --version "$version" >/dev/null
eolent="$work/tools/eolent"

echo "1. Generate an application with a web project (eolent new --web)."
"$eolent" new Tickets --tenancy multi $([[ "$auth" == own ]] && echo "--auth own") --web >/dev/null
cd Tickets
test -f web/package.json && test -f web/src/modules/index.ts || { echo "The web project was not created."; exit 1; }
grep -q '"name": "tickets-web"' web/package.json || { echo "The package name of the web project is not tickets-web."; exit 1; }
grep -q "<title>Tickets</title>" web/index.html || { echo "The title of the web project is not the application name."; exit 1; }
again=$("$eolent" web add --json) || { echo "The second web add failed: $again"; exit 1; }
echo "$again" | grep -q '"status": "skipped"' || { echo "The second web add did not say it was already there."; exit 1; }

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
echo "2. A module and six entities, with their screens (module add --lookup --ui, entity add --ui, with and without --delete, --no-create and --no-update), and the host that describes its API (--openapi)."
# The S2 module (plan of the Kotlin-run fixes): a lookup with starting rows (Priority, the module's first entity), a ticket with a status of fixed values and a required reference to the lookup, a comment with a required
# reference to the ticket (the ticket's page gets the section of its comments), and the entities without some operations.
"$eolent" module add Tracker --entity Priority --plural Priorities --lookup --row Low --row Normal --row 'Urgent=Very urgent' --ui > "$work/step.log" 2>&1 || { cat "$work/step.log"; exit 1; }
"$eolent" entity add Ticket --plural Tickets --module Tracker --field name:string:required --field 'status:string:required:20:values=Open|InProgress|Closed:default=Open' --field priorityId:guid:required:ref=Priority --ui > "$work/step.log" 2>&1 || { cat "$work/step.log"; exit 1; }
"$eolent" entity add Comment --module Tracker --field qty:int --field text:string:required --field ticketId:guid:required:ref=Ticket --field ticketNote:string:200:group=Details --field price:decimal:precision=18,2:group=Details --field done:bool --field due:date --field at:datetime --field email:string:required --ui --delete --delete-permission Moderate > "$work/step.log" 2>&1 || { cat "$work/step.log"; exit 1; }
"$eolent" entity add Note --module Tracker --field text:string:required --field body:text:group=Details --field done:bool --ui --no-create > "$work/step.log" 2>&1 || { cat "$work/step.log"; exit 1; }
"$eolent" entity add Entry --plural Entries --module Tracker --field text:string:required --ui --no-update --delete > "$work/step.log" 2>&1 || { cat "$work/step.log"; exit 1; }
"$eolent" entity add Label --module Tracker --field name:string:required --ui --no-create --no-update --delete > "$work/step.log" 2>&1 || { cat "$work/step.log"; exit 1; }
for file in index.ts priority.tsx ticket.tsx ticket.messages.ts ticket.test.tsx comment.tsx comment.messages.ts comment.test.tsx ticket-picker.tsx; do
  test -f "web/src/modules/tracker/$file" || { echo "web/src/modules/tracker/$file was not generated."; exit 1; }
done
grep -q '"lookup": true' src/Tickets.Tracker/entities/Priority.json || { echo "The definition of Priority does not say it is a lookup."; exit 1; }
grep -q '"values": \[' src/Tickets.Tracker/entities/Ticket.json || { echo "The definition of Ticket has no values for its status."; exit 1; }
grep -q 'services.AddEolentTenantSeed<PrioritySeed>();' src/Tickets.Tracker/Tickets.Tracker.Api/TrackerModule.cs || { echo "The starting rows of Priority are not registered."; exit 1; }
grep -q "trackerModule()" web/src/modules/index.ts || { echo "The Tracker module was not registered in web/src/modules/index.ts."; exit 1; }
again=$("$eolent" entity add Comment --module Tracker --field qty:int --field text:string:required --field ticketId:guid:required:ref=Ticket --field ticketNote:string:200:group=Details --field price:decimal:precision=18,2:group=Details --field done:bool --field due:date --field at:datetime --field email:string:required --ui --delete --delete-permission Moderate --json) || { echo "The second entity add failed: $again"; exit 1; }
echo "$again" | python3 -c 'import json,sys; steps=json.load(sys.stdin)["steps"]; changed=[s["target"] for s in steps if s["action"] in ("create","edit") and s["status"]=="done"]; sys.exit("The second entity add changed: "+", ".join(changed)) if changed else None'
dotnet restore src/Tickets.Host >/dev/null
dotnet build src/Tickets.Host --no-restore -c Release > "$work/host-build.log" 2>&1 || { grep -E "error" "$work/host-build.log" | sort -u | head -20; echo "The host does not build."; exit 1; }
# The module's own tests: its rules, its store, and the API tests of every entity (another tenant cannot read or change a row, a person without the permission is refused, a reference to another tenant's row is refused,
# the lookup's starting rows and its order).
dotnet test tests/Tickets.Tracker.Tests -c Release > "$work/module-tests.log" 2>&1 || { grep -E "error|\[FAIL\]|Assert|Expected:|Actual:" "$work/module-tests.log" | head -60; echo "The module's tests fail."; exit 1; }
grep -E "Passed!" "$work/module-tests.log"

# The template engine's conditions are lines of the source (//#if, #if, <!--#if-->): none may be left in what it generated, whichever file type's rules missed one.
! grep -rIlE --exclude-dir=node_modules -e '^[[:space:]]*//#(if|else|endif)' -e '^#(if|else|endif)([[:space:](]|$)' -e '<!--#' web | grep . >&2 || { echo "The generated web project has a template condition left in the files above."; exit 1; }

echo "3. Install the web project's dependencies, the kit from the tarballs."
cd web
# Every @eolent package the generated project depends on comes from the tarballs (a new screen package of the kit is covered without a change here); one without a tarball stops the check.
for package in $(jq -r '.dependencies | keys[] | select(startswith("@eolent/")) | sub("^@eolent/"; "")' package.json); do
  file="$(ls "$tarballs"/eolent-"$package"-*.tgz 2>/dev/null | head -n 1 || true)"
  [[ -n "$file" ]] || { echo "The web project depends on @eolent/$package, and there is no tarball of it in $tarballs."; exit 1; }
  npm pkg set "dependencies.@eolent/$package=file:$file" >/dev/null
done
npm install --no-audit --no-fund 2>&1 | tail -3
cd ..

echo "4. eolent web sync: the host writes web/openapi/v1.json and the typed client is generated."
"$eolent" web sync --json > "$work/sync.json" || { cat "$work/sync.json"; exit 1; }
test -s web/openapi/v1.json && test -s web/src/generated/schema.d.ts && test -s web/src/generated/filterable.ts || { echo "web sync did not write the description and the generated files."; exit 1; }
# A host with its own tokens has no identity module: its first module serves the access endpoint (app.MapEolentAccess), which this application does not have yet.
[[ "$auth" == own ]] || grep -q '"/api/v1/me/access"' web/openapi/v1.json || { echo "The description does not hold /api/v1/me/access."; exit 1; }
# The screens of the platform modules (@eolent/identity, @eolent/tenants, @eolent/audit, and the jobs, settings and webhooks screens once the kit has them) are typed with the kit's own description of the platform
# operations: this host's must be the same, byte for byte once it is sorted (the paths, methods, operation ids, parameters with their names, the request and response schemas, which the description writes inline, the
# permission annotations, and the one shared schema the operations refer to: the error format, components.schemas.Problem). A host that drifted from the kit, or a kit that drifted from the host, fails here and not in a
# browser. Which platform modules are compared comes from the kit: a path's first segment after /api/v1/ names its module's resource, so the host's paths are taken for the segments the kit describes, and the kit's
# are cut to the segments the host has (a host without the jobs or webhooks module has none of their paths, and the kit's screens for them stay hidden: their permissions do not exist). The identity, tenants and audit
# operations are required (at least 10 paths with an identity module, 4 without), so a host that lost them still fails.
kit="$(ls "$tarballs"/eolent-api-client-*.tgz | head -n 1)"
tar -xzOf "$kit" package/openapi/platform.v1.json > "$work/kit-description.json" || { echo "The api-client package has no openapi/platform.v1.json."; exit 1; }
segment='(.key | (capture("^/api/v1/(?<s>[^/]+)")? // {s: null}).s)'
jq -c "[.paths | to_entries[] | $segment] | unique" "$work/kit-description.json" > "$work/kit-segments.json"
jq -S --slurpfile segments "$work/kit-segments.json" "{paths: (.paths | with_entries(select($segment as \$s | \$segments[0] | index(\$s)))), problem: .components.schemas.Problem}" web/openapi/v1.json > "$work/host-platform.json"
core='^/api/v1/(users|roles|permissions|tenants|audit-logs)(/|$)'
# The kit's identity, tenants and audit operations are always compared (a host that lost one fails the diff), except for a host with its own tokens, which has no identity module: there they are cut to the exact paths
# the host has, as before (the identity module's /tenants/{tenantId}/administrators sits under the tenants segment). The other modules are compared where the host has their first segment.
keep_core=true; [[ "$auth" == own ]] && keep_core=false
jq -S --slurpfile host "$work/host-platform.json" --arg core "$core" --argjson keepCore "$keep_core" '($host[0].paths | keys) as $hostPaths | ([$hostPaths[] | (capture("^/api/v1/(?<s>[^/]+)")? // {s: null}).s]) as $hostSegments | {paths: (.paths | with_entries(select(.key as $k | if ($k | test($core)) then ($keepCore or ($hostPaths | index($k)) != null) else ((.key | (capture("^/api/v1/(?<s>[^/]+)")? // {s: null}).s) as $s | $hostSegments | index($s)) != null end))), problem: .components.schemas.Problem}' "$work/kit-description.json" > "$work/kit-platform.json"
if [[ "$auth" == own ]]; then
  # No identity module: its operations must not be described.
  test "$(jq --arg core "$core" '[.paths | keys[] | select(test($core))] | length' "$work/host-platform.json")" -ge 4 || { echo "The host's description holds fewer platform operations than expected."; exit 1; }
  ! jq -e '.paths | keys[] | select(test("^/api/v1/(users|roles|permissions)"))' "$work/host-platform.json" >/dev/null || { echo "A host with its own tokens describes the identity module's operations."; exit 1; }
else
  test "$(jq --arg core "$core" '[.paths | keys[] | select(test($core))] | length' "$work/host-platform.json")" -ge 10 || { echo "The host's description holds fewer platform operations than expected."; exit 1; }
fi
# The operations on build/platform-pending.txt (docs/plans/coupled-pr-ci.md of the hub, section 4.4) are left out on both sides: a description change that the kit has not got yet is green here, and the release gate
# (build/check-platform-pending.sh) refuses to pack while the list holds anything. A path left without an operation goes with them.
pending="$(grep -vE '^[[:space:]]*(#.*)?$' "$root/build/platform-pending.txt" | tr -d ' \t\r' || true)"
if [[ -n "$pending" ]]; then
  ! grep -qvE '^[A-Za-z0-9_.-]+$' <<< "$pending" || { echo "build/platform-pending.txt holds one operation id per line, letters, digits, _, . and - only."; exit 1; }
  echo "Not compared (build/platform-pending.txt): $(tr '\n' ' ' <<< "$pending")"
  pending_json="$(jq -R . <<< "$pending" | jq -s .)"
  leave_out='.paths |= (with_entries(.value |= with_entries(select(((.value | objects | .operationId) // "") as $id | ($pending | index($id)) == null))) | with_entries(select((.value | keys | map(select(. != "parameters" and . != "summary" and . != "description" and . != "servers")) | length) > 0)))'
  for side in kit host; do
    jq -S --argjson pending "$pending_json" "$leave_out" "$work/$side-platform.json" > "$work/$side-platform.pending.json"
    mv "$work/$side-platform.pending.json" "$work/$side-platform.json"
  done
fi
diff -u "$work/kit-platform.json" "$work/host-platform.json" > "$work/platform.diff" || { head -n 40 "$work/platform.diff"; echo "The platform operations of the host are not the ones the kit's screens were written for (the diff above: - the kit, + the host)."; exit 1; }

echo "5. The web project type-checks, passes its tests and builds."
cd web
npm run typecheck
# no colour codes in the output: on a CI runner vitest colours it and the count below would not be found
NO_COLOR=1 FORCE_COLOR=0 npm test 2>&1 | tee "$work/web-test.txt" | tail -8
# the sign-in of the own variant has five tests of its own
expected=40; [[ "$auth" == own ]] && expected=45
# a kit whose generated detail is a RecordSection writes six more: the open record as text without Edit for each of the four entities with an update, and the name of the referred record in the open ticket and the open comment
grep -rq "<RecordSection<" src/modules --include='*.tsx' && expected=$((expected + 6))
# a kit whose generated screens handle a soft delete (Undo, the Deleted view, Restore and Purge, the notice of a deleted record) writes twelve more, for the entities that `entity add --delete` now writes with a delete that keeps the row
grep -rq "useSoftDeleteAccess" src/modules --include='*.tsx' && expected=$((expected + 12))
# a kit whose generated list has a search box (a definition that says "search") writes one more for each entity: what is typed goes to the list as q
expected=$((expected + $( (grep -rl "searches the list for what is typed" src/modules --include='*.test.tsx' || true) | wc -l )))
# a kit that writes _Import from Excel_ writes three more for each entity with a create: Priority, Ticket, Comment and Entry
imports=$(find src/modules -name '*.import.tsx' | wc -l)
[[ $imports -eq 0 || $imports -eq 4 ]] || { echo "Screens to import are written for $imports entities instead of the four with a create."; exit 1; }
expected=$((expected + 3 * imports))
sed $'s/\x1b\\[[0-9;]*m//g' "$work/web-test.txt" | grep -qE "Tests +$expected passed" || { echo "Expected $expected passing tests (the five tests of the modules of the application, among them the platform screens, and the generated tests of six entities: the Priority lookup; two with every operation, the second with the two tests of the remove action; one without a create, one without an update, one with only a read and a remove; and the three tests of the section of the comments on the ticket's page and the two each of a reference's name in the tickets' and the comments' lists (a link, or the id for a person who cannot read the referred entity), which @eolent/web writes from definitions of version 2)."; exit 1; }
npm run build 2>&1 | tail -4
echo "The web project works."

if [ "$browser" = yes ]; then
  cd "$root"
  echo "6. The browser proof: sign in at the reference identity provider, create a ticket, create a comment through the ticket picker, a read-only user has no create button."
  build/web-browser/run.sh "$work/Tickets"
fi
