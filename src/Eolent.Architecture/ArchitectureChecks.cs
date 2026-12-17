using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Eolent.Architecture;

/// <summary>
/// The structural rules of ADR 0004 and 0009 for the projects of a solution. Every method returns the violations as
/// sentences; an empty list means the rule holds. Works on <see cref="ProjectGraph"/> so the rules are testable
/// without building a module.
/// </summary>
public sealed class ArchitectureChecks
{
    private readonly ArchitectureOptions _options;

    /// <summary>Creates the rules for a solution with these options.</summary>
    public ArchitectureChecks(ArchitectureOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var missing = options.Layers.Where(layer => !options.AllowedWithinModule.ContainsKey(layer)).ToList();
        if (missing.Count > 0)
        {
            throw new ArgumentException("Every layer needs an entry in AllowedWithinModule; missing: " + string.Join(", ", missing), nameof(options));
        }

        _options = options;
    }

    /// <summary>The layers of a module, from the inside out.</summary>
    public IReadOnlyList<string> Layers => _options.Layers;

    private string Kernel => _options.KernelProject ?? string.Empty;

    private bool IsKernel(string name) => _options.KernelProject is not null && (name == Kernel || name.StartsWith(Kernel + ".", StringComparison.Ordinal));

    /// <summary>
    /// What kind of project a name denotes: <c>kernel</c> (the kernel and its integration projects, which are not modules), <c>host</c> (a project named in <see cref="ArchitectureOptions.HostProjects"/>),
    /// <c>layer</c> (a layer of a module, with the module and the layer), <c>umbrella</c> (a module's package) or <c>unknown</c>.
    /// </summary>
    public (string Kind, string Module, string Layer) Classify(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (IsKernel(name))
        {
            return ("kernel", string.Empty, string.Empty);
        }

        if (_options.HostProjects.Contains(name))
        {
            return ("host", string.Empty, string.Empty);
        }

        var parts = name.Split('.');
        if (parts.Length >= 3 && _options.Layers.Contains(parts[^1]))
        {
            return ("layer", string.Join('.', parts[1..^1]), parts[^1]);
        }

        return parts.Length >= 2 ? ("umbrella", string.Join('.', parts[1..]), string.Empty) : ("unknown", string.Empty, string.Empty);
    }

    /// <summary>Every source project is named <c>Prefix.*</c> and lives in a folder of the same name; every test project is <c>Prefix.X.Tests</c> and tests a source project <c>Prefix.X</c>.</summary>
    public IReadOnlyList<string> Layout(ProjectGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var problems = new List<string>();
        var prefix = _options.Prefix + ".";
        foreach (var project in graph.Sources)
        {
            if (!project.Name.StartsWith(prefix, StringComparison.Ordinal))
            {
                problems.Add($"{project.Name}: a source project is named {prefix}*");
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
                problems.Add($"{test.Name}: a test project is named <source project>.Tests (for example {prefix}X.Tests for the project {prefix}X); a test project that spans the application or several modules is named <name>.Tests and listed in ArchitectureOptions.SolutionTestProjects");
            }
            else if (!_options.SolutionTestProjects.Contains(test.Name) && graph.Sources.All(source => source.Name + ".Tests" != test.Name))
            {
                problems.Add($"{test.Name}: no source project {test.Name[..^".Tests".Length]}; a test project that spans the application or several modules is listed in ArchitectureOptions.SolutionTestProjects");
            }
        }

        return problems;
    }

    /// <summary>
    /// Layers reference only what they may inside their module, and a module uses another only through its Contracts project (ADR 0004 and 0009). The Application layer references no
    /// <c>*.Kernel.Http</c> project or package: its outgoing calls go through a client interface that Infrastructure implements.
    /// </summary>
    public IReadOnlyList<string> References(ProjectGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var problems = new List<string>();
        var names = graph.Sources.Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var project in graph.Sources)
        {
            var (kind, module, layer) = Classify(project.Name);
            if (kind == "host")
            {
                continue;
            }

            // The HTTP package, as a project or as a package: a use case calls an outside service through a client interface (hub plan collection-actions-and-failure-kinds, decision 6).
            if (kind == "layer" && layer == "Application")
            {
                foreach (var reference in project.ProjectReferences.Concat(project.PackageReferences).Where(static r => r.EndsWith(".Kernel.Http", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal))
                {
                    problems.Add($"{project.Name} references {reference}: the Application layer makes outgoing calls through a client interface that Infrastructure implements; the failure kinds are in Eolent.Kernel (Eolent.Kernel.Outgoing)");
                }
            }

            foreach (var reference in project.ProjectReferences.Where(names.Contains))
            {
                var (targetKind, targetModule, targetLayer) = Classify(reference);
                if (IsKernel(reference))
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
                        if (!_options.AllowedWithinModule[layer].Contains(targetLayer))
                        {
                            problems.Add($"{project.Name} references {reference}: {layer} may reference only {Describe(_options.AllowedWithinModule[layer])} of its module");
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

    /// <summary>
    /// Packages and frameworks a layer project references must not start with a namespace the layer bans.
    /// Reads direct PackageReference and FrameworkReference entries only. A banned package that arrives through a project reference is caught by the compiled-type check (<see cref="TypeRules"/>),
    /// and only when the code touches it.
    /// </summary>
    /// <param name="graph">The projects.</param>
    /// <param name="layerRulesFolder">The folder with one folder per layer, each with a <c>BannedSymbols.txt</c>.</param>
    public IReadOnlyList<string> Packages(ProjectGraph graph, string layerRulesFolder)
    {
        ArgumentNullException.ThrowIfNull(graph);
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
                    problems.Add($"{project.Name} references {reference}: the {layer} layer bans {hit} ({Path.Combine(layerRulesFolder, layer, "BannedSymbols.txt")})");
                }
            }
        }

        return problems;
    }

    /// <summary>
    /// A module that uses another module's Contracts must declare it in its <c>module.json</c> dependencies (ADR 0009). Every module
    /// that has layer projects is checked, whichever layers it has; the manifest is the <c>module.json</c> in the Api
    /// project (where the module class lives) or, when there is no Api project, in any layer project of the module.
    /// </summary>
    public IReadOnlyList<string> DeclaredDependencies(ProjectGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var problems = new List<string>();
        var names = graph.Sources.Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
        var modules = graph.Sources
            .Select(p => (Project: p, Parts: Classify(p.Name)))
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
                .Select(Classify)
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
    public static string PascalModule(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return string.Join('.', name.Split('.').Select(static segment => string.Concat(segment.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(static part => char.ToUpperInvariant(part[0]) + part[1..]))));
    }

    private static string Describe(string[] layers) => layers.Length == 0 ? "no other layer" : string.Join(", ", layers);
}
