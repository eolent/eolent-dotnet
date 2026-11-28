#!/usr/bin/env bash
# Proves the recipe of "A host that issues its own tokens" (docs/plans/own-token-host.md, the application guide): an application is generated with eolent-saas, its host is changed as the guide says
# (AddEolentOwnTokens instead of the identity provider, no identity module and no Identity settings, an IGrantStore of its own, the settings of a first tenant without an administrator, EolentDevelopmentTokens.TryRun),
# and it builds with warnings as errors, passes the manifest check, prints a development token, and a host in Production refuses a missing, a short and a development signing key.
# Not exercised here: the access endpoint (MapEolentAccess needs a module), the creation of the first tenant at startup (Tenants:Bootstrap runs with the host and needs a database; the settings are written,
# nothing reads them here) and the second tenant of the conformance suite (TenantProvisioner.EnsureAsync needs a database).
# Usage: build/check-own-tokens.sh   (from the repository root, after a restore and a build)
set -euo pipefail

root="$(pwd)"
work="$(mktemp -d)"
uninstall() { dotnet new uninstall "$root/templates/eolent-saas" >/dev/null 2>&1 || true; }
trap 'rm -rf "$work" || { sleep 2; rm -rf "$work" || true; }; uninstall' EXIT
uninstall
feed="$work/feed"
mkdir -p "$feed"
export NUGET_PACKAGES="$work/packages"
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -n 1)
dotnet pack Eolent.sln -c Release -o "$feed" --no-build >/dev/null
dotnet new install "$root/templates/eolent-saas" >/dev/null
cd "$work"
dotnet tool install Eolent.Cli --tool-path "$work/tools" --add-source "$feed" --version "$version" >/dev/null
"$work/tools/eolent" new Acme >/dev/null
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
for key in "" "too-short" "development-only-signing-key-of-acme-do-not-use-elsewhere"; do
  out=$(ASPNETCORE_ENVIRONMENT=Production Tokens__SigningKey="$key" dotnet run --project src/Acme.Host -c Release --no-build -- --manifests=check 2>&1) && { echo "A Production host started with the key \"$key\"."; exit 1; }
  echo "$out" | grep -q "Tokens:SigningKey" || { echo "The refusal does not name the setting: $out"; exit 1; }
  if [[ -n "$key" ]] && echo "$out" | grep -qF -- "$key"; then echo "The refusal prints the key."; exit 1; fi
done
echo "The recipe of a host with its own tokens works."
