using System;
using Eolent.Kernel.Events;

namespace Eolent.Kernel.Tenants;

/// <summary>
/// The <see cref="IEventContextAccessor"/> that tenancy installs: the tenant of an event is the current tenant of the request, job or
/// delivery (<see cref="ITenantContext"/>) when one is established (so a job that runs for tenant B inside a scope of tenant A must switch the
/// tenant context itself, with <see cref="AmbientTenantContext.Use"/>, and not only the event context) and otherwise the tenant set with <see cref="AmbientEventContext.Use"/>, the actor is the one set with <see cref="AmbientEventContext.Use"/> (the system when none).
/// </summary>
public sealed class TenantAwareEventContext : IEventContextAccessor
{
    private readonly ITenantContext _tenant;
    private readonly AmbientEventContext _ambient = new();

    /// <summary>Creates the accessor.</summary>
    public TenantAwareEventContext(ITenantContext tenant)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        _tenant = tenant;
    }

    /// <inheritdoc />
    public EventContext Current
    {
        get
        {
            // The tenant context decides when it has a tenant; otherwise a tenant set explicitly with AmbientEventContext.Use stays.
            var ambient = _ambient.Current;
            var tenant = _tenant.CurrentTenantId;
            return tenant is null ? ambient : ambient with { TenantId = tenant };
        }
    }
}
