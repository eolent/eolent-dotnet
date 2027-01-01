using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Cli.Db;

/// <summary>Reads a PostgreSQL schema from the system catalogue, in one read-only transaction.</summary>
internal sealed class PostgreSqlSchemaReader(DbConnection connection, string schema, long exactCountBelow) : SchemaReader(connection, schema, exactCountBelow)
{
    private const string InSchema = "JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @schema";

    protected override string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    protected override string Top(int rows, string select, string from) => $"SELECT {select} FROM {from} LIMIT {rows.ToString(CultureInfo.InvariantCulture)}";

    // A failed statement ends a PostgreSQL transaction unless it ran after a savepoint.
    protected override async Task<bool> TryAsync(Func<Task> work, CancellationToken cancellationToken)
    {
        await Transaction!.SaveAsync("eolent_read", cancellationToken).ConfigureAwait(false);
        try
        {
            await work().ConfigureAwait(false);
            await Transaction.ReleaseAsync("eolent_read", cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbException)
        {
            await Transaction.RollbackAsync("eolent_read", cancellationToken).ConfigureAwait(false);
            return false;
        }
    }

    private async Task<DbTransaction> BeginReadingAsync(CancellationToken cancellationToken)
    {
        var transaction = await Connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        Transaction = transaction;
        await ExecuteAsync("SET TRANSACTION READ ONLY", cancellationToken).ConfigureAwait(false);
        await ExecuteAsync("SET LOCAL statement_timeout = '30s'", cancellationToken).ConfigureAwait(false);
        await ExecuteAsync("SET LOCAL lock_timeout = '2s'", cancellationToken).ConfigureAwait(false);
        return transaction;
    }

    protected override async Task ReadOnlyAsync(Func<Task> work, CancellationToken cancellationToken)
    {
        await using var transaction = await BeginReadingAsync(cancellationToken).ConfigureAwait(false);
        await work().ConfigureAwait(false);
    }

    public override async Task<DbSchema> ReadAsync(CancellationToken cancellationToken)
    {
        await using var transaction = await BeginReadingAsync(cancellationToken).ConfigureAwait(false);

        var version = (await QueryAsync("SELECT current_setting('server_version_num')::int, current_setting('server_version')", r => (r.GetInt32(0), r.GetString(1)), cancellationToken).ConfigureAwait(false))[0];
        var result = new DbSchema { Kind = DbKind.PostgreSql, MajorVersion = version.Item1 / 10000, ServerVersion = version.Item2.Split(' ')[0], Schema = Schema };
        if ((await QueryAsync("SELECT 1 FROM pg_catalog.pg_namespace WHERE nspname = @schema", r => 1, cancellationToken).ConfigureAwait(false)).Count == 0)
        {
            throw new ImportException($"the database has no schema \"{Schema}\" (or the user may not see it)");
        }

        var tables = new Dictionary<string, DbTable>(StringComparer.Ordinal);
        foreach (var (name, kind, estimate, comment, partition, rowSecurity) in await QueryAsync(
            "SELECT c.relname, c.relkind::text, c.reltuples::float8, pg_catalog.obj_description(c.oid, 'pg_class'), c.relispartition, pg_catalog.row_security_active(c.oid) FROM pg_catalog.pg_class c " + InSchema + " AND c.relkind IN ('r', 'v', 'm', 'p', 'f') ORDER BY c.relname",
            r => (r.GetString(0), r.GetString(1), r.GetDouble(2), Text(r, 3), r.GetBoolean(4), r.GetBoolean(5)),
            cancellationToken).ConfigureAwait(false))
        {
            if (partition)
            {
                continue;
            }

            if (kind is "v" or "m")
            {
                result.Views.Add(new DbView(name));
                continue;
            }

            var table = new DbTable { Name = name, Rows = (long)Math.Max(estimate, -1), Comment = comment, RowSecurity = rowSecurity, Unsupported = kind == "p" ? "a partitioned table" : kind == "f" ? "a foreign table" : null };
            tables.Add(name, table);
            result.Tables.Add(table);
        }

        foreach (var table in result.Tables.Where(t => t.Unsupported is null))
        {
            if (!await TryAsync(
                async () => table.Bytes = (await QueryAsync($"SELECT pg_catalog.pg_total_relation_size(c.oid) FROM pg_catalog.pg_class c {InSchema} AND c.relname = '{table.Name.Replace("'", "''", StringComparison.Ordinal)}'", r => r.GetInt64(0), cancellationToken).ConfigureAwait(false))[0],
                cancellationToken).ConfigureAwait(false))
            {
                result.Notes.Add(new DbNote(table.Name, $"{table.Name}: its size could not be read"));
            }
        }

        await ReadColumnsAsync(tables, cancellationToken).ConfigureAwait(false);
        await ReadConstraintsAsync(tables, cancellationToken).ConfigureAwait(false);

        foreach (var (table, trigger) in await QueryAsync(
            "SELECT c.relname, t.tgname FROM pg_catalog.pg_trigger t JOIN pg_catalog.pg_class c ON c.oid = t.tgrelid " + InSchema + " AND NOT t.tgisinternal ORDER BY c.relname, t.tgname",
            r => (r.GetString(0), r.GetString(1)),
            cancellationToken).ConfigureAwait(false))
        {
            tables.GetValueOrDefault(table)?.Triggers.Add(trigger);
        }

        await ReadRowsAsync(result, cancellationToken).ConfigureAwait(false);
        await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        Transaction = null;
        return result;
    }

    private static string? Text(DbDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);

    private async Task ReadColumnsAsync(Dictionary<string, DbTable> tables, CancellationToken cancellationToken)
    {
        // A domain is read as its base type, with the domain's own "not null" and default.
        const string Sql = """
            SELECT c.relname, a.attname,
              pg_catalog.format_type(a.atttypid, a.atttypmod),
              CASE WHEN t.typtype = 'd' THEN b.typname ELSE t.typname END,
              CASE WHEN t.typtype = 'd' THEN b.typtype::text ELSE t.typtype::text END,
              CASE WHEN t.typtype = 'd' THEN t.typtypmod ELSE a.atttypmod END,
              a.attnotnull OR (t.typtype = 'd' AND t.typnotnull),
              COALESCE(pg_catalog.pg_get_expr(d.adbin, d.adrelid), CASE WHEN t.typtype = 'd' THEN t.typdefault END),
              a.attidentity::text, a.attgenerated::text,
              pg_catalog.col_description(c.oid, a.attnum)
            FROM pg_catalog.pg_attribute a
            JOIN pg_catalog.pg_class c ON c.oid = a.attrelid
            JOIN pg_catalog.pg_type t ON t.oid = a.atttypid
            LEFT JOIN pg_catalog.pg_type b ON b.oid = t.typbasetype
            LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            """;
        foreach (var (table, column) in await QueryAsync(
            Sql + " " + InSchema + " AND a.attnum > 0 AND NOT a.attisdropped ORDER BY c.relname, a.attnum",
            r =>
            {
                var baseType = r.GetString(4) == "b" ? r.GetString(3) : "other";
                var modifier = r.GetInt32(5);
                var computed = r.GetString(9).Length > 0;
                var fallback = Text(r, 7);
                var numeric = baseType == "numeric" && modifier >= 4;
                return (r.GetString(0), new DbColumn
                {
                    Name = r.GetString(1),
                    Type = r.GetString(2),
                    BaseType = baseType,
                    Length = baseType is "varchar" or "bpchar" && modifier > 4 ? modifier - 4 : null,
                    Precision = numeric ? ((modifier - 4) >> 16) & 0xffff : null,
                    Scale = numeric ? (modifier - 4) & 0x7ff : null,
                    Nullable = !r.GetBoolean(6),
                    Default = computed ? null : fallback,
                    Identity = r.GetString(8).Length > 0 || fallback?.StartsWith("nextval(", StringComparison.Ordinal) == true,
                    Computed = computed,
                    Comment = Text(r, 10),
                    AddedBy = r.GetString(1) is "eolent_id" or "eolent_version" && Text(r, 10) is { } mark && mark.StartsWith(AdoptionMarks.Comment, StringComparison.Ordinal) ? mark[AdoptionMarks.Comment.Length..] : null,
                });
            },
            cancellationToken).ConfigureAwait(false))
        {
            tables.GetValueOrDefault(table)?.Columns.Add(column);
        }
    }

    private async Task ReadConstraintsAsync(Dictionary<string, DbTable> tables, CancellationToken cancellationToken)
    {
        const string Sql = """
            SELECT c.relname, k.conname, k.contype::text,
              ARRAY(SELECT a.attname::text FROM unnest(k.conkey) WITH ORDINALITY AS u(n, o) JOIN pg_catalog.pg_attribute a ON a.attrelid = k.conrelid AND a.attnum = u.n ORDER BY u.o),
              fn.nspname, f.relname,
              ARRAY(SELECT a.attname::text FROM unnest(k.confkey) WITH ORDINALITY AS u(n, o) JOIN pg_catalog.pg_attribute a ON a.attrelid = k.confrelid AND a.attnum = u.n ORDER BY u.o),
              pg_catalog.pg_get_constraintdef(k.oid), k.convalidated
            FROM pg_catalog.pg_constraint k
            JOIN pg_catalog.pg_class c ON c.oid = k.conrelid
            LEFT JOIN pg_catalog.pg_class f ON f.oid = k.confrelid
            LEFT JOIN pg_catalog.pg_namespace fn ON fn.oid = f.relnamespace
            """;
        foreach (var row in await QueryAsync(
            Sql + " " + InSchema + " AND k.contype IN ('p', 'f', 'c') ORDER BY c.relname, k.conname",
            r => (Table: r.GetString(0), Name: r.GetString(1), Type: r.GetString(2), Columns: r.GetFieldValue<string[]>(3), Schema: Text(r, 4), Target: Text(r, 5), Referenced: r.GetFieldValue<string[]>(6), Definition: r.GetString(7), Validated: r.GetBoolean(8)),
            cancellationToken).ConfigureAwait(false))
        {
            if (!tables.TryGetValue(row.Table, out var table))
            {
                continue;
            }

            switch (row.Type)
            {
                case "p":
                    table.PrimaryKey.AddRange(row.Columns);
                    break;
                case "f":
                    table.ForeignKeys.Add(new DbForeignKey(row.Name, row.Columns, row.Schema!, row.Target!, row.Referenced) { Enforced = row.Validated });
                    break;
                default:
                    table.Checks.Add(new DbCheck(row.Name, row.Definition, row.Columns));
                    break;
            }
        }

        // Unique rules, constraints and plain unique indexes alike; an index over an expression or a part of the rows says nothing about the column itself.
        const string Indexes = """
            SELECT c.relname, x.relname, i.indisvalid,
              ARRAY(SELECT a.attname::text FROM unnest(i.indkey::int2[]) WITH ORDINALITY AS u(n, o) JOIN pg_catalog.pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = u.n WHERE u.o <= i.indnkeyatts ORDER BY u.o),
              i.indisunique, i.indisprimary
            FROM pg_catalog.pg_index i
            JOIN pg_catalog.pg_class c ON c.oid = i.indrelid
            JOIN pg_catalog.pg_class x ON x.oid = i.indexrelid
            """;
        foreach (var (table, index, unique, primary) in await QueryAsync(
            Indexes + " " + InSchema
            // A hash, GIN, GiST or BRIN index gives a list no order; a unique index is always a B-tree.
            + " AND i.indpred IS NULL AND i.indexprs IS NULL AND x.relam = (SELECT oid FROM pg_catalog.pg_am WHERE amname = 'btree') ORDER BY c.relname, x.relname",
            r => (r.GetString(0), new DbUnique(r.GetString(1), r.GetFieldValue<string[]>(3), r.GetBoolean(2)), r.GetBoolean(4), r.GetBoolean(5)),
            cancellationToken).ConfigureAwait(false))
        {
            if (!tables.TryGetValue(table, out var found))
            {
                continue;
            }

            if (index.Valid && index.Columns.Count > 0)
            {
                found.LeadingColumns.Add(index.Columns[0]);
            }

            if (unique && !primary)
            {
                found.Uniques.Add(index);
            }
        }
    }
}
