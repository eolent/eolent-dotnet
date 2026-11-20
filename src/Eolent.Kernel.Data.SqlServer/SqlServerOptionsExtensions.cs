using System;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data.SqlServer;

/// <summary>Selects SQL Server, a tier 1 database of Eolent (docs/architecture.md, database tiers).</summary>
public static class SqlServerOptionsExtensions
{
    /// <summary>The table that records the applied migrations, the same name as for PostgreSQL so tooling treats both alike.</summary>
    public const string MigrationsHistoryTable = "__eolent_migrations";

    /// <summary>
    /// Uses SQL Server. <paramref name="migrationsAssembly"/> is the assembly that holds the application's migrations (the application
    /// owns them; modules ship only model configuration). Leave it null to use the assembly of the context.
    /// </summary>
    public static DbContextOptionsBuilder UseEolentSqlServer(this DbContextOptionsBuilder builder, string connectionString, string? migrationsAssembly = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(connectionString);
        return builder.UseSqlServer(connectionString, sql =>
        {
            sql.MigrationsHistoryTable(MigrationsHistoryTable);
            if (migrationsAssembly is not null)
            {
                sql.MigrationsAssembly(migrationsAssembly);
            }
        });
    }
}
