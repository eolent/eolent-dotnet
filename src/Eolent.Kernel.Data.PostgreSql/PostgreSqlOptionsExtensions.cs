using System;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data.PostgreSql;

/// <summary>Selects PostgreSQL, the default database of Eolent (docs/architecture.md, database tiers).</summary>
public static class PostgreSqlOptionsExtensions
{
    /// <summary>The table that records the applied migrations. One per application database, named for Eolent so it never clashes with another tool's history.</summary>
    public const string MigrationsHistoryTable = "__eolent_migrations";

    /// <summary>
    /// Uses PostgreSQL through Npgsql. <paramref name="migrationsAssembly"/> is the assembly that holds the application's migrations
    /// (the application owns them; modules ship only model configuration). Leave it null to use the assembly of the context.
    /// </summary>
    public static DbContextOptionsBuilder UseEolentPostgreSql(this DbContextOptionsBuilder builder, string connectionString, string? migrationsAssembly = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(connectionString);
        return builder.UseNpgsql(connectionString, npgsql =>
        {
            npgsql.MigrationsHistoryTable(MigrationsHistoryTable);
            if (migrationsAssembly is not null)
            {
                npgsql.MigrationsAssembly(migrationsAssembly);
            }
        });
    }
}
