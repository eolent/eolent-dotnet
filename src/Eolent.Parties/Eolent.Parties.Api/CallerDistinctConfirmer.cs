using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Parties.Application;

namespace Eolent.Parties.Api;

/// <summary>Lets the caller confirm that two people with the same name are different humans when they hold <c>Parties.People.ConfirmDistinct</c> (PRD P3).</summary>
public sealed class CallerDistinctConfirmer : IDistinctConfirmer
{
    /// <summary>The permission that allows the confirmation.</summary>
    public const string Permission = "Parties.People.ConfirmDistinct";

    private readonly ICallerAccessor _caller;
    private readonly IPermissionChecker _permissions;

    /// <summary>Creates the confirmer; it lives as long as the request.</summary>
    public CallerDistinctConfirmer(ICallerAccessor caller, IPermissionChecker permissions)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(permissions);
        _caller = caller;
        _permissions = permissions;
    }

    /// <inheritdoc />
    public async Task<Guid?> ConfirmerAsync(CancellationToken cancellationToken)
    {
        var caller = _caller.Current;
        return caller is not null && await _permissions.HasAsync(caller, Permission, cancellationToken).ConfigureAwait(false) ? caller.Id : null;
    }
}
