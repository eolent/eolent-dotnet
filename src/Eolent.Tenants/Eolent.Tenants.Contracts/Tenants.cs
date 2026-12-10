using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Tenants.Contracts;

/// <summary>What another module learns about a tenant.</summary>
/// <param name="Id">The tenant id.</param>
/// <param name="Slug">The slug.</param>
/// <param name="Name">The display name.</param>
/// <param name="Suspended">Whether the tenant is suspended.</param>
public sealed record TenantSummary(Guid Id, string Slug, string Name, bool Suspended);

/// <summary>
/// The lookups other modules use instead of reading this module's tables (ADR 0009, rule 2). Tenants are host-level data, so the lookup needs no tenant context and returns any tenant.
/// </summary>
public interface ITenantLookup
{
    /// <summary>The most ids <see cref="GetManyAsync"/> accepts.</summary>
    public const int MaxItems = 200;

    /// <summary>One tenant by id, or null.</summary>
    Task<TenantSummary?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The tenants with these ids (at most <see cref="MaxItems"/>); an unknown id is left out.</summary>
    Task<IReadOnlyList<TenantSummary>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);
}

/// <summary>
/// How the e-mail address of the first administrator of a new tenant gets from the tenants module to the identity module without entering an event or the outbox: the address waits in a table of this
/// module until the identity module takes it and completes the hand-over, and at most the configured lifetime.
/// </summary>
public interface ITenantAdministratorHandover
{
    /// <summary>The address of the first administrator of the tenant, or null when none was given or it was already completed or expired.</summary>
    Task<string?> FindAsync(Guid tenantId, CancellationToken cancellationToken);

    /// <summary>Deletes the pending address of the tenant. Calling it again changes nothing.</summary>
    Task CompleteAsync(Guid tenantId, CancellationToken cancellationToken);
}

/// <summary>Whether somebody holds a tenant's administrator role (hub spec/permissions.md, section 2).</summary>
public enum TenantAdministratorState
{
    /// <summary>Nobody who is active or invited holds it: a host operator has to invite one.</summary>
    None,

    /// <summary>No active user holds it, and an invited one does.</summary>
    Invited,

    /// <summary>At least one active user holds it.</summary>
    Active,
}

/// <summary>
/// What the host operations that read tenants report about their administrators, answered by the module that holds the roles. It reads across tenants, so only a host operation may ask it, and it
/// returns no principal. A host without such a module registers none, and the tenants then say nothing about it.
/// </summary>
public interface ITenantAdministratorReport
{
    /// <summary>The state of each of these tenants (at most <see cref="ITenantLookup.MaxItems"/>) at the time of the call; every id asked about is in the answer.</summary>
    Task<IReadOnlyDictionary<Guid, TenantAdministratorState>> GetAsync(IReadOnlyCollection<Guid> tenantIds, CancellationToken cancellationToken);
}

/// <summary>The names and the data of the events of the module (no personal data: ids, slugs and names).</summary>
public static class TenantEvents
{
    /// <summary>A tenant was created.</summary>
    public const string Created = "tenants.tenant.created";

    /// <summary>A tenant was renamed or its slug changed.</summary>
    public const string Updated = "tenants.tenant.updated";

    /// <summary>A tenant was suspended.</summary>
    public const string Suspended = "tenants.tenant.suspended";

    /// <summary>A tenant was reactivated.</summary>
    public const string Reactivated = "tenants.tenant.reactivated";
}

/// <summary>The data of <see cref="TenantEvents.Created"/>.</summary>
/// <param name="TenantId">The tenant.</param>
/// <param name="Slug">Its slug.</param>
/// <param name="Name">Its name.</param>
/// <param name="HasAdministrator">Whether a first administrator was named: the address is read through <see cref="ITenantAdministratorHandover"/>.</param>
public sealed record TenantCreatedData(Guid TenantId, string Slug, string Name, bool HasAdministrator);

/// <summary>The data of <see cref="TenantEvents.Updated"/>.</summary>
/// <param name="TenantId">The tenant.</param>
/// <param name="Slug">Its slug now.</param>
/// <param name="Name">Its name now.</param>
public sealed record TenantUpdatedData(Guid TenantId, string Slug, string Name);

/// <summary>The data of <see cref="TenantEvents.Suspended"/> and <see cref="TenantEvents.Reactivated"/>.</summary>
/// <param name="TenantId">The tenant.</param>
public sealed record TenantStatusData(Guid TenantId);
