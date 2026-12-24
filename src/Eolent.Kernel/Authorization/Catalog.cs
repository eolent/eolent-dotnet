using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;

namespace Eolent.Kernel.Authorization;

/// <summary>A permission as a module's manifest declares it.</summary>
/// <param name="Name">The permission name, for example <c>Identity.Users.Create</c>.</param>
/// <param name="Scope">Who can hold it: a tenant principal or only a host principal.</param>
/// <param name="Parent">The parent in the same module, which groups permissions and grants nothing.</param>
/// <param name="Module">The manifest name of the declaring module.</param>
/// <param name="HeldByEveryone">Every active user of the tenant holds it through the built-in Everyone role (spec/permissions.md section 2).</param>
public sealed record PermissionInfo(string Name, PermissionScope Scope, string? Parent, string Module, bool HeldByEveryone = false);

/// <summary>A feature as a module's manifest declares it.</summary>
/// <param name="Name">The feature name.</param>
/// <param name="ValueType">Boolean, integer or string.</param>
/// <param name="Default">The manifest default, or null when the manifest has none.</param>
/// <param name="Module">The manifest name of the declaring module.</param>
public sealed record FeatureInfo(string Name, ManifestValueType ValueType, JsonElement? Default, string Module);

/// <summary>The permissions and features of the installed modules, read from their manifests (spec/permissions.md sections 1 and 3).</summary>
public interface IPermissionCatalog
{
    /// <summary>Every declared permission.</summary>
    IReadOnlyCollection<PermissionInfo> Permissions { get; }

    /// <summary>Every declared feature.</summary>
    IReadOnlyCollection<FeatureInfo> Features { get; }

    /// <summary>The declared permission with this name, or null: a permission that is not declared does not exist.</summary>
    PermissionInfo? FindPermission(string name);

    /// <summary>The declared feature with this name, or null.</summary>
    FeatureInfo? FindFeature(string name);

    /// <summary>Every permission with scope <c>tenant</c>: what the tenant administrator role holds (computed, not stored).</summary>
    IReadOnlySet<string> TenantPermissions { get; }

    /// <summary>Every tenant permission whose declaration sets <c>heldByEveryone</c>: what the built-in Everyone role holds (computed, not stored). The manifest checks have refused any other. An implementation of your own that does not override it has no Everyone permissions.</summary>
    IReadOnlySet<string> EveryonePermissions => FrozenSet<string>.Empty;

    /// <summary>
    /// The permissions below a group at any depth (children, grandchildren and so on) whose scope suits <paramref name="scope"/>, for the interface that
    /// expands a group grant into one grant per permission. The group itself is not included.
    /// </summary>
    IReadOnlyList<string> Below(string group, PermissionScope scope);
}

internal sealed class PermissionCatalog : IPermissionCatalog
{
    private readonly Dictionary<string, PermissionInfo> _permissions;
    private readonly Dictionary<string, FeatureInfo> _features;

    public PermissionCatalog(IModuleCatalog modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        _permissions = modules.Manifests.SelectMany(static m => m.Permissions.Select(p => new PermissionInfo(p.Name, p.Scope, p.Parent, m.Name, p.HeldByEveryone)))
            .ToDictionary(static p => p.Name, StringComparer.Ordinal);
        _features = modules.Manifests.SelectMany(static m => m.Features.Select(f => new FeatureInfo(f.Name, f.ValueType, f.Default, m.Name)))
            .ToDictionary(static f => f.Name, StringComparer.Ordinal);
        TenantPermissions = _permissions.Values.Where(static p => p.Scope == PermissionScope.Tenant).Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
        EveryonePermissions = _permissions.Values.Where(static p => p.Scope == PermissionScope.Tenant && p.HeldByEveryone).Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
    }

    public IReadOnlyCollection<PermissionInfo> Permissions => _permissions.Values;

    public IReadOnlyCollection<FeatureInfo> Features => _features.Values;

    public IReadOnlySet<string> TenantPermissions { get; }

    public IReadOnlySet<string> EveryonePermissions { get; }

    public PermissionInfo? FindPermission(string name) => _permissions.GetValueOrDefault(name);

    public FeatureInfo? FindFeature(string name) => _features.GetValueOrDefault(name);

    public IReadOnlyList<string> Below(string group, PermissionScope scope)
    {
        var result = new List<string>();
        var pending = new Queue<string>([group]);
        var seen = new HashSet<string>(StringComparer.Ordinal) { group };
        while (pending.Count > 0)
        {
            var current = pending.Dequeue();
            foreach (var child in _permissions.Values.Where(p => p.Parent == current && seen.Add(p.Name)).OrderBy(static p => p.Name, StringComparer.Ordinal))
            {
                pending.Enqueue(child.Name);
                // A host permission is skipped for a tenant role; the group's descendants are still searched through it.
                if (scope == PermissionScope.Host || child.Scope == PermissionScope.Tenant)
                {
                    result.Add(child.Name);
                }
            }
        }

        return result;
    }
}
