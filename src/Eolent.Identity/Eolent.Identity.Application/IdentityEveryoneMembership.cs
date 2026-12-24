using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Tenants;

namespace Eolent.Identity.Application;

/// <summary>
/// Who holds the built-in Everyone role (hub ADR 0038): every active user of the tenant, and nobody else. Read from this module's own principals, so it needs no external source and no cache: a deployment
/// whose grants come from an external source still answers the Everyone permissions here.
/// </summary>
public sealed class IdentityEveryoneMembership : IEveryoneMembership
{
    private readonly IIdentityStore _store;

    /// <summary>Creates the membership.</summary>
    public IdentityEveryoneMembership(IIdentityStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <inheritdoc />
    public async Task<bool> IsActiveUserAsync(Guid userId, Guid tenantId, CancellationToken cancellationToken)
    {
        // Roles and principals belong to a tenant, so the query runs in the tenant of the check.
        using var scope = AmbientTenantContext.Use(tenantId);
        return await _store.IsActiveUserAsync(userId, cancellationToken).ConfigureAwait(false);
    }
}
