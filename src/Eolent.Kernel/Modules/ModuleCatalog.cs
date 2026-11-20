using System;
using System.Collections.Generic;
using System.Linq;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Versioning;

namespace Eolent.Kernel.Modules;

/// <summary>The checked, ordered set of modules of an application.</summary>
internal sealed class ModuleCatalog : IModuleCatalog
{
    private readonly Dictionary<string, ModuleManifest> _byName;

    private ModuleCatalog(IReadOnlyList<ModuleManifest> ordered)
    {
        Manifests = ordered;
        _byName = ordered.ToDictionary(static manifest => manifest.Name, StringComparer.Ordinal);
    }

    public IReadOnlyList<ModuleManifest> Manifests { get; }

    public ModuleManifest? Find(string name) => _byName.GetValueOrDefault(name);

    /// <summary>
    /// Loads every module's manifest and checks the set. Collects the problems of all modules, and throws one
    /// <see cref="ManifestException"/> that lists them, so an operator fixes everything in one run.
    /// </summary>
    /// <returns>The catalog and, for each manifest, the module that supplied it, in dependency order.</returns>
    public static (ModuleCatalog Catalog, IReadOnlyList<IEolentModule> OrderedModules) Build(IReadOnlyList<IEolentModule> modules, ManifestOptions options)
    {
        var problems = new List<string>();
        var loaded = new List<(IEolentModule Module, ModuleManifest Manifest)>();
        foreach (var module in modules)
        {
            try
            {
                loaded.Add((module, module.LoadManifest(options)));
            }
            catch (ManifestException exception)
            {
                problems.AddRange(exception.Problems.Select(problem => exception.Subject.Length == 0 ? problem : $"{exception.Subject}: {problem}"));
            }
        }

        // The set checks need every manifest; with one missing they would blame the modules that depend on it.
        if (problems.Count == 0)
        {
            problems.AddRange(CheckSet(loaded.Select(static item => item.Manifest).ToList()));
        }

        if (problems.Count > 0)
        {
            throw new ManifestException("The module set", problems);
        }

        var ordered = Order(loaded);
        return (new ModuleCatalog([.. ordered.Select(static item => item.Manifest)]), [.. ordered.Select(static item => item.Module)]);
    }

    private static List<string> CheckSet(IReadOnlyList<ModuleManifest> manifests)
    {
        var problems = new List<string>();
        var byName = new Dictionary<string, ModuleManifest>(StringComparer.Ordinal);
        foreach (var manifest in manifests)
        {
            if (!byName.TryAdd(manifest.Name, manifest))
            {
                problems.Add($"module \"{manifest.Name}\" is added more than once");
            }
        }

        foreach (var manifest in manifests)
        {
            foreach (var dependency in manifest.Dependencies)
            {
                if (dependency.Name == manifest.Name)
                {
                    problems.Add($"module \"{manifest.Name}\" depends on itself");
                }
                else if (!byName.TryGetValue(dependency.Name, out var target))
                {
                    problems.Add($"module \"{manifest.Name}\" depends on \"{dependency.Name}\", which is not part of the application");
                }
                else if (dependency.VersionRange is not null)
                {
                    if (!VersionRange.TryParse(dependency.VersionRange, out var range))
                    {
                        problems.Add($"module \"{manifest.Name}\" has dependency \"{dependency.Name}\" with version range \"{dependency.VersionRange}\", which is not a version range");
                    }
                    else if (SemanticVersion.TryParse(target.Version, out var version) && !range!.IsSatisfiedBy(version!))
                    {
                        problems.Add($"module \"{manifest.Name}\" needs \"{dependency.Name}\" {dependency.VersionRange}, but version {target.Version} is installed{(version!.IsPreRelease && !range!.HasPreReleaseBound ? " (a pre-release version satisfies a range only through a pre-release bound, for example >=0.1.0-alpha.0)" : string.Empty)}");
                    }
                }
            }
        }

        // Names declared by one module must not appear in another: permission, feature, setting, error code, operationId, route and event.
        CheckUnique(problems, manifests, "permission", static m => m.Permissions.Select(static p => p.Name));
        CheckUnique(problems, manifests, "feature", static m => m.Features.Select(static f => f.Name));
        CheckUnique(problems, manifests, "setting", static m => m.Settings.Select(static s => s.Name));
        CheckUnique(problems, manifests, "error code", static m => m.Errors.Select(static e => e.Code));
        CheckUnique(problems, manifests, "operationId", static m => m.Operations.Select(static o => o.OperationId));
        CheckUnique(problems, manifests, "method and path", static m => m.Operations.Select(static o => o.Method + " " + o.Path));
        CheckUnique(problems, manifests, "published event", static m => m.Events.Where(static e => e.Direction == EventDirection.Publishes).Select(static e => e.Name));
        return problems;
    }

    private static void CheckUnique(List<string> problems, IReadOnlyList<ModuleManifest> manifests, string kind, Func<ModuleManifest, IEnumerable<string>> select)
    {
        var owner = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var manifest in manifests)
        {
            foreach (var name in select(manifest).Distinct(StringComparer.Ordinal))
            {
                if (owner.TryGetValue(name, out var first))
                {
                    if (first != manifest.Name)
                    {
                        problems.Add($"{kind} \"{name}\" is declared by both \"{first}\" and \"{manifest.Name}\"");
                    }
                }
                else
                {
                    owner[name] = manifest.Name;
                }
            }
        }
    }

    /// <summary>Orders modules so each comes after its dependencies, otherwise in the order they were added. Throws when there is a cycle.</summary>
    private static List<(IEolentModule Module, ModuleManifest Manifest)> Order(List<(IEolentModule Module, ModuleManifest Manifest)> loaded)
    {
        var remaining = new List<(IEolentModule Module, ModuleManifest Manifest)>(loaded);
        var ordered = new List<(IEolentModule Module, ModuleManifest Manifest)>();
        var placed = new HashSet<string>(StringComparer.Ordinal);
        while (remaining.Count > 0)
        {
            var next = remaining.FindIndex(item => item.Manifest.Dependencies.All(dependency => placed.Contains(dependency.Name)));
            if (next < 0)
            {
                // Only reached when CheckSet found nothing, so no other problem is hidden by throwing here; if ordering moves before CheckSet, collect this problem instead.
                var cycle = string.Join(", ", remaining.Select(static item => $"\"{item.Manifest.Name}\""));
                throw new ManifestException("The module set", [$"modules depend on each other in a cycle (or on one that is): {cycle}"]);
            }

            ordered.Add(remaining[next]);
            placed.Add(remaining[next].Manifest.Name);
            remaining.RemoveAt(next);
        }

        return ordered;
    }
}
