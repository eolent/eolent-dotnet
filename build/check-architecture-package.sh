#!/usr/bin/env bash
# Proves the Eolent.Architecture package from the outside (plan item P0): packs it, installs it into a made-up solution of an application with its own prefix (Acme),
# and checks that (1) a layer project that names a banned namespace fails to build, (2) a clean one builds, and (3) the rules library finds a layer that references a layer it may not.
# Usage: build/check-architecture-package.sh   (run from the repository root; it builds Release first)
set -euo pipefail
"$(dirname "$0")/build-release.sh"

root="$(pwd)"
work="$(mktemp -d)"
# A process that is still shutting down can write into the folder while it is removed ("Directory not empty"): that must not fail a check whose steps all passed.
trap 'rm -rf "$work" || { sleep 2; rm -rf "$work" || true; }' EXIT
feed="$work/feed"
mkdir -p "$feed"

dotnet pack src/Eolent.Architecture/Eolent.Architecture.csproj -c Release -o "$feed" --no-build >/dev/null
version=$(ls "$feed"/Eolent.Architecture.*.nupkg | head -n 1 | sed -E 's:.*/Eolent\.Architecture\.(.*)\.nupkg:\1:')
echo "Package: Eolent.Architecture $version"

# The package must carry its MSBuild files, the rule files of every layer and the analyzer dependency.
python3 - "$feed/Eolent.Architecture.$version.nupkg" <<'PYEOF'
import sys, zipfile
z = zipfile.ZipFile(sys.argv[1])
names = z.namelist()
needed = ["build/Eolent.Architecture.props", "build/Eolent.Architecture.targets"] + [f"build/layer-rules/{layer}/BannedSymbols.txt" for layer in ("Domain", "Contracts", "Application", "Infrastructure", "Api")]
missing = [n for n in needed if n not in names]
nuspec = z.read(next(n for n in names if n.endswith(".nuspec"))).decode()
if "Microsoft.CodeAnalysis.BannedApiAnalyzers" not in nuspec:
    missing.append("the dependency on Microsoft.CodeAnalysis.BannedApiAnalyzers")
# The type rule is the library's own (hub ADR 0015): no architecture-test package may come back as a dependency.
for forbidden in ("NetArchTest", "Mono.Cecil"):
    if forbidden in nuspec:
        missing.append("a package without the dependency on " + forbidden)
if missing:
    print("The package is missing: " + ", ".join(missing))
    sys.exit(1)
PYEOF

# The install line of the README, so that the documented install path is the one that is tested.
reference=$(grep -m1 '<PackageReference Include="Eolent.Architecture"' "$root/src/Eolent.Architecture/README.md" | sed -E "s/Version=\"[^\"]*\"/Version=\"$version\"/")
[[ -n "$reference" ]] || { echo "The README of the package has no install line."; exit 1; }

cd "$work"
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
mkdir -p app/src/Acme.Billing.Domain app/src/Acme.Billing.Application
cd app
cp ../nuget.config .
cat > src/Acme.Billing.Domain/Acme.Billing.Domain.csproj <<PROJ
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <!-- The reference exactly as the package README tells applications to write it (its version replaced by the one just packed): the rules must reach the project that way. -->
  <ItemGroup>$reference</ItemGroup>
</Project>
PROJ
cat > src/Acme.Billing.Domain/Invoice.cs <<'CS'
namespace Acme.Billing.Domain;

public sealed class Invoice
{
    public string Number { get; set; } = string.Empty;
}
CS
cat > src/Acme.Billing.Application/Acme.Billing.Application.csproj <<PROJ
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup>
    $reference
    <ProjectReference Include="..\Acme.Billing.Domain\Acme.Billing.Domain.csproj" />
  </ItemGroup>
</Project>
PROJ
echo 'namespace Acme.Billing.Application; public sealed class Handler { }' > src/Acme.Billing.Application/Handler.cs

echo "1. A clean solution builds."
dotnet build src/Acme.Billing.Application -c Release 2>&1 | grep -E "error|Build succeeded" | sort -u
# The layer's output is production code: the library and its dependencies must not be copied into it (the README's ExcludeAssets).
for layer in Domain Application; do
  for dll in Eolent.Architecture.dll; do
    if [[ -e "src/Acme.Billing.$layer/bin/Release/net10.0/$dll" ]]; then
      echo "$dll was copied into the output of the $layer layer project."
      exit 1
    fi
  done
done

# The version in the README's install line is the version of the repository, so the documentation cannot drift from the release.
readme_version=$(grep -m1 '<PackageReference Include="Eolent.Architecture"' "$root/src/Eolent.Architecture/README.md" | sed -E 's/.*Version="([^"]*)".*/\1/')
repo_version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$root/Directory.Build.props" | head -n 1)
[[ "$readme_version" == "$repo_version" ]] || { echo "The README install line says $readme_version but the repository version is $repo_version: update the README."; exit 1; }

