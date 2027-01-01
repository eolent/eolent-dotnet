using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Cli.Db;

/// <summary>
/// Reads a SQL Server schema from the catalogue views. SQL Server has no read-only transaction: the reader sends SELECT statements only, outside a transaction, so it holds no lock between them. A login that may only read
/// makes that a guarantee of the database. Only ADO.NET's base classes are used here; the driver comes from the caller (<see cref="SqlServerDriver"/>).
/// </summary>
internal sealed class SqlServerSchemaReader(DbConnection connection, string schema, long exactCountBelow) : SchemaReader(connection, schema, exactCountBelow)
{
    private const string InSchema = "JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = @schema AND t.is_ms_shipped = 0";

    protected override string Quote(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";

    protected override string Top(int rows, string select, string from) => $"SELECT TOP ({rows.ToString(CultureInfo.InvariantCulture)}) {select} FROM {from}";

    protected override async Task<bool> TryAsync(Func<Task> work, CancellationToken cancellationToken)
    {
        try
        {
            await work().ConfigureAwait(false);
            return true;
        }
        catch (DbException)
        {
            return false;
        }
    }

    public override async Task<DbSchema> ReadAsync(CancellationToken cancellationToken)
    {
        await ExecuteAsync("SET LOCK_TIMEOUT 2000", cancellationToken).ConfigureAwait(false);
        var server = (await QueryAsync(
            "SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS nvarchar(10)), CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(40)), CAST(SERVERPROPERTY('EngineEdition') AS int)",
            r => (int.Parse(r.GetString(0), CultureInfo.InvariantCulture), r.GetString(1), r.GetInt32(2)),
            cancellationToken).ConfigureAwait(false))[0];
        var result = new DbSchema { Kind = DbKind.SqlServer, MajorVersion = server.Item1, ServerVersion = server.Item2, OnlineIndexes = server.Item3 is 3 or 5 or 8, Schema = Schema };
        if ((await QueryAsync("SELECT 1 FROM sys.schemas WHERE name = @schema", r => 1, cancellationToken).ConfigureAwait(false)).Count == 0)
        {
            throw new ImportException($"the database has no schema \"{Schema}\" (or the user may not see it)");
        }

        var tables = new Dictionary<string, DbTable>(StringComparer.Ordinal);
        foreach (var table in await QueryAsync(
            "SELECT t.name, t.temporal_type, t.is_memory_optimized, t.is_external, CAST(e.value AS nvarchar(max)), "
            + "(SELECT COALESCE(SUM(p.rows), 0) FROM sys.partitions p WHERE p.object_id = t.object_id AND p.index_id IN (0, 1)), "
            + "(SELECT COALESCE(SUM(a.total_pages), 0) * 8192 FROM sys.partitions p JOIN sys.allocation_units a ON a.container_id = p.partition_id WHERE p.object_id = t.object_id) "
            + "FROM sys.tables t LEFT JOIN sys.extended_properties e ON e.class = 1 AND e.major_id = t.object_id AND e.minor_id = 0 AND e.name = 'MS_Description' " + InSchema + " ORDER BY t.name",
            r => new DbTable
            {
                Name = r.GetString(0),
                Unsupported = Convert.ToInt32(r.GetValue(1), CultureInfo.InvariantCulture) != 0 ? "a temporal table" : r.GetBoolean(2) ? "a memory-optimized table" : r.GetBoolean(3) ? "an external table" : null,
                Comment = r.IsDBNull(4) ? null : r.GetString(4),
                Rows = Convert.ToInt64(r.GetValue(5), CultureInfo.InvariantCulture),
                Bytes = Convert.ToInt64(r.GetValue(6), CultureInfo.InvariantCulture),
            },
            cancellationToken).ConfigureAwait(false))
        {
            tables.Add(table.Name, table);
            result.Tables.Add(table);
        }

        foreach (var view in await QueryAsync("SELECT t.name FROM sys.views t " + InSchema + " ORDER BY t.name", r => new DbView(r.GetString(0)), cancellationToken).ConfigureAwait(false))
        {
            result.Views.Add(view);
        }

        await ReadColumnsAsync(tables, cancellationToken).ConfigureAwait(false);
        await ReadConstraintsAsync(tables, cancellationToken).ConfigureAwait(false);

        foreach (var (table, trigger) in await QueryAsync(
            "SELECT t.name, g.name FROM sys.triggers g JOIN sys.tables t ON t.object_id = g.parent_id " + InSchema + " ORDER BY t.name, g.name",
            r => (r.GetString(0), r.GetString(1)),
            cancellationToken).ConfigureAwait(false))
        {
            tables.GetValueOrDefault(table)?.Triggers.Add(trigger);
        }

        await ReadRowsAsync(result, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task ReadColumnsAsync(Dictionary<string, DbTable> tables, CancellationToken cancellationToken)
    {
        // An alias type is read as its system type; a CLR type has none and stays "other".
        const string Sql = """
            SELECT t.name, c.name, y.name, c.max_length, c.precision, c.scale, c.is_nullable, d.definition, c.is_identity, c.is_computed, CAST(e.value AS nvarchar(max)), d.name, CAST(m.value AS nvarchar(200))
            FROM sys.columns c
            JOIN sys.tables t ON t.object_id = c.object_id
            LEFT JOIN sys.types y ON y.user_type_id = c.system_type_id
            LEFT JOIN sys.default_constraints d ON d.object_id = c.default_object_id
            LEFT JOIN sys.extended_properties e ON e.class = 1 AND e.major_id = c.object_id AND e.minor_id = c.column_id AND e.name = 'MS_Description'
            LEFT JOIN sys.extended_properties m ON m.class = 1 AND m.major_id = c.object_id AND m.minor_id = c.column_id AND m.name = 'eolent_adoption'
            """;
        foreach (var (table, column) in await QueryAsync(
            Sql + " " + InSchema + " ORDER BY t.name, c.column_id",
            r =>
            {
                var type = r.IsDBNull(2) ? "other" : r.GetString(2);
                var bytes = r.GetInt16(3);
                var precision = r.GetByte(4);
                var scale = r.GetByte(5);
                var text = type is "nvarchar" or "nchar" or "varchar" or "char" or "varbinary" or "binary";
                int? length = text && bytes > 0 ? (type is "nvarchar" or "nchar" ? bytes / 2 : bytes) : null;
                var written = type switch
                {
                    "nvarchar" or "nchar" or "varchar" or "char" or "varbinary" or "binary" => $"{type}({(length is null ? "max" : length.Value.ToString(CultureInfo.InvariantCulture))})",
                    "decimal" or "numeric" => $"{type}({precision.ToString(CultureInfo.InvariantCulture)},{scale.ToString(CultureInfo.InvariantCulture)})",
                    "datetime2" or "datetimeoffset" or "time" => $"{type}({scale.ToString(CultureInfo.InvariantCulture)})",
                    _ => type,
                };
                return (r.GetString(0), new DbColumn
                {
                    Name = r.GetString(1),
                    Type = written,
                    BaseType = type == "timestamp" ? "rowversion" : type,
                    Length = length,
                    Precision = type is "decimal" or "numeric" ? precision : null,
                    Scale = type is "decimal" or "numeric" ? scale : null,
                    Nullable = r.GetBoolean(6),
                    Default = r.IsDBNull(7) ? null : r.GetString(7),
                    Identity = r.GetBoolean(8) || (!r.IsDBNull(7) && r.GetString(7).Contains("NEXT VALUE FOR", StringComparison.OrdinalIgnoreCase)),
                    Computed = r.GetBoolean(9),
                    Comment = r.IsDBNull(10) ? null : r.GetString(10),
                    DefaultName = r.IsDBNull(11) ? null : r.GetString(11),
                    AddedBy = r.IsDBNull(12) ? null : r.GetString(12),
                });
            },
            cancellationToken).ConfigureAwait(false))
        {
            tables.GetValueOrDefault(table)?.Columns.Add(column);
        }
    }

    private async Task ReadConstraintsAsync(Dictionary<string, DbTable> tables, CancellationToken cancellationToken)
    {
        var keys = await QueryAsync(
            "SELECT t.name, i.name, i.is_primary_key, c.name, i.is_disabled, i.has_filter, i.is_unique FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id "
            + "JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0 JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id "
            + InSchema + " ORDER BY t.name, i.name, ic.key_ordinal",
            r => (Table: r.GetString(0), Index: r.GetString(1), Primary: r.GetBoolean(2), Column: r.GetString(3), Disabled: r.GetBoolean(4), Filtered: r.GetBoolean(5), Unique: r.GetBoolean(6)),
            cancellationToken).ConfigureAwait(false);
        foreach (var index in keys.GroupBy(k => (k.Table, k.Index, k.Primary, k.Disabled, k.Filtered, k.Unique)))
        {
            if (!tables.TryGetValue(index.Key.Table, out var table) || (index.Key.Filtered && !index.Key.Primary))
            {
                continue;
            }

            if (!index.Key.Disabled)
            {
                table.LeadingColumns.Add(index.First().Column);
            }

            if (index.Key.Primary)
            {
                table.PrimaryKey.AddRange(index.Select(k => k.Column));
            }
            else if (index.Key.Unique)
            {
                table.Uniques.Add(new DbUnique(index.Key.Index, [.. index.Select(k => k.Column)], !index.Key.Disabled));
            }
        }

        var links = await QueryAsync(
            "SELECT t.name, f.name, c.name, rs.name, rt.name, rc.name, f.is_disabled, f.is_not_trusted FROM sys.foreign_keys f JOIN sys.tables t ON t.object_id = f.parent_object_id "
            + "JOIN sys.foreign_key_columns k ON k.constraint_object_id = f.object_id JOIN sys.columns c ON c.object_id = k.parent_object_id AND c.column_id = k.parent_column_id "
            + "JOIN sys.tables rt ON rt.object_id = f.referenced_object_id JOIN sys.schemas rs ON rs.schema_id = rt.schema_id JOIN sys.columns rc ON rc.object_id = k.referenced_object_id AND rc.column_id = k.referenced_column_id "
            + InSchema + " ORDER BY t.name, f.name, k.constraint_column_id",
            r => (Table: r.GetString(0), Name: r.GetString(1), Column: r.GetString(2), Schema: r.GetString(3), Target: r.GetString(4), Referenced: r.GetString(5), Disabled: r.GetBoolean(6), Untrusted: r.GetBoolean(7)),
            cancellationToken).ConfigureAwait(false);
        foreach (var key in links.GroupBy(k => (k.Table, k.Name, k.Schema, k.Target)))
        {
            tables.GetValueOrDefault(key.Key.Table)?.ForeignKeys.Add(new DbForeignKey(key.Key.Name, [.. key.Select(k => k.Column)], key.Key.Schema, key.Key.Target, [.. key.Select(k => k.Referenced)]) { Enforced = !key.Any(static k => k.Disabled || k.Untrusted) });
        }

        foreach (var (table, name, definition, column) in await QueryAsync(
            "SELECT t.name, k.name, k.definition, c.name FROM sys.check_constraints k JOIN sys.tables t ON t.object_id = k.parent_object_id "
            + "LEFT JOIN sys.columns c ON c.object_id = k.parent_object_id AND c.column_id = k.parent_column_id " + InSchema + " ORDER BY t.name, k.name",
            r => (r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)),
            cancellationToken).ConfigureAwait(false))
        {
            tables.GetValueOrDefault(table)?.Checks.Add(new DbCheck(name, definition, column is null ? [] : [column]));
        }
    }
}
