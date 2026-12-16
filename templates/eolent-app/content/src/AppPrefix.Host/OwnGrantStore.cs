using System;
using System.Collections.Frozen;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
#if (!Single)
using Eolent.Kernel.Manifests;
#endif
using Microsoft.Extensions.Configuration;

namespace AppPrefix.Host;

/// <summary>
/// Where the grants of the application's own accounts come from. The accounts listed in <c>Accounts:Administrators</c> (their ids, the <c>sub</c> of their tokens) hold every permission: in a tenant as its
#if (Single)
/// administrator (the settings, the audit and every module's permissions). Everyone else holds nothing, so an operation that needs a permission answers 403 until you read what an account may do from your own
/// table (an account, its role, the permissions of the role). <c>tenantId</c> is always the built-in tenant's id (Eolent:Tenancy:BuiltInTenantId): a single deployment has no principal of the host.
#else
/// administrator, and at host level (<c>tenantId</c> null) every permission of scope host. Everyone else holds nothing, so an operation that needs a permission answers 403 until you read what an account may do
/// from your own table (an account of a tenant, its role, the permissions of the role).
#endif
/// appsettings.Development.json lists the account that docs/agents/run-locally.md mints a token for; appsettings.json lists nobody, and a deployment lists its first administrators only until your own grants exist.
/// </summary>
public sealed class OwnGrantStore : IGrantStore
{
    private readonly FrozenSet<Guid> _administrators;
#if (!Single)
    private readonly IPermissionCatalog _catalog;
#endif

    /// <summary>Reads the administrators from the configuration.</summary>
#if (Single)
    public OwnGrantStore(IConfiguration configuration)
#else
    public OwnGrantStore(IConfiguration configuration, IPermissionCatalog catalog)
#endif
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var ids = configuration.GetSection("Accounts:Administrators").Get<string[]>() ?? [];
        _administrators = ids.Select(static id => Guid.TryParse(id, out var parsed) ? parsed : throw new InvalidOperationException($"Accounts:Administrators holds '{id}', which is not an account id (a UUID).")).ToFrozenSet();
#if (!Single)
        ArgumentNullException.ThrowIfNull(catalog);
        _catalog = catalog;
#endif
    }

    /// <inheritdoc />
    public Task<Grants> GetGrantsAsync(Guid principalId, Guid? tenantId, CancellationToken cancellationToken)
    {
        if (!_administrators.Contains(principalId))
        {
            return Task.FromResult(Grants.None);
        }

#if (Single)
        return Task.FromResult(new Grants(true, FrozenSet<string>.Empty));
#else
        return Task.FromResult(tenantId is null
            ? new Grants(false, _catalog.Permissions.Where(static p => p.Scope == PermissionScope.Host).Select(static p => p.Name).ToFrozenSet(StringComparer.Ordinal))
            : new Grants(true, FrozenSet<string>.Empty));
#endif
    }
}
