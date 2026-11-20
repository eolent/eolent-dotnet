using System;
using Eolent.Kernel.Events;

namespace Eolent.Kernel.Tenants;

/// <summary>
/// The <see cref="IEventContextAccessor"/> that tenancy installs: the tenant of an event is the current tenant of the request, job or
/// delivery (<see cref="ITenantContext"/>), the actor is the one set with <see cref="AmbientEventContext.Use"/> (the system when none).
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
    public EventContext Current => _ambient.Current with { TenantId = _tenant.CurrentTenantId };
}
