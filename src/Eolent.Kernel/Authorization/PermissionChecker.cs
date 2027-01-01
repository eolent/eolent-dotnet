using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;

namespace Eolent.Kernel.Authorization;

/// <summary>Settings of authorization.</summary>
public sealed class AuthorizationOptions
{
    /// <summary>
    /// How long a caller's effective permissions are cached. A change of grants must take effect within 60 seconds (spec/permissions.md section 2), so
    /// the value must be at most 60 seconds; the default is 30.
    /// </summary>
    public TimeSpan CacheDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Whether the host-level grants of a host principal may include permissions with scope <c>tenant</c>, which then pass in every tenant the principal acts within (by <c>Tenants.Tenants.Switch</c>). Off by default:
    /// a host principal then holds host permissions only, and an operator who switches into a tenant can use only what host permissions allow. The conformance fixtures assume an operator that can read a tenant's data
    /// (a host-level role that names those tenant permissions), so a deployment that wants operators to work inside tenants turns it on. Only host-level roles count, which no tenant administrator manages; grants
    /// stored for a tenant never apply to a host principal.
    /// </summary>
    public bool HostPrincipalsMayHoldTenantPermissions { get; set; }
}

/// <summary>Decides what a caller may do (spec/permissions.md sections 1 and 2).</summary>
public interface IPermissionChecker
{
    /// <summary>
    /// Every permission the caller holds in its tenant: for a user the union of the grants of its roles, or every tenant permission for the tenant administrator;
    /// for a host principal its host grants; for an agent the intersection of the permissions of the user it acts for and what was explicitly granted to the agent.
    /// A tenant principal never holds a host permission.
    /// </summary>
    Task<IReadOnlySet<string>> GetEffectivePermissionsAsync(Caller caller, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the caller holds <paramref name="permission"/> (an exact match: a parent grants nothing for its children, nor a child for its parent).
    /// </summary>
    /// <exception cref="InvalidOperationException">The permission is not declared by any installed module: checking it is an error.</exception>
    Task<bool> HasAsync(Caller caller, string permission, CancellationToken cancellationToken);

    /// <summary>
    /// <paramref name="permissions"/> without those that pass no check in the tenant the caller acts in (the create of a <c>boundTenant</c> entity outside the module's bound tenant): what the access
    /// endpoint lists, so that a screen offers nothing that would be refused. The effective permissions themselves are unchanged: such a permission can still be put into a role.
    /// </summary>
    IReadOnlySet<string> Usable(Caller caller, IReadOnlySet<string> permissions) => permissions;

    /// <summary>Throws <c>403 Eolent.Forbidden</c> (the code does not name the permission) unless the caller holds <paramref name="permission"/>.</summary>
    Task RequireAsync(Caller caller, string permission, CancellationToken cancellationToken);
}

/// <summary>The cache of effective permissions, shared by all requests.</summary>
internal sealed class EffectivePermissionCache
{
    private const int SweepThreshold = 1000;

    public ConcurrentDictionary<(PrincipalKind Kind, Guid Id, Guid? Tenant, Guid? OnBehalfOf), (DateTimeOffset Expires, IReadOnlySet<string> Permissions)> Entries { get; } = new();

    /// <summary>
    /// Drops the expired entries once the cache has grown, at most once per <paramref name="interval"/>: a sweep walks the whole cache, so it must not run on
    /// every miss when many callers are active and nothing has expired yet.
    /// </summary>
    public void SweepIfLarge(DateTimeOffset now, TimeSpan interval)
    {
        if (Entries.Count < SweepThreshold)
        {
            return;
        }

        var last = Interlocked.Read(ref _lastSweepTicks);
        if (now.UtcTicks - last < interval.Ticks || Interlocked.CompareExchange(ref _lastSweepTicks, now.UtcTicks, last) != last)
        {
            return;
        }

        foreach (var (key, value) in Entries)
        {
            if (value.Expires <= now)
            {
                Entries.TryRemove(key, out _);
            }
        }
    }

    private long _lastSweepTicks;
}

internal sealed class PermissionChecker : IPermissionChecker
{
    private readonly IPermissionCatalog _catalog;
    private readonly IGrantStore _grants;
    private readonly EffectivePermissionCache _cache;
    private readonly AuthorizationOptions _options;
    private readonly TimeProvider _time;
    private readonly IEveryoneMembership? _everyone;
    private readonly BoundCreatePermissions? _bound;

