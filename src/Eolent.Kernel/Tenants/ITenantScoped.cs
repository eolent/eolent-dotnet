using System;

namespace Eolent.Kernel.Tenants;

/// <summary>
/// An entity whose manifest <c>tenancy</c> is <c>tenantScoped</c>: every row belongs to exactly one tenant, set at creation from the
/// current tenant and immutable afterwards (spec/tenancy.md section 4). The data layer filters every query by it.
/// </summary>
public interface ITenantScoped
{
    /// <summary>The tenant the row belongs to. Set by the data layer when the row is added; never change it.</summary>
    Guid TenantId { get; set; }
}
