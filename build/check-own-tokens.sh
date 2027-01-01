#!/usr/bin/env bash
# Proves the recipe of "A host that issues its own tokens" (docs/plans/own-token-host.md, the application guide): an application is generated with eolent-app --tenancy multi, its host is changed as the guide says
# (AddEolentOwnTokens instead of the identity provider, no identity module and no Identity settings, an IGrantStore of its own, the settings of a first tenant without an administrator, EolentDevelopmentTokens.TryRun),
# and it builds with warnings as errors, passes the manifest check, prints a development token, and a host in Production refuses a missing, a short and a development signing key.
# Not exercised here: the access endpoint (MapEolentAccess needs a module), the creation of the first tenant at startup (Tenants:Bootstrap runs with the host and needs a database; the settings are written,
# nothing reads them here) and the second tenant of the conformance suite (TenantProvisioner.EnsureAsync needs a database).
# The `template` mode proves the same for an application that `eolent new --auth own` generates: nothing is changed by hand, so the check says what the template must have (no identity provider settings anywhere, the grant store,
# the signing key and its development value, the deployment kit with TOKENS_SIGNINGKEY), then builds it and runs the same manifest, token and key checks; with Docker it also renders the compose file and shows that the kit refuses a missing key.
# Usage: build/check-own-tokens.sh [recipe|template]   (from the repository root; it builds Release first; recipe is the default)
set -euo pipefail
"$(dirname "$0")/build-release.sh"

mode="${1:-recipe}"
[[ "$mode" == recipe || "$mode" == template ]] || { echo "Unknown mode: $mode. Usage: build/check-own-tokens.sh [recipe|template]" >&2; exit 2; }

root="$(pwd)"
work="$(mktemp -d)"
# The template engine keeps what `dotnet new install` adds under the CLI home: a home of its own leaves the templates installed on this machine alone, and goes away with $work.
export DOTNET_CLI_HOME="$work/home" DOTNET_GENERATE_ASPNET_CERTIFICATE=false
trap 'rm -rf "$work" || { sleep 2; rm -rf "$work" || true; }' EXIT
feed="$work/feed"
mkdir -p "$feed"
export NUGET_PACKAGES="$work/packages"
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -n 1)
dotnet pack Eolent.sln -c Release -o "$feed" --no-build >/dev/null
dotnet new install "$root/templates/eolent-app" >/dev/null
cd "$work"
dotnet tool install Eolent.Cli --tool-path "$work/tools" --add-source "$feed" --version "$version" >/dev/null
if [[ "$mode" == template ]]; then "$work/tools/eolent" new Acme --tenancy multi --auth own >/dev/null; else "$work/tools/eolent" new Acme --tenancy multi >/dev/null; fi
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

if [[ "$mode" == template ]]; then
echo "1. The generated host has what the guide says, and nothing of an identity provider."
for needed in "AddEolentOwnTokens(" "OwnGrantStore" "EolentDevelopmentTokens.TryRun"; do grep -q "$needed" src/Acme.Host/Program.cs || { echo "Program.cs has no $needed."; exit 1; }; done
test -f src/Acme.Host/OwnGrantStore.cs || { echo "OwnGrantStore.cs was not generated."; exit 1; }
for gone in "IdentityModule" "MapEolentIdentity" "JwtBearerDefaults" "AddJwtBearer" "Authentication:Authority" "#if" "#else" "#endif"; do ! grep -q -- "$gone" src/Acme.Host/Program.cs || { echo "Program.cs still has $gone."; exit 1; }; done
! grep -q "Eolent.Identity\|JwtBearer" src/Acme.Host/Acme.Host.csproj || { echo "The host project still references the identity module or the JwtBearer package."; exit 1; }
python3 - <<'PY'
import json

for name in ("appsettings.json", "appsettings.Development.json"):
    settings = json.load(open("src/Acme.Host/" + name))
    assert "Authentication" not in settings and "Identity" not in settings, name + " has identity provider settings"
    assert "Tokens" in settings and "SigningKey" in settings["Tokens"], name + " has no Tokens:SigningKey"
