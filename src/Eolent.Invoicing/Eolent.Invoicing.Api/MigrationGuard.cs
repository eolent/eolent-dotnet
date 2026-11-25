using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;

namespace Eolent.Invoicing.Api;

/// <summary>Lets only a host principal that holds <c>Invoicing.Migration.Resolve</c> (a permission of scope <c>host</c>) use the migration side.</summary>
public sealed class CallerMigrationGuard : IInvoicingMigrationGuard
{
    /// <summary>The permission of the migration side.</summary>
    public const string Permission = "Invoicing.Migration.Resolve";

    private readonly ICallerAccessor _caller;
    private readonly IPermissionChecker _permissions;

    /// <summary>Creates the guard; it lives as long as the request or the migration run.</summary>
    public CallerMigrationGuard(ICallerAccessor caller, IPermissionChecker permissions)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(permissions);
        _caller = caller;
        _permissions = permissions;
    }

    /// <inheritdoc />
    public async Task RequireAsync(CancellationToken cancellationToken)
    {
        var caller = _caller.Current ?? throw EolentException.Unauthenticated();
        if (!await _permissions.HasAsync(caller, Permission, cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Forbidden();
        }
    }
}
