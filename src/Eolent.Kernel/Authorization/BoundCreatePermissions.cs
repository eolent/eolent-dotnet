using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;

namespace Eolent.Kernel.Authorization;

/// <summary>
/// The permissions that create rows of a <c>boundTenant</c> entity (a <c>POST</c> on its collection). In any tenant but the module's bound tenant they pass no check, the tenant administrator's
/// included (spec/tenancy.md section 4), so no other tenant can write rows that the bound tenant would see. The checks refuse it and the access endpoint leaves it out; the grants and the effective permissions are unchanged,
/// so an administrator of another tenant can still put it into a role.
/// </summary>
internal sealed class BoundCreatePermissions
{
    // The manifests of a catalog never change, so the index is built once; the provider and the tenant belong to the scope that asks.
    private static readonly ConditionalWeakTable<IModuleCatalog, Dictionary<string, List<string>>> Index = [];

    private readonly Dictionary<string, List<string>> _modules;
    private readonly IBoundTenantProvider? _provider;
    private readonly ITenantContext? _tenant;

    private BoundCreatePermissions(Dictionary<string, List<string>> modules, IBoundTenantProvider? provider, ITenantContext? tenant)
    {
        _modules = modules;
        _provider = provider;
        _tenant = tenant;
    }

    /// <summary>Null when no module declares a create of a bound-tenant entity.</summary>
    public static BoundCreatePermissions? Of(IModuleCatalog catalog, IBoundTenantProvider? provider, ITenantContext? tenant)
    {
        var modules = Index.GetValue(catalog, Build);
        return modules.Count == 0 ? null : new BoundCreatePermissions(modules, provider, tenant);
    }

    private static Dictionary<string, List<string>> Build(IModuleCatalog catalog)
    {
        var modules = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var manifest in catalog.Manifests)
        {
            foreach (var (_, permission) in Creates(manifest))
            {
                (modules.TryGetValue(permission, out var names) ? names : modules[permission] = []).Add(manifest.Name);
            }
        }

        return modules;
    }

    /// <summary>The operations of <paramref name="manifest"/> that create rows of a bound-tenant entity, each with its permission.</summary>
    internal static IEnumerable<(ManifestOperation Operation, string Permission)> Creates(ModuleManifest manifest)
    {
        var bound = manifest.Entities.Where(static e => e.Tenancy == Tenancy.BoundTenant).Select(static e => e.Name).ToHashSet(StringComparer.Ordinal);
        return manifest.Operations
            .Where(o => o.Method == "POST" && !o.Path.Contains('{', StringComparison.Ordinal) && o.Entity is not null && bound.Contains(o.Entity) && o.Permission is not null)
            .Select(static o => (o, o.Permission!));
    }

    /// <summary>Whether <paramref name="permission"/> passes no check in the tenant the caller acts in.</summary>
    public bool Refuses(Caller caller, string permission)
    {
        if (!_modules.TryGetValue(permission, out var names))
        {
            return false;
        }

        var tenant = _tenant?.CurrentTenantId ?? caller.TenantId;
        return tenant is null || names.Any(name => _provider?.BoundTenantOf(name) != tenant);
    }
}
