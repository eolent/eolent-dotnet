using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Health;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Data;

/// <summary>
/// Whether the database of <typeparamref name="TContext"/> answers and, for a relational provider, whether its schema is up to date with the application's migrations. A context without any migration (a development database made from the model) has none pending.
/// The cause of a failure goes to the log; the caller gets only a reason of <see cref="ReadinessReasons"/>.
/// </summary>
internal sealed partial class DatabaseReadinessCheck<TContext>(TContext context, ILogger<DatabaseReadinessCheck<TContext>> logger, ImportedTablesState<TContext>? imported = null, IBoundTenantProvider? boundTenants = null, ITenantDirectory? tenants = null) : IReadinessCheck
    where TContext : EolentDbContext
{
    public async Task<string?> CheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!await context.Database.CanConnectAsync(cancellationToken).ConfigureAwait(false))
            {
                LogUnreachable(logger);
                return ReadinessReasons.DatabaseUnreachable;
            }

            if (context.Database.IsRelational())
            {
                var pending = (await context.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false)).ToList();
                if (pending.Count > 0)
                {
                    LogPending(logger, pending.Count, pending[0]);
                    return ReadinessReasons.MigrationsPending;
                }
            }

            return await CheckBoundTenantsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
#pragma warning disable CA1031 // A readiness check reports every failure as "not ready" and logs it; it must not throw into the health endpoint.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogFailed(logger, exception);
            return ReadinessReasons.DatabaseUnreachable;
        }
    }

    // The tables of bound-tenant entities, which no migration covers, and the tenants they belong to (hub ADR 0017 and 0018). A context without such entities has nothing to check.
    private async Task<string?> CheckBoundTenantsAsync(CancellationToken cancellationToken)
    {
        var tables = context.Database.IsRelational() ? ImportedTables.Of(context) : [];
        if (tables.Count == 0)
        {
            return null;
        }

        foreach (var module in tables.Select(static t => (string)t.FindAnnotation(BoundTenantModelExtensions.Module)!.Value!).Distinct(StringComparer.Ordinal))
        {
            // Without a tenant directory there is nothing to ask.
            if (boundTenants?.BoundTenantOf(module) is not { } tenant || (tenants is not null && await tenants.FindByIdAsync(tenant, cancellationToken).ConfigureAwait(false) is null))
            {
                LogNoTenant(logger, module);
                return ReadinessReasons.NotReady;
            }
        }

        if (imported is { Passed: false })
        {
            if (await ImportedTables.FindProblemAsync(context, tables, cancellationToken).ConfigureAwait(false) is { } problem)
            {
                LogImported(logger, problem);
                return ReadinessReasons.NotReady;
            }

            imported.Passed = true;
        }

        return null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Not ready: the bound tenant of module {Module} does not exist.")]
    private static partial void LogNoTenant(ILogger logger, string module);

    [LoggerMessage(Level = LogLevel.Error, Message = "Not ready: the database is not as the model of the imported tables says: {Problem}.")]
    private static partial void LogImported(ILogger logger, string problem);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Not ready: the database does not answer.")]
    private static partial void LogUnreachable(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Not ready: {Count} migration(s) are pending, the first is {First}. Run the host with --migrate.")]
    private static partial void LogPending(ILogger logger, int count, string first);

    [LoggerMessage(Level = LogLevel.Error, Message = "Not ready: the readiness check of the database failed: the database could not be reached, or its migration history could not be read (a missing permission, say). The cause is in this entry's exception.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
