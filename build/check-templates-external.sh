#!/usr/bin/env bash
# Proves the templates for an application of your own (plan item P0): the packages are packed into a local feed, an application is generated with eolent-app (single, the default), a module is added with
# eolent-module --external true, and the whole solution restores from the feed, builds with warnings as errors, passes its tests (the module's and the architecture tests) and its host
# starts far enough to check the manifest operations against the endpoints. Then every combination of --tenancy single|multi and --auth oidc|own is generated, built and started far enough to describe its API,
# and the former name eolent-saas is checked to give the multi application.
# Usage: build/check-templates-external.sh   (run from the repository root; it builds Release first)
set -euo pipefail
"$(dirname "$0")/build-release.sh"

root="$(pwd)"
work="$(mktemp -d)"
# The template engine keeps what `dotnet new install` adds under the CLI home: a home of its own leaves the templates installed on this machine alone, and goes away with $work.
export DOTNET_CLI_HOME="$work/home" DOTNET_GENERATE_ASPNET_CERTIFICATE=false
# A process that is still shutting down can write into the folder while it is removed ("Directory not empty"): that must not fail a check whose steps all passed.
trap 'rm -rf "$work" || { sleep 2; rm -rf "$work" || true; }' EXIT
feed="$work/feed"
mkdir -p "$feed"
# A cache of its own: the packages of this run have the same version as an earlier run, and the global cache would hand out the old ones.
export NUGET_PACKAGES="$work/packages"

version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -n 1)
default=$(sed -n 's/.*"defaultValue": "\([^"]*\)".*/\1/p' templates/eolent-app/.template.config/template.json | head -n 1)
[[ "$version" == "$default" ]] || { echo "The Eolent version in the eolent-app template ($default) is not the version of the repository ($version): update it."; exit 1; }

dotnet pack Eolent.sln -c Release -o "$feed" --no-build >/dev/null
# From the packed package, as a person installs it from nuget.org (not from the template folders: the first alpha packed files with no extension, Dockerfile and Caddyfile, as folders and this check did not see it).
dotnet new install "$feed/Eolent.Templates.$version.nupkg" >/dev/null

