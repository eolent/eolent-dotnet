using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Tenants;
using Eolent.Tenants.Domain;

namespace Eolent.Tenants.Application;

/// <summary>The position after which the next page starts: the last item of the previous page.</summary>
/// <param name="CreatedAt">When the last item was created.</param>
/// <param name="Id">Its identifier, which breaks ties between items of the same instant.</param>
public sealed record TenantPosition(DateTimeOffset CreatedAt, Guid Id);

/// <summary>A page of a list, newest first.</summary>
/// <param name="Items">The items of the page, at most the limit.</param>
/// <param name="HasMore">Whether more items follow the last one.</param>
public sealed record TenantPage(IReadOnlyList<Tenant> Items, bool HasMore);

/// <summary>The persistence the use cases need. The Infrastructure layer implements it; the application layer knows nothing of the database.</summary>
public interface ITenantStore
{
    /// <summary>One tracked tenant, or null.</summary>
    Task<Tenant?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The tenants with these ids, not tracked.</summary>
    Task<IReadOnlyList<Tenant>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>The tenant with this slug (lower case), or null.</summary>
    Task<Tenant?> FindBySlugAsync(string slug, CancellationToken cancellationToken);

    /// <summary>The tenants whose slug or name contains the text, newest first, at most <paramref name="limit"/>, with the status filter.</summary>
    Task<IReadOnlyList<Tenant>> SearchAsync(string text, int limit, TenantStatus? status, CancellationToken cancellationToken);

    /// <summary>A page of tenants, newest first, after <paramref name="after"/> when given; <paramref name="status"/> filters when given.</summary>
    Task<TenantPage> ListAsync(int limit, TenantPosition? after, TenantStatus? status, CancellationToken cancellationToken);

    /// <summary>How many tenants have this status (all when null).</summary>
    Task<int> CountAsync(TenantStatus? status, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new tenant; the unit of work saves it.</summary>
    void Add(Tenant tenant);

    /// <summary>The released slug row for <paramref name="slug"/>, tracked, or null.</summary>
    Task<ReleasedSlug?> GetReleasedAsync(string slug, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new released slug.</summary>
    void AddReleased(ReleasedSlug released);

    /// <summary>Stops the row existing.</summary>
    void RemoveReleased(ReleasedSlug released);

    /// <summary>The pending administrator of a tenant, tracked, or null.</summary>
    Task<PendingAdministrator?> GetPendingAdministratorAsync(Guid tenantId, CancellationToken cancellationToken);

    /// <summary>Starts tracking a pending administrator.</summary>
    void AddPendingAdministrator(PendingAdministrator pending);

    /// <summary>Stops the row existing.</summary>
    void RemovePendingAdministrator(PendingAdministrator pending);

    /// <summary>The pending administrators created before <paramref name="before"/>, tracked.</summary>
    Task<IReadOnlyList<PendingAdministrator>> GetExpiredPendingAdministratorsAsync(DateTimeOffset before, CancellationToken cancellationToken);
}

/// <summary>Whether a slug is one the deployment keeps away from tenants (<c>TenancyOptions.ReservedLabels</c>, such as <c>api</c> or <c>www</c>).</summary>
public interface IReservedSlugs
{
    /// <summary>True when <paramref name="slug"/> is reserved.</summary>
    bool IsReserved(string slug);
}

/// <summary>Tells the tenant directory that a tenant changed, so no process serves a stale entry (the directory is added in the next step of the module).</summary>
public interface ITenantCacheInvalidator
{
    /// <summary>Drops what is cached for the tenant and for each of the slugs.</summary>
    void Invalidate(Guid tenantId, params string[] slugs);
}

/// <summary>Does nothing: the invalidator of a host that has no directory cache.</summary>
public sealed class NoTenantCacheInvalidator : ITenantCacheInvalidator
{
    /// <inheritdoc />
    public void Invalidate(Guid tenantId, params string[] slugs)
    {
    }
}
