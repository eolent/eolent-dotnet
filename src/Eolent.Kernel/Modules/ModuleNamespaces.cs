using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Eolent.Kernel.Manifests;

namespace Eolent.Kernel.Modules;

/// <summary>
/// Decides which installed module a CLR type belongs to, by namespace. The data layer uses it to audit changes and to check a model against the manifests
/// (<c>AuditChangeRecorder</c>, the model check), so the two cannot disagree.
/// </summary>
/// <remarks>
/// The <b>module root</b> of a module is the namespace of its <see cref="IEolentModule"/> class without the last segment, plus a trailing dot, but only when that
/// segment is a layer name (<c>Domain</c>, <c>Application</c>, <c>Contracts</c>, <c>Infrastructure</c>, <c>Api</c>) and at least two segments remain (<c>&lt;Prefix&gt;.&lt;Module&gt;</c>):
/// <c>Acme.Billing.Api.BillingModule</c> has the root <c>Acme.Billing.</c>, <c>Acme.Api.X</c> has none (its root would cover the whole application). Any other shape has no derived root. The <b>legacy root</b> is <c>Eolent.&lt;Module&gt;.</c>; it always counts, so nothing that matched before stops matching.
/// A type belongs to the module whose root is a prefix of its namespace; when several are, the longest wins.
/// </remarks>
public static class ModuleNamespaces
{
    private static readonly ConditionalWeakTable<IModuleCatalog, ConcurrentDictionary<Type, (ModuleManifest, ManifestEntity)?>> Resolved = new();

    private static readonly string[] Layers = ["Domain", "Application", "Contracts", "Infrastructure", "Api"];

    /// <summary>The root every module had before roots were derived: <c>Eolent.&lt;Module&gt;.</c>.</summary>
    public static string LegacyRoot(string moduleName)
    {
        ArgumentNullException.ThrowIfNull(moduleName);
        return "Eolent." + ManifestNaming.PascalModule(moduleName) + ".";
    }

    /// <summary>The root derived from the namespace of a module's class, or null when its last segment is not a layer name (nothing is guessed).</summary>
    public static string? DerivedRoot(Type moduleClass)
    {
        ArgumentNullException.ThrowIfNull(moduleClass);
        if (moduleClass.Namespace is not { Length: > 0 } ns)
        {
            return null;
        }

        // <Prefix>.<Module>.<Layer>: at least two segments must remain before the layer name. With one (Acme.Api) the root would be "Acme.", which is a prefix of the whole application.
        var dot = ns.LastIndexOf('.');
        if (dot <= 0 || !Layers.Contains(ns[(dot + 1)..], StringComparer.Ordinal) || !ns.AsSpan(0, dot).Contains('.'))
        {
            return null;
        }

        return ns[..(dot + 1)];
    }

    /// <summary>
    /// The roots (derived from a module class, or legacy <c>Eolent.&lt;Module&gt;.</c>) that two different modules claim, as one message each; empty when every root belongs to one module.
    /// </summary>
    internal static IReadOnlyList<string> DuplicateRoots(IEnumerable<(Type ModuleClass, string ModuleName)> modules)
        => [.. modules.SelectMany(static m => new[] { (Root: DerivedRoot(m.ModuleClass), m.ModuleName), (Root: LegacyRoot(m.ModuleName), m.ModuleName) })
            .Where(static m => m.Root is not null)
            .GroupBy(static m => m.Root!, StringComparer.Ordinal).Where(static g => g.Select(static m => m.ModuleName).Distinct(StringComparer.Ordinal).Count() > 1)
            .Select(static g => $"modules {string.Join(" and ", g.Select(static m => $"\"{m.ModuleName}\"").Distinct(StringComparer.Ordinal))} have the same namespace root \"{g.Key}\" (derived from the namespace of a module class without its layer name, or the legacy Eolent.<Module>. root), so their entities could not be told apart; give each module its own namespace")];

    /// <summary>Every root of a module: the one the catalog recorded and the legacy one.</summary>
    public static IReadOnlyList<string> RootsOf(IModuleCatalog catalog, ModuleManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(manifest);
        var recorded = catalog.RootOf(manifest.Name);
        var legacy = LegacyRoot(manifest.Name);
        return string.Equals(recorded, legacy, StringComparison.Ordinal) ? [legacy] : [recorded, legacy];
    }

    /// <summary>The module a namespace belongs to (the longest matching root), or null when it belongs to none.</summary>
    public static ModuleManifest? ModuleOf(IModuleCatalog catalog, string? ns)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (ns is null)
        {
            return null;
        }

        ModuleManifest? best = null;
        var length = 0;
        foreach (var manifest in catalog.Manifests)
        {
            foreach (var root in RootsOf(catalog, manifest))
            {
                if (root.Length > length && ns.StartsWith(root, StringComparison.Ordinal))
                {
                    best = manifest;
                    length = root.Length;
                }
            }
        }

        return best;
    }

    /// <summary>The module and the manifest entity a CLR type is: a class named like an entity of the module whose root its namespace is under. Null when it is none.</summary>
    public static (ModuleManifest Module, ManifestEntity Entity)? Find(IModuleCatalog catalog, Type type)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(type);

        // A catalog never changes after it is built, so the answer for a type is kept: the recorder asks for every tracked entity of every save.
        return Resolved.GetValue(catalog, static _ => new ConcurrentDictionary<Type, (ModuleManifest, ManifestEntity)?>()).GetOrAdd(type, static (t, c) => Resolve(c, t), catalog);
    }

    private static (ModuleManifest Module, ManifestEntity Entity)? Resolve(IModuleCatalog catalog, Type type)
        => ModuleOf(catalog, type.Namespace) is { } module && module.Entities.FirstOrDefault(e => e.Name == type.Name) is { } entity ? (module, entity) : null;

    /// <summary>
    /// Classes in an assembly of an installed module that are named like an entity of that module but are under no installed module's root: they would be silently
    /// unaudited and unchecked, so they are reported. An assembly is the module's when its name is the root without the trailing dot, or that and one layer name (<c>Acme.Billing.Domain</c>); an application project such as <c>Acme.Billing.Reporting</c> is not.
    /// A class of the application's own assemblies is never looked at.
    /// </summary>
    public static IReadOnlyList<string> Misplaced(IModuleCatalog catalog, IEnumerable<Type> types)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(types);
        var problems = new List<string>();
        foreach (var type in types)
        {
            if (ModuleOf(catalog, type.Namespace) is not null || type.Assembly.GetName().Name is not { } assembly)
            {
                continue;
            }

            foreach (var manifest in catalog.Manifests)
            {
                if (manifest.Entities.All(e => e.Name != type.Name))
                {
                    continue;
                }

                var root = RootsOf(catalog, manifest).FirstOrDefault(r => InAssembly(assembly, r));
                if (root is not null)
                {
                    problems.Add($"{type.FullName} is named like the entity \"{type.Name}\" of the manifest of \"{manifest.Name}\" and is in the assembly {assembly}, but its namespace is not under the module root \"{root}\", so it would not be audited or checked against the manifest; move it to a namespace under \"{root}\" (for example {root}Domain)");
                    break;
                }
            }
        }

        return problems;
    }

    // The module's own assemblies: the root without its dot (a single-assembly module) or the root plus a layer name (Acme.Billing.Domain). An application project that merely
    // starts with the root (Acme.Billing.Reporting) is not the module's.
    private static bool InAssembly(string assembly, string root)
    {
        var name = root[..^1];
        return assembly.Equals(name, StringComparison.Ordinal) || Layers.Any(layer => assembly.Equals(name + "." + layer, StringComparison.Ordinal));
    }
}