base = json.load(open("src/Acme.Host/appsettings.json"))
assert base["Tokens"]["SigningKey"] == "", "appsettings.json must not carry a key"
assert base["Tenants"]["Bootstrap"]["RequireAdministrator"] is False, "nobody is invited without an identity module"
assert json.load(open("src/Acme.Host/appsettings.Development.json"))["Tokens"]["SigningKey"].startswith("development-only-")
PY
for file in deploy/compose.yaml deploy/.env.example DEPLOYMENT.md AGENTS.md README.md; do
  ! grep -q "AUTHENTICATION_AUTHORITY\|AUTHENTICATION_AUDIENCE\|WEB_CLIENT_ID\|WEB_SCOPE\|Authentication__\|HOST_OPERATOR" "$file" || { echo "$file still asks for an identity provider's settings."; exit 1; }
  ! grep -q "#if\|<!--#" "$file" || { echo "$file still has a template condition."; exit 1; }
done
grep -q "TOKENS_SIGNINGKEY" deploy/compose.yaml && grep -q "TOKENS_SIGNINGKEY" deploy/.env.example && test -f deploy/Caddyfile || { echo "The deployment kit has no TOKENS_SIGNINGKEY or no Caddyfile."; exit 1; }
else
echo "1. Change the host as the guide says."
python3 - <<'PY'
import json

path = "src/Acme.Host/Program.cs"
text = open(path).read()


def swap(old, new):
    """Every edit says what it expects to find: a template that changed shape fails here instead of passing with the identity module still in."""
    global text
    assert old in text, "the template no longer has: " + old.strip()[:80]
    text = text.replace(old, new, 1)


# no external identity provider, no identity module
swap("using Eolent.Identity.Api;\n", "")
swap("using Microsoft.AspNetCore.Authentication.JwtBearer;\n", "")
swap("    modules.AddModule(new IdentityModule());\n", "")
swap("app.MapEolentIdentity();\n", "")
start = text.index("builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)")
end = text.index("});\n", start) + len("});\n")
text = text[:start] + "// The host issues and checks its own tokens (Tokens:SigningKey); the grants come from the application's own store.\nbuilder.AddEolentOwnTokens(options => options.Issuer = \"Acme\");\nbuilder.Services.AddSingleton<IGrantStore, OwnGrantStore>();\n" + text[end:]
# the check that the identity provider's settings are there goes
start = text.index("// A host that cannot validate tokens")
end = text.index("}\n", text.index("throw new InvalidOperationException(\"Set Authentication:Authority")) + 2
text = text[:start] + text[end:]
# the development token command, after Build and before anything runs
swap("var app = builder.Build();\n", "var app = builder.Build();\n\nif (EolentDevelopmentTokens.TryRun(args, app.Services, app.Environment, out var tokenExitCode))\n{\n    return tokenExitCode;\n}\n")
for needed in ("AddEolentOwnTokens(", "OwnGrantStore", "EolentDevelopmentTokens.TryRun"):
    assert needed in text, needed
for gone in ("IdentityModule", "MapEolentIdentity", "JwtBearerDefaults", "AddJwtBearer", "Configuration[\"Authentication"):
    assert gone not in text, gone
open(path, "w").write(text)

open("src/Acme.Host/OwnGrantStore.cs", "w").write("""using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;

namespace Acme.Host;

/// <summary>Where the grants of the application's own accounts come from. This one grants nothing: read them from your accounts' table.</summary>
public sealed class OwnGrantStore : IGrantStore
{
    /// <inheritdoc />
    public Task<Grants> GetGrantsAsync(Guid principalId, Guid? tenantId, CancellationToken cancellationToken) => Task.FromResult(Grants.None);
}
""")

for name, key in (("appsettings.json", ""), ("appsettings.Development.json", "development-only-signing-key-of-acme-do-not-use-elsewhere")):
    settings_path = "src/Acme.Host/" + name
    settings = json.load(open(settings_path))
    settings.pop("Authentication", None)
    settings.pop("Identity", None)
    settings.setdefault("Tokens", {})["SigningKey"] = key
    bootstrap = settings.setdefault("Tenants", {}).setdefault("Bootstrap", {})
    bootstrap["RequireAdministrator"] = False
    bootstrap["Id"] = "aaaaaaaa-0000-4000-8000-000000000001"
    json.dump(settings, open(settings_path, "w"), indent=2)
