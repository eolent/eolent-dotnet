using System;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data.PostgreSql;

/// <summary>Selects PostgreSQL, the default database of Eolent (docs/architecture.md, database tiers).</summary>
public static class PostgreSqlOptionsExtensions
{
    /// <summary>The table that records the applied migrations. One per application database, named for Eolent so it never clashes with another tool's history.</summary>
    public const string MigrationsHistoryTable = "__eolent_migrations";

    /// <summary>How many times a transient failure is retried.</summary>
    public const int RetryCount = 3;

    /// <summary>
    /// Uses PostgreSQL through Npgsql. <paramref name="migrationsAssembly"/> is the assembly that holds the application's migrations
    /// (the application owns them; modules ship only model configuration). Leave it null to use the assembly of the context.
    /// A transient failure (a dropped connection, a deadlock, a failover) is retried up to <see cref="RetryCount"/> times with a short growing delay unless <paramref name="retryOnTransientFailure"/> is false, so a request that would only have failed
    /// because of it succeeds. The retry repeats the whole save of a unit of work, which is one transaction, so nothing is half-done; a commit whose acknowledgement was lost may be repeated (see the note in AGENTS.md).
    /// </summary>
    public static DbContextOptionsBuilder UseEolentPostgreSql(this DbContextOptionsBuilder builder, string connectionString, string? migrationsAssembly = null, bool retryOnTransientFailure = true)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(connectionString);
        return builder.UseNpgsql(connectionString, npgsql =>
        {
            npgsql.MigrationsHistoryTable(MigrationsHistoryTable);
            if (retryOnTransientFailure)
            {
                npgsql.EnableRetryOnFailure(RetryCount, TimeSpan.FromSeconds(2), errorCodesToAdd: null);
            }

            if (migrationsAssembly is not null)
            {
                npgsql.MigrationsAssembly(migrationsAssembly);
            }
        });
    }
}
