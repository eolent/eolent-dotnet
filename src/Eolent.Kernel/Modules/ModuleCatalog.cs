using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Eolent.Kernel.Localization;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Versioning;

namespace Eolent.Kernel.Modules;

/// <summary>The checked, ordered set of modules of an application.</summary>
internal sealed class ModuleCatalog : IModuleCatalog
{
    private readonly Dictionary<string, ModuleManifest> _byName;
    private readonly Dictionary<string, string> _roots;

    private ModuleCatalog(IReadOnlyList<ModuleManifest> ordered, Dictionary<string, string> roots)
    {
        Manifests = ordered;
        _byName = ordered.ToDictionary(static manifest => manifest.Name, StringComparer.Ordinal);
        _roots = roots;
    }

    public IReadOnlyList<ModuleManifest> Manifests { get; }

    public ModuleManifest? Find(string name) => _byName.GetValueOrDefault(name);

    public string RootOf(string moduleName) => _roots.GetValueOrDefault(moduleName) ?? ModuleNamespaces.LegacyRoot(moduleName);

    /// <summary>
    /// Loads every module's manifest and checks the set. Collects the problems of all modules, and throws one
    /// <see cref="ManifestException"/> that lists them, so an operator fixes everything in one run.
    /// </summary>
    /// <returns>The catalog and, for each manifest, the module that supplied it, in dependency order.</returns>
    public static (ModuleCatalog Catalog, IReadOnlyList<IEolentModule> OrderedModules, IMessageCatalog Messages) Build(IReadOnlyList<IEolentModule> modules, ManifestOptions options)
    {
        var problems = new List<string>();
        var loaded = new List<(IEolentModule Module, ModuleManifest Manifest)>();
        foreach (var module in modules)
        {
            try
            {
                loaded.Add((module, module.LoadManifest(options)));
            }
            catch (Exception exception) when (exception is IOException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                problems.Add($"{module.GetType().Name}: its manifest could not be loaded: {exception.Message}");
            }
            catch (ManifestException exception)
            {
                problems.AddRange(exception.Problems.Select(problem => exception.Subject.Length == 0 ? problem : $"{exception.Subject}: {problem}"));
            }
        }

        // The set checks need every manifest; with one missing they would blame the modules that depend on it. The resource checks of a module
        // depend only on its own manifest and files, so they run for every manifest that loaded and are reported in the same run.
        var resources = new List<(IReadOnlyList<ResourceFile> Files, string DefaultCulture)> { (PlatformMessages(), "en") };
        if (problems.Count == 0)
        {
            problems.AddRange(CheckSet(loaded.Select(static item => item.Manifest).ToList()));
            problems.AddRange(ModuleNamespaces.DuplicateRoots(loaded.Select(static item => (item.Module.GetType(), item.Manifest.Name))));
        }

        foreach (var (module, manifest) in loaded)
        {
            var found = new List<string>();
            IReadOnlyDictionary<string, ResourceFile> files;
            try
            {
                files = module is IProvidesResources provider
                    ? provider.LoadResources(manifest, found)
                    : new Dictionary<string, ResourceFile>();
            }
            catch (Exception exception) when (exception is FormatException or IOException or ArgumentException or InvalidOperationException)
            {
                // A module that cannot read its resource files is a problem of that module; the others are still checked in the same run.
                found.Add($"its resource files could not be read: {exception.Message}");
                files = new Dictionary<string, ResourceFile>();
            }

            if (module is not IProvidesResources && manifest.Localization?.Resources.Count > 0)
            {
                found.Add($"the manifest lists resource files but {module.GetType().Name} does not provide them (derive from EolentModule or implement IProvidesResources)");
            }

            found.AddRange(ResourceChecks.Check(manifest, files));
            problems.AddRange(found.Select(problem => $"module \"{manifest.Name}\": {problem}"));
            resources.Add(([.. files.Values], manifest.Localization?.DefaultCulture ?? "en"));
        }

        // One spelling per culture across the whole catalog: the catalog matches cultures case-insensitively, so en.json and EN.json of two modules would be merged silently.
        var spellings = resources.SelectMany(static r => r.Files).Select(static f => f.Culture).Distinct(StringComparer.Ordinal)
            .GroupBy(static c => c, StringComparer.OrdinalIgnoreCase).Where(static g => g.Count() > 1);
        foreach (var variants in spellings)
        {
            problems.Add($"modules ship the culture {string.Join(" and ", variants.Select(static v => $"\"{v}\""))} in different spellings; use one spelling in every module");
        }

        if (problems.Count > 0)
        {
            throw new ManifestException("The module set", problems);
        }

        var ordered = Order(loaded);
        var roots = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (module, manifest) in ordered)
        {
            roots[manifest.Name] = ModuleNamespaces.DerivedRoot(module.GetType()) ?? ModuleNamespaces.LegacyRoot(manifest.Name);
        }

        return (new ModuleCatalog([.. ordered.Select(static item => item.Manifest)], roots), [.. ordered.Select(static item => item.Module)], new MessageCatalog(resources));
    }

    // The messages of the platform, one file per culture (platform/en.json, platform/cs.json, ...); English is the default and must exist.
    private static List<ResourceFile> PlatformMessages()
    {
        var assembly = typeof(ModuleCatalog).Assembly;
        var files = new List<ResourceFile>();
        foreach (var name in assembly.GetManifestResourceNames().Where(static n => n.StartsWith("Eolent.Kernel.platform.", StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            var culture = name["Eolent.Kernel.platform.".Length..^".json".Length];
            files.Add(ResourceFile.Parse($"platform/{culture}.json", stream, new List<string>()));
        }

        return files.Any(static f => f.Culture == "en") ? files : throw new InvalidOperationException("The platform messages are missing from the kernel assembly.");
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
                    // An optional dependency may be missing (hub ADR 0023); when it is installed, its range below holds as for a required one.
                    if (dependency.Optional)
                    {
                        continue;
                    }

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

        // Modules that wait for each other forever. Dependencies on modules that are missing are ignored here, they are reported above.
        var waiting = manifests.GroupBy(static m => m.Name).Select(static g => g.First()).ToList();
        var done = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var ready = waiting.Where(m => m.Dependencies.All(d => done.Contains(d.Name) || d.Name == m.Name || !byName.ContainsKey(d.Name))).ToList();
            if (ready.Count == 0)
            {
                break;
            }

            foreach (var manifest in ready)
            {
                done.Add(manifest.Name);
                waiting.Remove(manifest);
            }
        }

        if (waiting.Count > 0)
        {
            problems.Add($"modules depend on each other in a cycle (or on one that is): {string.Join(", ", waiting.Select(static m => $"\"{m.Name}\""))}");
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
        var installed = loaded.Select(static item => item.Manifest.Name).ToHashSet(StringComparer.Ordinal);
        while (remaining.Count > 0)
        {
            // A missing optional dependency places nothing and waits for nothing (CheckSet refuses a missing required one).
            var next = remaining.FindIndex(item => item.Manifest.Dependencies.All(dependency => placed.Contains(dependency.Name) || !installed.Contains(dependency.Name)));
            if (next < 0)
            {
                // CheckSet reports cycles, so a valid set always has a next module.
                throw new InvalidOperationException("The module set has a dependency cycle that CheckSet did not report.");
            }

            ordered.Add(remaining[next]);
            placed.Add(remaining[next].Manifest.Name);
            remaining.RemoveAt(next);
        }

        return ordered;
    }
}
