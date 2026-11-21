using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Kernel.Authorization;

/// <summary>What a principal was granted in a tenant (or at host level).</summary>
/// <param name="IsTenantAdministrator">The principal holds the built-in tenant administrator role. Meaningful for users only.</param>
/// <param name="Permissions">The permissions granted through ordinary roles (or, for an agent, granted to the agent explicitly).</param>
public sealed record Grants(bool IsTenantAdministrator, IReadOnlySet<string> Permissions)
{
    /// <summary>No role, no permission.</summary>
    public static Grants None { get; } = new(false, FrozenSet<string>.Empty);
}

/// <summary>
/// Where grants are stored. The identity module (D14) implements it over its roles and role assignments; roles and grants belong to a tenant,
/// host roles to no tenant (spec/permissions.md section 2).
/// </summary>
public interface IGrantStore
{
    /// <summary>The grants of a principal in a tenant, or at host level when <paramref name="tenantId"/> is null.</summary>
    Task<Grants> GetGrantsAsync(Guid principalId, Guid? tenantId, CancellationToken cancellationToken);
}

/// <summary>An in-memory <see cref="IGrantStore"/> for tests, samples and development.</summary>
public sealed class InMemoryGrantStore : IGrantStore
{
    private readonly ConcurrentDictionary<(Guid Principal, Guid? Tenant), Grants> _grants = new();

    /// <summary>Sets the grants of a principal in a tenant (null for host level), replacing earlier ones.</summary>
    public void Set(Guid principalId, Guid? tenantId, bool isTenantAdministrator, params string[] permissions)
        => _grants[(principalId, tenantId)] = new Grants(isTenantAdministrator, permissions.ToFrozenSet(StringComparer.Ordinal));

    /// <summary>Removes the grants of a principal in a tenant.</summary>
    public void Remove(Guid principalId, Guid? tenantId) => _grants.TryRemove((principalId, tenantId), out _);

    /// <inheritdoc />
    public Task<Grants> GetGrantsAsync(Guid principalId, Guid? tenantId, CancellationToken cancellationToken)
        => Task.FromResult(_grants.GetValueOrDefault((principalId, tenantId), Grants.None));
}