echo "2. A Domain type that uses a banned namespace fails the build."
# The analyzer reports a banned namespace where code names it in an expression (see build/layer-rules/README.md): the compiled-type check of the rules library is the second line. The finding is a
# warning (RS0030) unless warnings are errors, which the Eolent template sets; the check builds the way an application should.
cat > src/Acme.Billing.Domain/Bad.cs <<'CS'
namespace Acme.Billing.Domain;

public static class Bad
{
    public static object Make() => new System.Net.Http.HttpClient();
}
CS
if output=$(dotnet build src/Acme.Billing.Domain -c Release -p:TreatWarningsAsErrors=true 2>&1); then
  echo "The build passed although the Domain layer bans System.Net.Http."
  exit 1
fi
grep -q "RS0030" <<<"$output" || { echo "The build failed, but not because of the banned namespace:"; echo "$output" | tail -15; exit 1; }
rm src/Acme.Billing.Domain/Bad.cs
echo "   failed as it should."

echo "2b. The same in the Application layer, and a two-part name is not a layer."
# The Application layer bans Microsoft.AspNetCore: give the project the framework so that the type resolves, then the banned-API finding is the only thing that can fail the build.
cp src/Acme.Billing.Application/Acme.Billing.Application.csproj "$work/application.csproj.bak"
sed -i.bak 's#</ItemGroup>#<FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup>#' src/Acme.Billing.Application/Acme.Billing.Application.csproj
rm -f src/Acme.Billing.Application/*.bak
cat > src/Acme.Billing.Application/Bad.cs <<'CS'
namespace Acme.Billing.Application;

public static class Bad
{
    public static object Make() => new Microsoft.AspNetCore.Http.DefaultHttpContext();
}
CS
if output=$(dotnet build src/Acme.Billing.Application -c Release -p:TreatWarningsAsErrors=true 2>&1); then
  echo "The build passed although the Application layer bans Microsoft.AspNetCore."
  exit 1
fi
grep -q "RS0030" <<<"$output" || { echo "The Application build failed, but not because of the banned namespace:"; echo "$output" | tail -10; exit 1; }
rm src/Acme.Billing.Application/Bad.cs
cp "$work/application.csproj.bak" src/Acme.Billing.Application/Acme.Billing.Application.csproj
mkdir -p src/Acme.Api
cat > src/Acme.Api/Acme.Api.csproj <<PROJ
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup>$reference</ItemGroup>
</Project>
PROJ
cat > src/Acme.Api/Ok.cs <<'CS'
namespace Acme.Api;

public static class Ok
{
    public static object Make() => new System.Net.Http.HttpClient();
}
CS
dotnet build src/Acme.Api -c Release -p:TreatWarningsAsErrors=true 2>&1 | grep -q "Build succeeded" || { echo "A project called Acme.Api was treated as a layer."; exit 1; }
echo "   Acme.Api is not a layer, as documented."
rm -rf src/Acme.Api

echo "3. The rules library finds a layer reference that is not allowed."
# Domain referencing Application points outward: the graph rules must say so. The checker is a small program that uses the package as an application's architecture test would.
sed -i.bak 's#</ItemGroup>#<ProjectReference Include="..\\Acme.Billing.Application\\Acme.Billing.Application.csproj" /></ItemGroup>#' src/Acme.Billing.Domain/Acme.Billing.Domain.csproj
rm -f src/Acme.Billing.Domain/*.bak
mkdir check
cat > check/check.csproj <<PROJ
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup><PackageReference Include="Eolent.Architecture" Version="$version" /></ItemGroup>
</Project>
PROJ
cat > check/Program.cs <<'CS'
using System;
using Eolent.Architecture;

var options = new ArchitectureOptions { Prefix = "Acme", KernelProject = null };
var graph = ProjectGraph.Load(args[0], options);
var problems = new ArchitectureChecks(options).References(graph);
foreach (var problem in problems)
{
    Console.WriteLine(problem);
}

return problems.Count == 0 ? 0 : 3;
CS
set +e
result=$(dotnet run --project check -c Release -- "$work/app" 2>&1)
code=$?
set -e
echo "$result" | tail -3
grep -q "Acme.Billing.Domain references Acme.Billing.Application" <<<"$result" || { echo "The rules library did not report the outward reference."; exit 1; }
[[ $code -eq 3 ]] || { echo "Unexpected exit code $code"; exit 1; }
echo "The Eolent.Architecture package works from the outside."
