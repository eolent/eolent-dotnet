using System;
using System.Collections.Frozen;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Tenants;

namespace Eolent.Identity.Application;

/// <summary>
/// The grants of the permission checker, from the roles and assignments of the identity module. Roles and grants belong to a tenant, so the query runs in the tenant of the check. A principal that is not
/// active (invited or disabled) holds nothing. A host principal (no tenant) holds what its host roles grant.
/// </summary>
public sealed class IdentityGrantStore : IGrantStore
{
    private readonly IIdentityStore _store;
    private readonly IHostStore _host;
    private readonly IPermissionCatalog _catalog;

    /// <summary>Creates the store.</summary>
    public IdentityGrantStore(IIdentityStore store, IHostStore host, IPermissionCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(catalog);
        _store = store;
        _host = host;
        _catalog = catalog;
    }

    /// <inheritdoc />
    public async Task<Grants> GetGrantsAsync(Guid principalId, Guid? tenantId, CancellationToken cancellationToken)
    {
        if (tenantId is not { } tenant)
        {
            // A host operator: the permissions of its host roles; the host administrator holds every host permission that the installed modules declare, computed here and not stored.
            var hostGrants = await _host.GetEffectiveGrantsAsync(principalId, cancellationToken).ConfigureAwait(false);
            var permissions = hostGrants.IsTenantAdministrator
                ? hostGrants.Permissions.Concat(_catalog.Permissions.Where(static p => p.Scope == PermissionScope.Host).Select(static p => p.Name)).ToFrozenSet(StringComparer.Ordinal)
                : hostGrants.Permissions.ToFrozenSet(StringComparer.Ordinal);
            return new Grants(false, permissions);
        }

        using var scope = AmbientTenantContext.Use(tenant);
        var effective = await _store.GetEffectiveGrantsAsync(principalId, cancellationToken).ConfigureAwait(false);
        return new Grants(effective.IsTenantAdministrator, effective.Permissions.ToFrozenSet(StringComparer.Ordinal));
    }
}
