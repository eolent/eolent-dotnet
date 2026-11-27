using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Kernel.Tenants;

/// <summary>Whether a tenant's users can use tenant-scoped operations (spec/tenancy.md section 1).</summary>
public enum TenantStatus
{
    /// <summary>Normal use.</summary>
    Active,

    /// <summary>The data is kept, the tenant's users cannot use tenant-scoped operations; a host principal that may switch tenants still can.</summary>
    Suspended,
}

/// <summary>What resolution needs to know about a tenant.</summary>
/// <param name="Id">The immutable tenant id.</param>
/// <param name="Slug">The DNS label that selects the tenant by host name.</param>
/// <param name="Status">Active or suspended.</param>
/// <param name="Name">The tenant's display name, or null when the directory has none (GET /api/v1/me/access returns it as <c>tenantName</c> when it is known).</param>
public sealed record TenantInfo(Guid Id, string Slug, TenantStatus Status, string? Name = null);

/// <summary>Looks tenants up for resolution. The tenants module (D15) implements it; hosts without one can supply their own.</summary>
public interface ITenantDirectory
{
    /// <summary>Finds a tenant by id, or null.</summary>
    Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Finds a tenant by slug (already lower case), or null.</summary>
    Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken);
}

/// <summary>Settings of tenant resolution (spec/tenancy.md section 2).</summary>
public sealed class TenancyOptions
{
    /// <summary>The base domain of tenant host names: <c>acme.example.com</c> selects the tenant with slug <c>acme</c> when this is <c>example.com</c>. Null disables host-name resolution.</summary>
    public string? BaseDomain { get; set; }

    /// <summary>Labels that never select a tenant, for example <c>api</c> or <c>www</c>.</summary>
    public ICollection<string> ReservedLabels { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The tenant of a deployment that has exactly one: used when the token, header and host name name none. A deployment
    /// with more than one tenant must not set it. A host principal is bound to it only when it may switch tenants
    /// (spec/tenancy.md section 2, step 4); without that permission it gets <c>403 Eolent.Forbidden</c>, as when it names a tenant.
    /// </summary>
    public Guid? FixedTenantId { get; set; }
}
