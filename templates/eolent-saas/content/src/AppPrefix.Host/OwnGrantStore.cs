using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;

namespace AppPrefix.Host;

/// <summary>
/// Where the grants of the application's own accounts come from. This one grants nothing, so every operation that needs a permission answers 403 until you replace it: read what an account may do from your own table
/// (an account of a tenant, its role, the permissions of the role), answering <see cref="Grants.None" /> for nobody, and <c>tenantId</c> null for a principal of the host.
/// </summary>
public sealed class OwnGrantStore : IGrantStore
{
    /// <inheritdoc />
    public Task<Grants> GetGrantsAsync(Guid principalId, Guid? tenantId, CancellationToken cancellationToken) => Task.FromResult(Grants.None);
}