    public PermissionChecker(IPermissionCatalog catalog, IGrantStore grants, EffectivePermissionCache cache, AuthorizationOptions options, TimeProvider time, IEveryoneMembership? everyone = null,
        IModuleCatalog? modules = null, IBoundTenantProvider? boundTenants = null, ITenantContext? tenant = null)
    {
        _bound = modules is null ? null : BoundCreatePermissions.Of(modules, boundTenants, tenant);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(grants);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _catalog = catalog;
        _grants = grants;
        _cache = cache;
        _options = options;
        _time = time;
        _everyone = everyone;
    }

    public async Task<IReadOnlySet<string>> GetEffectivePermissionsAsync(Caller caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        // A host principal's permissions do not depend on the tenant it acts in, so it has one entry however many tenants it switches into.
        var key = CacheKey(caller);
        var now = _time.GetUtcNow();
        IReadOnlySet<string> permissions;
        if (_cache.Entries.TryGetValue(key, out var cached) && cached.Expires > now)
        {
            permissions = cached.Permissions;
        }
        else
        {
            permissions = await ComputeAsync(caller, cancellationToken).ConfigureAwait(false);
            _cache.Entries[key] = (now + _options.CacheDuration, permissions);
            _cache.SweepIfLarge(now, _options.CacheDuration);
        }

        // The Everyone role is never cached: whether the user is active is asked on every call, so a user disabled a moment ago holds nothing from it at once.
        return await WithEveryoneAsync(caller, permissions, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlySet<string>> WithEveryoneAsync(Caller caller, IReadOnlySet<string> permissions, CancellationToken cancellationToken)
    {
        if (_everyone is null || _catalog.EveryonePermissions.Count == 0 || caller.TenantId is not { } tenant)
        {
            return permissions;
        }

        switch (caller.Kind)
        {
            case PrincipalKind.User when await _everyone.IsActiveUserAsync(caller.Id, tenant, cancellationToken).ConfigureAwait(false):
                return new HashSet<string>(permissions, StringComparer.Ordinal).Also(_catalog.EveryonePermissions);

            case PrincipalKind.Agent when caller.OnBehalfOf is { } user && await _everyone.IsActiveUserAsync(user, tenant, cancellationToken).ConfigureAwait(false):
            {
                // Never the role itself: only what was granted to the agent explicitly.
                var agentGrants = await _grants.GetGrantsAsync(caller.Id, tenant, cancellationToken).ConfigureAwait(false);
                return new HashSet<string>(permissions, StringComparer.Ordinal).Also(TenantOnly(agentGrants.Permissions).Where(_catalog.EveryonePermissions.Contains));
            }

            default:
                return permissions;
        }
    }

    public IReadOnlySet<string> Usable(Caller caller, IReadOnlySet<string> permissions)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(permissions);
        return _bound is null ? permissions : permissions.Where(p => !_bound.Refuses(caller, p)).ToHashSet(StringComparer.Ordinal);
    }

    public async Task<bool> HasAsync(Caller caller, string permission, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentException.ThrowIfNullOrEmpty(permission);
        if (_catalog.FindPermission(permission) is null)
        {
            throw new InvalidOperationException($"The permission \"{permission}\" is not declared by any installed module, so it does not exist and cannot be checked.");
        }

        if (_bound?.Refuses(caller, permission) == true)
        {
            return false;
        }

        // An Everyone permission is answered here, without the grant store: a deployment whose grants come from an external source then passes it with that source down (spec/permissions.md section 2).
        if (_catalog.EveryonePermissions.Contains(permission))
        {
            if (await HoldsThroughEveryoneAsync(caller, permission, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        return (await GetEffectivePermissionsAsync(caller, cancellationToken).ConfigureAwait(false)).Contains(permission);
    }

    public async Task RequireAsync(Caller caller, string permission, CancellationToken cancellationToken)
    {
        if (!await HasAsync(caller, permission, cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Forbidden();
        }
    }

    // Whether the caller holds an Everyone permission by that role alone: an active user does; an agent only when the user it acts for is active and the permission was granted to the agent explicitly (an agent is
    // never given the role). A false answer is not a refusal: the grants may still give the permission.
    private async Task<bool> HoldsThroughEveryoneAsync(Caller caller, string permission, CancellationToken cancellationToken)
    {
        if (_everyone is null || caller.TenantId is not { } tenant)
        {
            return false;
        }

        switch (caller.Kind)
        {
            case PrincipalKind.User:
                return await _everyone.IsActiveUserAsync(caller.Id, tenant, cancellationToken).ConfigureAwait(false);

            case PrincipalKind.Agent when caller.OnBehalfOf is { } user:
            {
                if (!await _everyone.IsActiveUserAsync(user, tenant, cancellationToken).ConfigureAwait(false))
                {
                    return false;
                }

                var agentGrants = await _grants.GetGrantsAsync(caller.Id, tenant, cancellationToken).ConfigureAwait(false);
                return TenantOnly(agentGrants.Permissions).Contains(permission);
            }

            default:
                return false;
        }
    }

    private async Task<IReadOnlySet<string>> ComputeAsync(Caller caller, CancellationToken cancellationToken)
    {
        switch (caller.Kind)
        {
            case PrincipalKind.Host:
            {
                // Host roles live outside every tenant; a host principal acting in a tenant still holds only its host-level grants: host permissions, and tenant permissions only when the deployment allows it.
                var grants = await _grants.GetGrantsAsync(caller.Id, null, cancellationToken).ConfigureAwait(false);
                return _options.HostPrincipalsMayHoldTenantPermissions ? Declared(grants.Permissions) : HostOnly(grants.Permissions);
            }

            case PrincipalKind.User:
                return await ForUserAsync(caller.Id, RequireTenant(caller), cancellationToken).ConfigureAwait(false);

            case PrincipalKind.Agent:
            {
                var tenant = RequireTenant(caller);
                var user = caller.OnBehalfOf ?? throw new InvalidOperationException("An agent caller names the user it acts for.");
                var userPermissions = await ForUserAsync(user, tenant, cancellationToken).ConfigureAwait(false);

                // An agent is never an administrator, whatever its grants say: only what was explicitly granted to it counts, and never more than the user holds.
                var agentGrants = await _grants.GetGrantsAsync(caller.Id, tenant, cancellationToken).ConfigureAwait(false);
                return TenantOnly(agentGrants.Permissions).Intersect(userPermissions, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
            }

            default:
                return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    private async Task<IReadOnlySet<string>> ForUserAsync(Guid userId, Guid tenant, CancellationToken cancellationToken)
    {
        var grants = await _grants.GetGrantsAsync(userId, tenant, cancellationToken).ConfigureAwait(false);

        // The administrator's set is computed from the installed modules at check time, so a permission an upgrade adds reaches administrators without a grant.
        IReadOnlySet<string> held = grants.IsTenantAdministrator ? new HashSet<string>(_catalog.TenantPermissions, StringComparer.Ordinal) : TenantOnly(grants.Permissions);

        // The Everyone role is not part of this cached set: GetEffectivePermissionsAsync adds it on every call.
        return held;
    }

    private static (PrincipalKind Kind, Guid Id, Guid? Tenant, Guid? OnBehalfOf) CacheKey(Caller caller)
        => (caller.Kind, caller.Id, caller.Kind == PrincipalKind.Host ? null : caller.TenantId, caller.OnBehalfOf);

    private static Guid RequireTenant(Caller caller)
        => caller.TenantId ?? throw new InvalidOperationException($"A {caller.Kind} caller acts in a tenant; none is set.");

    // A name that no installed module declares is no permission, whoever's grant it is.
    private HashSet<string> Declared(IEnumerable<string> names)
        => names.Where(n => _catalog.FindPermission(n) is not null).ToHashSet(StringComparer.Ordinal);

    // A host principal holds host permissions only, the mirror of TenantOnly: a tenant permission stored as a host grant never passes, so it cannot be used in any tenant a host principal switches into.
    private HashSet<string> HostOnly(IEnumerable<string> names)
        => names.Where(n => _catalog.FindPermission(n) is { Scope: PermissionScope.Host }).ToHashSet(StringComparer.Ordinal);

    // A tenant principal never holds a host permission, even if a grant for one exists in the store.
    private HashSet<string> TenantOnly(IEnumerable<string> names)
        => names.Where(n => _catalog.FindPermission(n) is { Scope: PermissionScope.Tenant }).ToHashSet(StringComparer.Ordinal);
}

internal static class HashSetExtensions
{
    public static HashSet<string> Also(this HashSet<string> set, IEnumerable<string> more)
    {
        set.UnionWith(more);
        return set;
    }
}
