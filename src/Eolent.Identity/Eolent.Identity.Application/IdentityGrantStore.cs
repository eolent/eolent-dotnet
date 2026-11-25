using System;
using System.Collections.Frozen;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Tenants;

namespace Eolent.Identity.Application;

/// <summary>
/// The grants of the permission checker, from the roles and assignments of the identity module. Roles and grants belong to a tenant, so the query runs in the tenant of the check. A principal that is not
/// active (invited or disabled) holds nothing, and host-level grants are not part of this step (a host principal holds nothing here).
/// </summary>
public sealed class IdentityGrantStore : IGrantStore
{
    private readonly IIdentityStore _store;

    /// <summary>Creates the store.</summary>
    public IdentityGrantStore(IIdentityStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <inheritdoc />
    public async Task<Grants> GetGrantsAsync(Guid principalId, Guid? tenantId, CancellationToken cancellationToken)
    {
        if (tenantId is not { } tenant)
        {
            return Grants.None;
        }

        using var scope = AmbientTenantContext.Use(tenant);
        var effective = await _store.GetEffectiveGrantsAsync(principalId, cancellationToken).ConfigureAwait(false);
        return new Grants(effective.IsTenantAdministrator, effective.Permissions.ToFrozenSet(StringComparer.Ordinal));
    }
}