PY
fi
devkey=$(python3 -c 'import json; print(json.load(open("src/Acme.Host/appsettings.Development.json"))["Tokens"]["SigningKey"])')

echo "2. Restore from the feed, build with warnings as errors."
dotnet restore Acme.slnx >/dev/null
dotnet build Acme.slnx --no-restore -c Release 2>&1 | grep -E "error|warn|Build succeeded" | sort -u | head -20

echo "3. The manifest check passes without an identity provider."
# in Development: a host without a key of its own does not start anywhere else, and `dotnet run` without a launch profile is Production
out=$(ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/Acme.Host -c Release --no-build -- --manifests=check 2>&1) || true
echo "$out" | grep -q "match the code" || { echo "The manifest check failed: $out" | tail -n 15; exit 1; }

echo "4. The development token."
sub=11111111-0000-4000-8000-000000000001
tenant=aaaaaaaa-0000-4000-8000-000000000001
token=$(ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/Acme.Host -c Release --no-build -- --mint-token "sub=$sub" "tenant=$tenant")
[[ "$token" =~ ^[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+$ ]] || { echo "No token: $token"; exit 1; }
payload=$(echo "$token" | cut -d. -f2 | tr '_-' '/+'); payload="$payload$(printf '%*s' $(( (4 - ${#payload} % 4) % 4 )) '' | tr ' ' '=')"
echo "$payload" | base64 -d | grep -q "\"tenant_id\":\"$tenant\"" || { echo "The token has no tenant_id."; exit 1; }
if err=$(ASPNETCORE_ENVIRONMENT=Production Tokens__SigningKey="a-key-of-its-own-but-the-wrong-environment-xxxxxxxx" dotnet run --project src/Acme.Host -c Release --no-build -- --mint-token "sub=$sub" "tenant=$tenant" 2>&1); then echo "--mint-token worked in Production."; exit 1; fi
echo "$err" | grep -q "works in the Development environment only" || { echo "The refusal is not the environment check: $err"; exit 1; }

echo "5. A host in Production refuses a missing, a short and a development signing key, and does not print the key."
for key in "" "too-short" "$devkey"; do
  out=$(ASPNETCORE_ENVIRONMENT=Production Tokens__SigningKey="$key" dotnet run --project src/Acme.Host -c Release --no-build -- --manifests=check 2>&1) && { echo "A Production host started with the key \"$key\"."; exit 1; }
  echo "$out" | grep -q "Tokens:SigningKey" || { echo "The refusal does not name the setting: $out"; exit 1; }
  if [[ -n "$key" ]] && echo "$out" | grep -qF -- "$key"; then echo "The refusal prints the key."; exit 1; fi
done
if [[ "$mode" == template ]] && command -v docker >/dev/null && docker compose version >/dev/null 2>&1; then
  echo "6. The deployment kit: the compose file renders, and refuses a missing signing key."
  cd deploy
  cp .env.example .env
  if err=$(POSTGRES_PASSWORD=ab12 docker compose --env-file .env config -q 2>&1); then echo "compose accepted an empty TOKENS_SIGNINGKEY."; exit 1; fi
  echo "$err" | grep -q "TOKENS_SIGNINGKEY" || { echo "The refusal does not name TOKENS_SIGNINGKEY: $err"; exit 1; }
  rendered=$(POSTGRES_PASSWORD=ab12 TOKENS_SIGNINGKEY="a-key-of-more-than-thirty-two-bytes-for-a-test" docker compose --env-file .env config 2>&1) || { echo "compose does not render: $rendered"; exit 1; }
  echo "$rendered" | grep -q "Tokens__SigningKey" || { echo "The rendered compose file has no Tokens__SigningKey."; exit 1; }
  ! echo "$rendered" | grep -q "Authentication__" || { echo "The rendered compose file still has Authentication settings."; exit 1; }
  cd ..
fi
if [[ "$mode" == template ]]; then echo "The generated host with its own tokens works."; else echo "The recipe of a host with its own tokens works."; fi