cd "$work"
echo "1. Generate an application and a module with the eolent command line (installed from the feed)."
dotnet tool install Eolent.Cli --tool-path "$work/tools" --add-source "$feed" --version "$version" >/dev/null
eolent="$work/tools/eolent"
"$eolent" new Acme --dry-run --json | grep -q '"dryRun": true' || { echo "The dry run did not report itself."; exit 1; }
test ! -e Acme || { echo "The dry run created the application."; exit 1; }
"$eolent" new Acme >/dev/null
# The files that have no extension are files (they were folders in the first alpha package).
for f in Dockerfile .dockerignore; do test -f "Acme/$f" || { echo "Acme/$f is not a file: the template package puts it somewhere else."; exit 1; }; done
# --here makes the same application in the current folder (hidden files such as .git may be there already) and refuses a folder that holds anything else.
mkdir here-app && mkdir here-app/.git
(cd here-app && "$eolent" new Acme --here >/dev/null)
diff <(cd Acme && find . -type f | sort) <(cd here-app && find . -type f -not -path './.git/*' | sort) || { echo "eolent new --here wrote other files than the subfolder form."; exit 1; }
mkdir not-empty && touch not-empty/notes.txt
if (cd not-empty && "$eolent" new Acme --here --json) > not-empty.out; then echo "eolent new --here accepted a folder that is not empty."; exit 1; fi
grep -q 'notes.txt' not-empty.out || { echo "eolent new --here did not name the file that is in the way."; exit 1; }
# A hidden file that the template also writes is never overwritten: the command fails and the file stays as it was.
mkdir clash && echo mine > clash/.gitignore
if (cd clash && "$eolent" new Acme --here >/dev/null 2>&1); then echo "eolent new --here overwrote or accepted an existing .gitignore."; exit 1; fi
[[ "$(cat clash/.gitignore)" == "mine" ]] || { echo "eolent new --here changed an existing .gitignore."; exit 1; }
# A repository that already has a README, a licence and a security policy: they are never changed, the application's own README.md is left out, and everything else is as in the subfolder form.
mkdir repo && mkdir repo/.git && echo mine > repo/README.md && echo mine > repo/LICENSE && echo mine > repo/SECURITY.md
(cd repo && "$eolent" new Acme --here --json) > repo.out || { echo "eolent new --here refused a folder that has only a README, a LICENSE and a SECURITY.md."; exit 1; }
for f in README.md LICENSE SECURITY.md; do [[ "$(cat "repo/$f")" == "mine" ]] || { echo "eolent new --here changed the existing $f."; exit 1; }; done
grep -q '"action": "keep"' repo.out || { echo "eolent new --here did not report the README.md it kept."; exit 1; }
diff <(cd Acme && find . -type f -not -name README.md | sort) <(cd repo && find . -type f -not -path './.git/*' -not -name README.md -not -name LICENSE -not -name SECURITY.md | sort) || { echo "eolent new --here in a repository wrote other files than the subfolder form."; exit 1; }
# A file that the template writes, other than README.md, still stops the command and is left as it was (a LICENSE next to it does not change that).
mkdir repo-clash && echo mine > repo-clash/LICENSE && echo mine > repo-clash/.editorconfig
if (cd repo-clash && "$eolent" new Acme --here >/dev/null 2>&1); then echo "eolent new --here overwrote or accepted an existing .editorconfig."; exit 1; fi
[[ "$(cat repo-clash/.editorconfig)" == "mine" && ! -e repo-clash/Acme.slnx ]] || { echo "eolent new --here changed a folder that it refused."; exit 1; }
rm -rf here-app not-empty not-empty.out clash repo repo.out repo-clash
cd Acme
# The feed is named before the first module: module add may restore, and the released packages have the same version as the ones packed here.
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
"$eolent" module add Billing --entity Invoice --plural Invoices >/dev/null
again=$("$eolent" module add Billing --entity Invoice --plural Invoices --json) || { echo "The second module add failed: $again"; exit 1; }
if echo "$again" | grep -q '"status": "done"'; then echo "The second module add changed something."; exit 1; fi
# A module whose first entity has fields of its own (the template alone gives it the one field name): the same command line as `entity add`, written over the template's files.
"$eolent" module add Orders --entity Order --plural Orders --field number:string:required:20 --field total:decimal:required:precision=12,2 --field paid:bool --field placedOn:date >/dev/null
grep -q 'public decimal Total' src/Acme.Orders/Acme.Orders.Domain/Order.cs || { echo "The first entity of Orders has no fields of its own."; exit 1; }
again=$("$eolent" module add Orders --entity Order --plural Orders --field number:string:required:20 --field total:decimal:required:precision=12,2 --field paid:bool --field placedOn:date --json) || { echo "The second module add with fields failed: $again"; exit 1; }
if echo "$again" | grep -q '"status": "done"'; then echo "The second module add with fields changed something."; exit 1; fi
echo "$again" | grep -q '"next"' || { echo "module add says nothing about what follows."; exit 1; }
for project in Acme.Billing Acme.Orders Acme.Billing.Domain Acme.Billing.Contracts Acme.Billing.Application Acme.Billing.Infrastructure Acme.Billing.Api Acme.Billing.Tests; do
  grep -q "$project.csproj" Acme.slnx || { echo "$project is not in Acme.slnx"; exit 1; }
done

