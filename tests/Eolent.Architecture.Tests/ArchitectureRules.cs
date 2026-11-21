using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Eolent.Architecture.Tests;

/// <summary>
/// The structural rules of ADR 0004 for the projects of this repository. Every method returns the violations as
/// sentences; an empty list means the rule holds. Works on <see cref="ProjectGraph"/> so the rules are testable
/// without building a module.
/// </summary>
internal static class ArchitectureRules
{
    public const string Kernel = "Eolent.Kernel";

    /// <summary>The layers of a module, from the inside out.</summary>
    public static readonly IReadOnlyList<string> Layers = ["Domain", "Contracts", "Application", "Infrastructure", "Api"];

    /// <summary>The layers each layer may reference inside its own module.</summary>
    private static readonly Dictionary<string, string[]> AllowedWithinModule = new(StringComparer.Ordinal)
    {
        ["Domain"] = [],
        ["Contracts"] = [],
        ["Application"] = ["Domain", "Contracts"],
        ["Infrastructure"] = ["Application", "Domain", "Contracts"],
        ["Api"] = ["Application", "Infrastructure", "Contracts"],
    };

    /// <summary>The kind of project a name denotes: the kernel, a layer of a module, or a module's umbrella package.</summary>
    public static (string Kind, string Module, string Layer) Classify(string name)
    {
        // The kernel and its integration projects (Eolent.Kernel.AspNetCore, Eolent.Kernel.Data) are not modules.
        if (name == Kernel || name.StartsWith(Kernel + ".", StringComparison.Ordinal))
        {
            return ("kernel", string.Empty, string.Empty);
        }

        var parts = name.Split('.');
        if (parts.Length >= 3 && Layers.Contains(parts[^1]))
        {
            return ("layer", string.Join('.', parts[1..^1]), parts[^1]);
        }

        return parts.Length >= 2 ? ("umbrella", string.Join('.', parts[1..]), string.Empty) : ("unknown", string.Empty, string.Empty);
    }

    public static IReadOnlyList<string> Layout(ProjectGraph graph)
    {
        var problems = new List<string>();
        foreach (var project in graph.Sources)
        {
            if (!project.Name.StartsWith("Eolent.", StringComparison.Ordinal))
            {
                problems.Add($"{project.Name}: a source project is named Eolent.*");
            }

            if (project.Name != project.Folder)
            {
                problems.Add($"{project.Name}: the project lives in a folder of the same name, not \"{project.Folder}\"");
            }
        }

        foreach (var test in graph.Tests)
        {
            if (!test.Name.EndsWith(".Tests", StringComparison.Ordinal))
            {
                problems.Add($"{test.Name}: a test project is named Eolent.X.Tests");
            }
            else if (test.Name != "Eolent.Architecture.Tests" && graph.Sources.All(source => source.Name + ".Tests" != test.Name))
            {
                problems.Add($"{test.Name}: no source project {test.Name[..^".Tests".Length]} (only Eolent.Architecture.Tests tests the whole repository)");
            }
        }

        return problems;
    }

    public static IReadOnlyList<string> References(ProjectGraph graph)
    {
        var problems = new List<string>();
        var names = graph.Sources.Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var project in graph.Sources)
        {
            var (kind, module, layer) = Classify(project.Name);
            foreach (var reference in project.ProjectReferences.Where(names.Contains))
            {
                var (targetKind, targetModule, targetLayer) = Classify(reference);
                if (reference == Kernel || reference.StartsWith(Kernel + ".", StringComparison.Ordinal))
                {
                    if (kind == "layer" && reference.EndsWith(".AspNetCore", StringComparison.Ordinal) && layer is "Domain" or "Contracts" or "Application")
                    {
                        problems.Add($"{project.Name} references {reference}: only Infrastructure and Api may use the ASP.NET Core integration");
                    }

                    if (kind == "layer" && reference.EndsWith(".Validation", StringComparison.Ordinal) && layer != "Application")
                    {
                        problems.Add($"{project.Name} references {reference}: only the Application layer references the validation bridge, because validators live there (ADR 0005)");
                    }

                    continue;
                }

                switch (kind)
                {
                    case "kernel":
                        problems.Add($"{project.Name} references {reference}: the kernel references no module");
                        break;
                    case "umbrella":
                        if (targetKind != "layer" || targetModule != module)
                        {
                            problems.Add($"{project.Name} references {reference}: a module package references only the layers of its own module");
                        }

                        break;
                    case "layer" when targetKind == "umbrella":
                        problems.Add($"{project.Name} references {reference}: a layer never references a module package");
                        break;
                    case "layer" when targetModule == module:
                        if (!AllowedWithinModule[layer].Contains(targetLayer))
                        {
                            problems.Add($"{project.Name} references {reference}: {layer} may reference only {Describe(AllowedWithinModule[layer])} of its module");
                        }

                        break;
                    case "layer":
                        if (targetLayer != "Contracts")
                        {
                            problems.Add($"{project.Name} references {reference}: another module is used through its Contracts project only");
                        }

                        break;
                }
            }
        }

