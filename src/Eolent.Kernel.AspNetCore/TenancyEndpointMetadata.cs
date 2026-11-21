using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Manifests;

namespace Eolent.Kernel.AspNetCore;

/// <summary>
/// Declares the <c>x-eolent-tenancy</c> of an endpoint (spec/api-conventions.md). An endpoint without it is
/// <see cref="Tenancy.TenantScoped"/>, the safe default: it needs a resolved, active tenant.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class EolentTenancyAttribute : Attribute
{
    /// <summary>Creates the attribute.</summary>
    public EolentTenancyAttribute(Tenancy tenancy) => Tenancy = tenancy;

    /// <summary>The tenancy of the operation.</summary>
    public Tenancy Tenancy { get; }
}

/// <summary>
/// Decides whether a host principal holds the permission to switch tenants (<c>Tenants.Tenants.Switch</c>, spec/permissions.md).
/// With none registered nobody may switch, so a host principal naming a tenant gets <c>403 Eolent.Forbidden</c>, until the permission system (D9) registers one.
/// </summary>
public interface ITenantSwitchPolicy
{
    /// <summary>True when <paramref name="principal"/> may act within a tenant it names.</summary>
    Task<bool> CanSwitchTenantsAsync(ClaimsPrincipal principal, CancellationToken cancellationToken);
}
