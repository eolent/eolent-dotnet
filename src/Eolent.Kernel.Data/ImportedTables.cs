using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Eolent.Kernel.Data;

/// <summary>That the checks of the imported tables passed once: the other application's later changes are drift that shows as errors of the requests, not a reason to take the host out of service.</summary>
internal sealed class ImportedTablesState<TContext>
{
    public bool Passed { get; set; }
}

/// <summary>
/// Whether the tables of the bound-tenant entities are as the model says (hub ADR 0018, decision 12): the tables and columns are there, no index of theirs is marked invalid by the database (a unique
/// index that was not built does not keep the identifiers apart), and no row is without an identifier. The migrations do not cover these tables. Extra columns are fine. A part of the database's
/// readiness check.
/// </summary>
internal static class ImportedTables
{
    /// <summary>The entity types of bound-tenant tables.</summary>
    public static List<IEntityType> Of(DbContext context)
        => context.Model.GetEntityTypes().Where(static e => e.FindAnnotation(BoundTenantModelExtensions.Module) is not null && e.GetTableName() is not null).ToList();

    public static async Task<string?> FindProblemAsync(DbContext context, List<IEntityType> tables, CancellationToken cancellationToken)
    {
        var sqlServer = context.Database.ProviderName?.Contains("SqlServer", StringComparison.Ordinal) == true;
        var sql = context.GetService<ISqlGenerationHelper>();
        await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var type in tables)
            {
                var (schema, table) = (type.GetSchema(), type.GetTableName()!);
                var name = schema is null ? table : schema + "." + table;
                var where = " WHERE table_schema = COALESCE(@schema, " + (sqlServer ? "SCHEMA_NAME()" : "current_schema()") + ") AND table_name = @table";
                var columns = await ReadAsync(context, "SELECT column_name FROM information_schema.columns" + where, schema, table, cancellationToken).ConfigureAwait(false);
                if (columns.Count == 0)
                {
                    return $"the table {name} is missing (or the application may not read it)";
                }

                var store = StoreObjectIdentifier.Table(table, schema);
                // xmin is a system column of PostgreSQL, which the catalog of columns does not list.
                var missing = type.GetProperties().Select(p => p.GetColumnName(store)).FirstOrDefault(c => c is not null && !(c == "xmin" && !sqlServer) && !columns.Contains(c, StringComparer.Ordinal));
                if (missing is not null)
                {
                    return $"the column {name}.{missing} is missing";
                }

                var invalid = sqlServer
                    ? "SELECT i.name FROM sys.indexes i JOIN sys.objects o ON o.object_id = i.object_id WHERE i.is_disabled = 1 AND o.name = @table AND SCHEMA_NAME(o.schema_id) = COALESCE(@schema, SCHEMA_NAME())"
                    : "SELECT c.relname FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid JOIN pg_class t ON t.oid = i.indrelid JOIN pg_namespace n ON n.oid = t.relnamespace WHERE NOT i.indisvalid AND t.relname = @table AND n.nspname = COALESCE(@schema, current_schema())";
                if ((await ReadAsync(context, invalid, schema, table, cancellationToken).ConfigureAwait(false)) is [var index, ..])
                {
                    return $"the index {index} of {name} is invalid";
                }

                foreach (var property in type.GetProperties().Where(static p => p.FindAnnotation(BoundTenantModelExtensions.Identifier) is not null))
                {
                    var column = sql.DelimitIdentifier(property.GetColumnName(store)!);
                    var without = "SELECT '1' WHERE EXISTS (SELECT 1 FROM " + sql.DelimitIdentifier(table, schema) + " WHERE " + column + " IS NULL)";
                    if ((await ReadAsync(context, without, schema, table, cancellationToken).ConfigureAwait(false)).Count > 0)
                    {
                        return $"rows of {name} have no value in {column}";
                    }
                }
            }

            return null;
        }
        finally
        {
            await context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether a database that has tables holds one of the application's own, so one that migrations create. A model without tables of another application answers yes without looking: whatever is there was
    /// not expected. Otherwise the tables of that application are there before the first migration, and only the application's own count.
    /// </summary>
    public static async Task<bool> HoldsOwnTablesAsync(DbContext context, CancellationToken cancellationToken)
    {
        var tables = context.GetService<IDesignTimeModel>().Model.GetRelationalModel().Tables.ToList();
        if (!tables.Exists(static t => t.IsExcludedFromMigrations))
        {
            return true;
        }

        var schema = context.Database.ProviderName?.Contains("SqlServer", StringComparison.Ordinal) == true ? "SCHEMA_NAME()" : "current_schema()";
        await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var table in tables.Where(static t => !t.IsExcludedFromMigrations))
            {
                var found = await ReadAsync(context, "SELECT table_name FROM information_schema.tables WHERE table_schema = COALESCE(@schema, " + schema + ") AND table_name = @table", table.Schema, table.Name, cancellationToken)
                    .ConfigureAwait(false);
                if (found.Count > 0)
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            await context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    private static async Task<List<string>> ReadAsync(DbContext context, string statement, string? schema, string table, CancellationToken cancellationToken)
    {
        var command = context.Database.GetDbConnection().CreateCommand();
        await using (command.ConfigureAwait(false))
        {
#pragma warning disable CA2100 // The statements are fixed; the names in them come from the model and are delimited.
            command.CommandText = statement;
#pragma warning restore CA2100
            Add(command, "@schema", (object?)schema ?? DBNull.Value);
            Add(command, "@table", table);
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                var values = new List<string>();
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    values.Add(reader.GetString(0));
                }

                return values;
            }
        }
    }

    private static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = System.Data.DbType.String;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
