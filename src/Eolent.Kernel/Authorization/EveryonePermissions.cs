using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Kernel.Authorization;

/// <summary>
/// The permissions that a manifest may declare with <c>heldByEveryone</c>, so that every active user of a tenant holds them through the built-in Everyone role (hub ADR 0038). The list is the one in
/// <c>spec/permissions.md</c> section 2: adding a permission is a change to that contract, made in a hub pull request first. A manifest that sets the property on any other permission is refused when it is loaded.
/// </summary>
public static class EveryonePermissions
{
    /// <summary>The names of the people of a tenant, for picking one.</summary>
    public const string PeopleRead = "Identity.People.Read";

    /// <summary>The list of the spec. Keep it equal to the spec's.</summary>
    public static IReadOnlySet<string> Allowed { get; } = new[] { PeopleRead }.ToFrozenSet(StringComparer.Ordinal);
}

/// <summary>
/// Says whether a user is an active user of a tenant, which is all that the built-in Everyone role asks (hub ADR 0038): an invited or a disabled user holds nothing through it. The identity module implements it
/// over its own principals. It is asked by the permission checker itself, not through <see cref="IGrantStore"/>, so that a deployment whose grants come from an external source still answers the Everyone
/// permissions locally, with no call to that source. A host without an implementation has no Everyone role: nobody holds it.
/// </summary>
public interface IEveryoneMembership
{
    /// <summary>Whether <paramref name="userId"/> is an active user of <paramref name="tenantId"/>.</summary>
    Task<bool> IsActiveUserAsync(Guid userId, Guid tenantId, CancellationToken cancellationToken);
}

/// <summary>An in-memory <see cref="IEveryoneMembership"/> for tests, samples and development.</summary>
public sealed class InMemoryEveryoneMembership : IEveryoneMembership
{
    private readonly ConcurrentDictionary<(Guid User, Guid Tenant), bool> _active = new();

    /// <summary>Marks the user as active in the tenant.</summary>
    public void Activate(Guid userId, Guid tenantId) => _active[(userId, tenantId)] = true;

    /// <summary>Marks the user as not active (invited, disabled or unknown) in the tenant.</summary>
    public void Deactivate(Guid userId, Guid tenantId) => _active.TryRemove((userId, tenantId), out _);

    /// <inheritdoc />
    public Task<bool> IsActiveUserAsync(Guid userId, Guid tenantId, CancellationToken cancellationToken)
        => Task.FromResult(_active.ContainsKey((userId, tenantId)));
}