        return problems;
    }

    /// <summary>Packages and frameworks a layer project references must not start with a namespace the layer bans.</summary>
    // Reads direct PackageReference and FrameworkReference entries only. A banned package that arrives through a
    // project reference is caught by the compiled-type check (TypeRules), and only when the code touches it.
    public static IReadOnlyList<string> Packages(ProjectGraph graph, string layerRulesFolder)
    {
        var problems = new List<string>();
        foreach (var project in graph.Sources)
        {
            var (kind, _, layer) = Classify(project.Name);
            if (kind != "layer")
            {
                continue;
            }

            var banned = LayerRules.Load(layerRulesFolder, layer);
            foreach (var reference in project.PackageReferences.Concat(project.FrameworkReferences))
            {
                var hit = banned.FirstOrDefault(ns => reference == ns || reference.StartsWith(ns + ".", StringComparison.Ordinal));
                if (hit is not null)
                {
                    problems.Add($"{project.Name} references {reference}: the {layer} layer bans {hit} (build/layer-rules/{layer}/BannedSymbols.txt)");
                }
            }
        }

        return problems;
    }

    /// <summary>
    /// The test token issuer (<c>Eolent.Kernel.Testing</c>) accepts tokens that it signs with a key it generates and switches off HTTPS metadata: it exists for tests, samples and conformance runs and must never
    /// reach a production package. No source project (the kernel, a module layer or a module package) may reference it; the tests and the samples may.
    /// </summary>
    public static IReadOnlyList<string> TestingProjectScope(ProjectGraph graph)
    {
        const string Testing = "Eolent.Kernel.Testing";
        return [.. graph.Sources
            .Where(p => p.Name != Testing && p.ProjectReferences.Contains(Testing))
            .Select(p => $"{p.Name} references {Testing}: the test token issuer is for tests, samples and conformance runs, never for a package that is published")];
    }

    /// <summary>
    /// The packages of the optional SQL Server package (ADR 0005, rule 2: two Microsoft-licensed binaries are accepted there and nowhere
    /// else) must not reach any other source project: no other project references the SQL Server project, and none references the SQL Server
    /// driver packages itself.
    /// </summary>
    public static IReadOnlyList<string> OptionalPackageScope(ProjectGraph graph)
    {
        const string SqlServerProject = "Eolent.Kernel.Data.SqlServer";
        string[] sqlServerPackages = ["Microsoft.EntityFrameworkCore.SqlServer", "Microsoft.Data.SqlClient", "Microsoft.Data.SqlClient.SNI.runtime", "Microsoft.Identity.Client.NativeInterop"];
        var problems = new List<string>();
        // The licence exception covers the whole solution, so test projects are held to it too, except the ones that must reach the driver:
        // the SQL Server tests, and the architecture tests, which reference every source project.
        string[] allowedTestProjects = ["Eolent.Kernel.Data.SqlServer.Tests", "Eolent.Architecture.Tests"];
        foreach (var project in graph.Sources.Where(static p => p.Name != SqlServerProject).Concat(graph.Tests.Where(p => !allowedTestProjects.Contains(p.Name))))
        {
            if (project.ProjectReferences.Contains(SqlServerProject))
            {
                problems.Add($"{project.Name} references {SqlServerProject}: the SQL Server package is optional, and only an application opts into it (ADR 0005, rule 2)");
            }

            // The lock file lists the packages a project resolves to, transitive ones too, so a driver package that arrives through another package is found as well.
            foreach (var package in project.PackageReferences.Concat(project.Resolved).Intersect(sqlServerPackages, StringComparer.Ordinal))
            {
                problems.Add($"{project.Name} references the package {package}, which is accepted only inside {SqlServerProject} (ADR 0005, rule 2)");
            }
        }

        return problems;
    }

    /// <summary>
    /// A module that uses another module's Contracts must declare it in its <c>module.json</c> dependencies. Every module
    /// that has layer projects is checked, whichever layers it has; the manifest is the <c>module.json</c> in the Api
    /// project (where the module class lives) or, when there is no Api project, in any layer project of the module.
    /// </summary>
    public static IReadOnlyList<string> DeclaredDependencies(ProjectGraph graph)
    {
        var problems = new List<string>();
        var names = graph.Sources.Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
        var modules = graph.Sources
            .Select(static p => (Project: p, Parts: Classify(p.Name)))
            .Where(static x => x.Parts.Kind == "layer")
            .GroupBy(static x => x.Parts.Module, StringComparer.Ordinal);
        foreach (var module in modules)
        {
            var projects = module.Select(static x => x.Project).ToList();
            var home = module.FirstOrDefault(static x => x.Parts.Layer == "Api").Project ?? projects[0];
            var manifestPath = projects.Select(static p => Path.Combine(p.Directory, "module.json")).FirstOrDefault(File.Exists)
                ?? Path.Combine(home.Directory, "module.json");
            if (!File.Exists(manifestPath))
            {
                problems.Add($"{home.Name}: no module.json next to the module's projects (the manifest, embedded as a resource)");
                continue;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var declared = document.RootElement.TryGetProperty("dependencies", out var list)
                ? list.EnumerateArray().Select(static d => d.GetProperty("name").GetString()!).ToHashSet(StringComparer.Ordinal)
                : [];
            var used = projects
                .SelectMany(static project => project.ProjectReferences)
                .Where(names.Contains)
                .Select(static reference => Classify(reference))
                .Where(target => target.Kind == "layer" && target.Module != module.Key)
                .Select(static target => target.Module)
                .Distinct(StringComparer.Ordinal);
            foreach (var other in used)
            {
                if (!declared.Any(name => PascalModule(name) == other))
                {
                    problems.Add($"{home.Name}: the module uses {other} but its module.json does not declare it as a dependency");
                }
            }
        }

        return problems;
    }

    /// <summary>The module name in PascalCase as ADR 0004 defines it: <c>user-admin</c> becomes <c>UserAdmin</c>, dots stay.</summary>
    internal static string PascalModule(string name)
    {
        return string.Join('.', name.Split('.').Select(static segment => string.Concat(segment.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(static part => char.ToUpperInvariant(part[0]) + part[1..]))));
    }

    private static string Describe(string[] layers) => layers.Length == 0 ? "no other layer" : string.Join(", ", layers);
}
