using System;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data.SqlServer;

/// <summary>Selects SQL Server, a tier 1 database of Eolent (docs/architecture.md, database tiers).</summary>
public static class SqlServerOptionsExtensions
{
    /// <summary>The table that records the applied migrations, the same name as for PostgreSQL so tooling treats both alike.</summary>
    public const string MigrationsHistoryTable = "__eolent_migrations";

    /// <summary>How many times a transient failure is retried.</summary>
    public const int RetryCount = 3;

    /// <summary>
    /// Uses SQL Server. <paramref name="migrationsAssembly"/> is the assembly that holds the application's migrations (the application
    /// owns them; modules ship only model configuration). Leave it null to use the assembly of the context.
    /// A transient failure (a dropped connection, a deadlock, an Azure failover) is retried up to <see cref="RetryCount"/> times with a short growing delay unless <paramref name="retryOnTransientFailure"/> is false, so a request that would only have failed
    /// because of it succeeds. The retry repeats the whole save of a unit of work, which is one transaction, so nothing is half-done; a commit whose acknowledgement was lost may be repeated (see the note in AGENTS.md).
    /// </summary>
    public static DbContextOptionsBuilder UseEolentSqlServer(this DbContextOptionsBuilder builder, string connectionString, string? migrationsAssembly = null, bool retryOnTransientFailure = true)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(connectionString);
        return builder.UseSqlServer(connectionString, sql =>
        {
            sql.MigrationsHistoryTable(MigrationsHistoryTable);
            if (retryOnTransientFailure)
            {
                sql.EnableRetryOnFailure(RetryCount, TimeSpan.FromSeconds(2), errorNumbersToAdd: null);
            }

            if (migrationsAssembly is not null)
            {
                sql.MigrationsAssembly(migrationsAssembly);
            }
        });
    }
}