# A typed client of an outside service with an API key (docs/integrations.md): its files, registration, settings, the Eolent.Kernel.Http reference and a test; it is built and tested with the rest below.
"$eolent" client add Orders Cnb --base-address https://api.cnb.example.com/v1/ --auth key --header X-Cnb-Key >/dev/null || { echo "eolent client add failed."; exit 1; }
again=$("$eolent" client add Orders Cnb --base-address https://api.cnb.example.com/v1/ --auth key --header X-Cnb-Key --json) || { echo "The second client add failed: $again"; exit 1; }
if echo "$again" | grep -q '"status": "done"'; then echo "The second client add changed something."; exit 1; fi
test -f tests/Acme.Orders.Tests/CnbClientTests.cs || { echo "client add wrote no test."; exit 1; }
# A client whose key the kernel sends as Authorization: Bearer (hub plan docs/plans/outgoing-client-auth.md): the registration carries the option and the client's code never touches the key.
"$eolent" client add Orders Octo --base-address https://api.example.com/octo/ --auth bearer >/dev/null || { echo "eolent client add --auth bearer failed."; exit 1; }
grep -q 'o.Authentication = OutgoingAuthentication.Bearer(OctoClient.ApiKeySetting);' src/Acme.Orders/Acme.Orders.Api/OrdersModule.cs || { echo "The bearer client's registration has no Authentication option."; exit 1; }
if grep -q 'request.Headers' src/Acme.Orders/Acme.Orders.Infrastructure/OctoClient.cs; then echo "The bearer client sets a header itself."; exit 1; fi

echo "2. The module is wired into the host (by eolent module add)."
grep -qE '^[[:space:]]*modules\.AddModule\(new BillingModule\(\)\);' src/Acme.Host/Program.cs || { echo "The host was not wired."; exit 1; }
grep -qE '^[[:space:]]*app\.MapEolentBilling\(\);' src/Acme.Host/Program.cs || { echo "The endpoints were not mapped."; exit 1; }
grep -q 'ProjectReference Include="..\\Acme.Billing' src/Acme.Host/Acme.Host.csproj || { echo "The host project does not reference the module."; exit 1; }

echo "2b. The module follows the namespace layout the kernel derives its root from (audit and the model check match entities by it: Acme.Billing.Api holds the module class, Acme.Billing.Domain the entities)."
grep -qE '^namespace Acme\.Billing\.Api;' src/Acme.Billing/Acme.Billing.Api/BillingModule.cs || { echo "The module class is not in the namespace Acme.Billing.Api."; exit 1; }
grep -qE '^namespace Acme\.Billing\.Domain;' src/Acme.Billing/Acme.Billing.Domain/Invoice.cs || { echo "The entity is not in the namespace Acme.Billing.Domain."; exit 1; }

echo "3. Restore from the feed, build with warnings as errors, test."
dotnet restore Acme.slnx >/dev/null
dotnet build Acme.slnx --no-restore -c Release 2>&1 | grep -E "error|warn|Build succeeded" | sort -u | head -20
# What the template writes follows the application's .editorconfig (step 9 checks a fresh application with nothing sorted or fixed first), but the files of a module and a client that the generators add put `using Eolent.*` before
# the application's own namespaces, which is the alphabetical order only for a name that sorts after Eolent (Acme does not): eolent-dotnet#290. So the usings are sorted first (a style run with only the layout rule sorts them;
# `dotnet format whitespace` reports their order but does not fix it), then nothing may change.
dotnet format style Acme.slnx --no-restore --diagnostics IDE0055 >/dev/null || { echo "Sorting the usings of the generated application failed (dotnet format style --diagnostics IDE0055)."; exit 1; }
dotnet format whitespace Acme.slnx --verify-no-changes || { echo "The generated application is not laid out by its own .editorconfig (run dotnet format on it to see the differences)."; exit 1; }
dotnet format style Acme.slnx --no-restore --verify-no-changes || { echo "The generated application breaks a code-style rule of its own .editorconfig (run dotnet format style on it to see where)."; exit 1; }
# One test project at a time (-m:1): in parallel, the summary lines of two projects can interleave and lose an assembly name, and the checks below read those names.
tests=$(dotnet test Acme.slnx --no-build -c Release -m:1 2>&1) || { echo "$tests"; exit 1; }
echo "$tests" | grep -E "Passed!|Failed"
echo "$tests" | grep -qE "Passed!.* Passed: +19,.*Acme.Billing.Tests" || { echo "Expected 19 module tests (the first entity is written by the generator, which adds the tests of the list search, of its paging and of filter[id], the test that the loading operation is refused outside a load, and the two API tests: another tenant cannot read or change a row, a person without the permission is refused)."; exit 1; }
echo "$tests" | grep -qE "Passed!.*Acme.Orders.Tests" || { echo "The module with fields did not pass its tests."; exit 1; }
echo "$tests" | grep -qE "Passed!.* Passed: +6,.*Acme.Architecture.Tests" || { echo "Expected 6 architecture tests."; exit 1; }

echo "4. The module's lock files exist (a developer commits them)."
test -f src/Acme.Billing/Acme.Billing.Domain/packages.lock.json || { echo "no lock file"; exit 1; }

echo "5. The host checks the manifest operations against the endpoints."
dotnet run --project src/Acme.Host -c Release --no-build -- --manifests=check 2>&1 | tail -3

echo "5b. A first entity with an import: module add leaves a manifest that the host's check and the module's test accept."
"$eolent" module add Stock --entity Item --import > stock.log 2>&1 || { cat stock.log; echo "module add --import failed."; exit 1; }
rm stock.log
grep -q '"stockItemsImport"' src/Acme.Stock/Acme.Stock.Api/module.json || { echo "The manifest does not list the import's operation."; exit 1; }
dotnet test tests/Acme.Stock.Tests -c Release --filter 'Category!=Database' >/dev/null || { echo "The tests of the module with an import failed."; exit 1; }
dotnet build src/Acme.Host -c Release >/dev/null || { echo "The host with the module with an import did not build."; exit 1; }
dotnet run --project src/Acme.Host -c Release --no-build -- --manifests=check >/dev/null || { echo "The manifests do not match the endpoints after module add --import."; exit 1; }

echo "6. The development-time MCP server of the packaged tool answers over stdio, and the template registers it."
test -f .mcp.json && grep -q '"mcp"' .mcp.json || { echo "The application has no .mcp.json for eolent mcp."; exit 1; }
python3 - "$version" <<'PY' || exit 1
import json, sys
server = json.load(open('.mcp.json'))['mcpServers']['eolent']
expected = {'type': 'stdio', 'command': 'dnx', 'args': ['Eolent.Cli@' + sys.argv[1], '--yes', 'mcp'], 'env': {'DOTNET_NUGET_SIGNATURE_VERIFICATION': 'true'}}
if server != expected:
    sys.exit('The .mcp.json of the application does not start the server with dnx at the application\'s Eolent version: ' + json.dumps(server))
PY
python3 "$root/build/mcp-smoke.py" "$eolent" "$PWD"

echo "7. eolent.json at the application's root marks the stack, the Eolent version and the name for tools such as the Claude plugin."
python3 - "$version" <<'PY2' || exit 1
import json, sys
marker = json.load(open('eolent.json'))
expected = {'stack': 'dotnet', 'eolentVersion': sys.argv[1], 'name': 'Acme', 'database': 'postgresql'}
if marker != expected:
    sys.exit('The eolent.json of the application is not ' + json.dumps(expected) + ': ' + json.dumps(marker))
PY2

echo "8. Every combination of the deployment mode and the sign-in builds, and its host describes its API (single: no tenants module, no host operations; multi: both)."
cd "$work"
# Development, because a Production host with its own tokens refuses the empty signing key of appsettings.json (the application's AGENTS.md, "Checks").
for tenancy in single multi; do
  for auth in oidc own; do
    app="Mode$([[ "$tenancy" == single ]] && echo Single || echo Multi)$([[ "$auth" == oidc ]] && echo Oidc || echo Own)"
    "$eolent" new "$app" --tenancy "$tenancy" --auth "$auth" >/dev/null
    cp Acme/nuget.config "$app/"
    # Codex reads at most 32 KiB of AGENTS.md files together (the root's and the folder's own): the root stays within 22 KiB, a module's within 8 KiB, both within 30 KiB (docs/plans/agents-md-size.md).
    # The module is measured once, on Acme's Billing: eolent-module has no --tenancy or --auth option, so its guide is the same in every combination (the plan's budget section).
    root_size=$(wc -c < "$app/AGENTS.md"); module_size=$(wc -c < Acme/src/Acme.Billing/AGENTS.md)
    echo "   AGENTS.md of the $tenancy/$auth application: $root_size bytes; with a module's ($module_size bytes): $((root_size + module_size))."
    (( root_size <= 22528 )) || { echo "The AGENTS.md of the $tenancy/$auth application is over 22 KiB: move reference parts to docs/agents/."; exit 1; }
    # The room an application has for its own rules (docs/plans/agents-md-size.md): the generated file stays 4 KiB under its limit, and its own text says so.
    (( root_size <= 18432 )) || { echo "The AGENTS.md of the $tenancy/$auth application is $root_size bytes: over 18 KiB, which leaves the application less than 4 KiB of its 22 KiB. Move reference parts to docs/agents/."; exit 1; }
    (( module_size <= 8192 )) || { echo "The AGENTS.md of a generated module is over 8 KiB."; exit 1; }
    # The generated block of a module's guide (between the eolent:generated and eolent:end markers) stays within 2 KiB: the 8 KiB of the guide count only the module's own text, and 22 + 2 + 8 stays within 32.
    block_size=$(sed -n '/<!-- eolent:generated/,/<!-- eolent:end -->/p' Acme/src/Acme.Billing/AGENTS.md | wc -c)
    (( block_size > 0 && block_size <= 2048 )) || { echo "The generated block of a module's AGENTS.md is $block_size bytes: missing, or over 2 KiB (move reference parts to the module's docs/agents/module-guide.md)."; exit 1; }
    (( root_size + module_size <= 30720 )) || { echo "The AGENTS.md of the $tenancy/$auth application and a module's are over 30 KiB together."; exit 1; }
    for doc in $(grep -oh 'docs/agents/[a-z-]*\.md' "$app/AGENTS.md" "$app/llms.txt" "$app/DEPLOYMENT.md" "$app"/docs/agents/*.md | sort -u); do
      test -f "$app/$doc" || { echo "The $tenancy/$auth application names $doc, which it does not have."; exit 1; }
    done
    # A Markdown link resolves from the folder of the file that holds it: a text moved from the root to docs/agents/ keeps links that only worked at the root. Links with a title or a space in the target are not looked at.
    python3 - "$app" <<'PY4' || { echo "The $tenancy/$auth application has a Markdown link that does not resolve."; exit 1; }
import os, re, sys
root = sys.argv[1]
files = [os.path.join(root, f) for f in ("AGENTS.md", "README.md", "DEPLOYMENT.md")]
docs = os.path.join(root, "docs", "agents")
files += [os.path.join(docs, f) for f in sorted(os.listdir(docs))]
bad = []
for path in files:
    for target in re.findall(r"\]\(([^)\s]+)\)", open(path, encoding="utf-8").read()):
        if re.match(r"^[a-z][a-z0-9+.-]*:", target) or target.startswith("#"):
            continue
        if not os.path.exists(os.path.normpath(os.path.join(os.path.dirname(path), target.split("#")[0]))):
            bad.append(os.path.relpath(path, root) + " -> " + target)
if bad:
    sys.exit("\n".join(bad))
PY4
    if grep -q '#if\|#endif' "$app/llms.txt" "$app/AGENTS.md" "$app"/docs/agents/*.md; then echo "A template condition was left in the guides of the $tenancy/$auth application."; exit 1; fi
    (cd "$app" && dotnet restore "$app.slnx" >/dev/null && dotnet build "$app.slnx" --no-restore -c Release >/dev/null) || { echo "The $tenancy/$auth application does not build."; exit 1; }
    (cd "$app" && ASPNETCORE_ENVIRONMENT=Development dotnet run --project "src/$app.Host" -c Release --no-build -- --manifests=check >/dev/null) || { echo "The manifests of the $tenancy/$auth application do not match its endpoints."; exit 1; }
    (cd "$app" && ASPNETCORE_ENVIRONMENT=Development dotnet run --project "src/$app.Host" -c Release --no-build -- --openapi="$work/$app.openapi.json" >/dev/null) || { echo "The $tenancy/$auth host did not describe its API."; exit 1; }
    python3 - "$work/$app.openapi.json" "$tenancy" "$auth" <<'PY3' || exit 1
import json, sys
paths = json.load(open(sys.argv[1]))['paths']
tenancy, auth = sys.argv[2], sys.argv[3]
tenants = any(p.startswith('/api/v1/tenants') for p in paths)
host = any(p.startswith('/api/v1/host/') for p in paths)
identity = '/api/v1/users' in paths
if tenancy == 'single' and (tenants or host):
    sys.exit(f'The single {auth} application describes tenant or host operations.')
if tenancy == 'multi' and not tenants:
    sys.exit(f'The multi {auth} application has no tenants operations.')
if identity != (auth == 'oidc'):
    sys.exit(f'The {tenancy} {auth} application has the identity module where it should not, or lacks it.')
PY3
    if [[ "$tenancy" == single ]]; then
      grep -q '"Mode": "Single"' "$app/src/$app.Host/appsettings.json" || { echo "The single $auth application does not configure the single mode."; exit 1; }
      if grep -rq 'Tenants__Bootstrap\|TENANT_BOOTSTRAP\|HOST_OPERATOR\|tenants_tenants' "$app/deploy"; then echo "The deployment kit of the single $auth application speaks of tenants or host operators."; exit 1; fi
    fi
  done
done
# Two applications get different built-in tenants: the id is generated, never a value every application shares.
[[ "$(grep -h BuiltInTenantId ModeSingleOidc/src/*/appsettings.json)" != "$(grep -h BuiltInTenantId ModeSingleOwn/src/*/appsettings.json)" ]] || { echo "Two single applications got the same built-in tenant id."; exit 1; }
# The former name is the multi application under another name, kept for one release.
mkdir former && (cd former && dotnet new eolent-saas -n ModeMultiOidc >/dev/null)
diff -r ModeMultiOidc former/ModeMultiOidc -x bin -x obj -x nuget.config -x 'packages.lock.json' >/dev/null || { echo "dotnet new eolent-saas does not give the multi application of eolent-app."; exit 1; }

echo "9. A freshly generated application passes every check its own AGENTS.md lists (issue 286): the commands are read from the generated file, so the guide and this check cannot drift apart."
# Single and multi, with and without the web project. The names sort after Eolent (Zeta) and before it (Acme above), because the order of usings that dotnet format wants depends on the name.
web_ok=yes
if [[ -z "${EOLENT_WEB_PACKAGE:-}" ]]; then
  if ! command -v npm >/dev/null || ! npm view "@eolent/web@$version" version >/dev/null 2>&1; then
    # A local run without network may skip the variants; CI may not, or the guard would pass without the variants it is for.
    [[ -z "${CI:-}" ]] || { echo "@eolent/web@$version is not on npm (and EOLENT_WEB_PACKAGE is not set), so the --web variants cannot be checked in CI."; exit 1; }
    web_ok=no
    echo "   NOTE: @eolent/web@$version is not on npm (and EOLENT_WEB_PACKAGE is not set), so the variants with --web are not checked."
  fi
fi
for variant in "single no" "single yes" "multi no" "multi yes"; do
  set -- $variant; tenancy="$1"; web="$2"
  [[ "$web" == yes && "$web_ok" == no ]] && continue
  app="Zeta$([[ "$tenancy" == single ]] && echo Single || echo Multi)$([[ "$web" == yes ]] && echo Web || echo Plain)"
  "$eolent" new "$app" --tenancy "$tenancy" $([[ "$web" == yes ]] && echo --web) >/dev/null || { echo "eolent new $app failed."; exit 1; }
  cp Acme/nuget.config "$app/"
  [[ "$web" == no ]] || test -f "$app/web/package.json" || { echo "The web project of $app was not created."; exit 1; }
  (
    cd "$app"
    dotnet restore "$app.slnx" >/dev/null || exit 1
    # The lines of the bash block under "## Checks", with the application's name as the guide writes it.
    checks=$(awk '/^## Checks/ { in_section = 1; next } in_section && /^```bash/ { in_block = 1; next } in_block && /^```/ { exit } in_block { print }' AGENTS.md)
    [[ "$(grep -c . <<<"$checks")" -ge 4 ]] || { echo "The Checks of the $app guide are not four commands: $checks"; exit 1; }
    while IFS= read -r line; do
      [[ -n "$line" ]] || continue
      echo "   $app: ${line%%#*}"
      bash -c "$line" >"$work/$app.check.out" 2>&1 || { cat "$work/$app.check.out"; echo "A check that the AGENTS.md of the $tenancy application (web: $web) lists failed: ${line%%#*}"; exit 1; }
    done <<<"$checks"
  ) || exit 1
done

echo "The templates work for an application of your own."
