using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Eolent.Cli.Db;

/// <summary>One statement (on SQL Server one batch) of a script, run on its own, outside any transaction.</summary>
internal sealed record ScriptStep(string Title, string Sql);

/// <summary>The adoption script, the steps that block the table (SQL Server only) and the rollback script. The command writes them; a person runs them.</summary>
internal sealed record ScriptSet(string Adopt, string? Window, string Rollback);

/// <summary>
/// The scripts add <c>eolent_id</c> (and on SQL Server <c>eolent_version</c>) in the online form: the column without a default, then the default, the fill in batches, and the unique index. Every statement checks what is there
/// already, so a script can be run again after a stop at any statement. Statements that change a table wait less than a second for their lock and try again, so that they never make the other application queue behind them.
/// </summary>
internal static partial class AdoptionScripts
{
    /// <summary>How long a statement waits for a lock before it lets the others go and tries again.</summary>
    public const int LockTimeoutMilliseconds = 500;

    private const int Attempts = 240;

    // Below the number of row locks at which SQL Server locks the whole table.
    private const int SqlServerBatch = 2000;

    private const int PostgreSqlBatch = 5000;

    [GeneratedRegex(@"^-- step \d+: (.*)$", RegexOptions.Multiline)]
    private static partial Regex StepMarker();

    [GeneratedRegex(@"^GO\s*$", RegexOptions.Multiline)]
    private static partial Regex BatchEnd();

    private sealed record Target(ReportTable Table, bool Identifier, bool Version);

    public static ScriptSet Generate(ImportReport report, DbSchema schema)
    {
        var postgres = schema.Kind == DbKind.PostgreSql;
        if (postgres && schema.MajorVersion < 13)
        {
            throw new ImportException("the adoption script needs PostgreSQL 13 or newer (gen_random_uuid)");
        }

        var roots = report.Usable().Select(e => e.Root).ToHashSet(StringComparer.Ordinal);
        var targets = report.Usable().SelectMany(e => e.AllTables()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(name => report.Table(name)!)
            .Select(t => new Target(t, roots.Contains(t.Table) && t.Adoption!.Identifier == "add", !postgres && t.Adoption!.Version == "add"))
            .ToList();

        var online = new List<ScriptStep>();
        var window = new List<ScriptStep>();
        var rollback = new List<ScriptStep>();
        if (postgres)
        {
            online.AddRange(PostgreSqlSession());
            online.Add(PostgreSqlLongTransactions());
            foreach (var target in targets.Where(t => t.Identifier))
            {
                online.AddRange(PostgreSqlAdopt(schema, target.Table, report.Module));
            }

            foreach (var name in Removed(schema, targets.Where(t => t.Identifier), t => AdoptionMarks.AddedIdentifier(schema.Kind, t, report.Module)))
            {
                rollback.AddRange(PostgreSqlRollback(schema.Schema, name, report.Module));
            }

            if (rollback.Count > 0)
            {
                rollback.InsertRange(0, [.. PostgreSqlSession(), PostgreSqlLongTransactions()]);
            }
        }
        else
        {
            online.Add(SqlServerSession());
            online.Add(SqlServerLongTransactions());
            foreach (var target in targets.Where(t => t.Identifier))
            {
                online.AddRange(SqlServerAdopt(schema, target.Table, report.Module));
            }

            foreach (var target in targets.Where(t => t.Version))
            {
                window.Add(SqlServerAddVersion(schema.Schema, target.Table.Table, report.Module));
            }

            foreach (var target in targets.Where(t => t.Identifier))
            {
                window.Add(SqlServerNotNull(schema.Schema, target.Table.Table));
                if (!schema.OnlineIndexes)
                {
                    // After the required column, whose step builds the index itself: this one works only when that step is left out or was not needed, so the index is not built twice.
                    window.Add(SqlServerIndex(schema, target.Table.Table));
                }
            }

            var identifiers = Removed(schema, targets.Where(t => t.Identifier), t => AdoptionMarks.AddedIdentifier(schema.Kind, t, report.Module));
            var versions = Removed(schema, targets.Where(t => t.Version), t => AdoptionMarks.AddedVersion(t, report.Module));
            foreach (var name in identifiers.Union(versions).OrderDescending(StringComparer.Ordinal))
            {
                rollback.AddRange(SqlServerRollback(schema.Schema, name, report.Module, identifiers.Contains(name), versions.Contains(name)));
            }

            if (rollback.Count > 0)
            {
                rollback.InsertRange(0, [SqlServerSession(), SqlServerLongTransactions()]);
            }

            if (window.Count > 0)
            {
                window.InsertRange(0, [SqlServerSession(), SqlServerLongTransactions()]);
            }
        }

        var database = report.Database;
        var rows = targets.Where(t => t.Identifier || t.Version).Select(t => $"--   {Plain(t.Table.Table)}: {t.Table.Rows.ToString("N0", CultureInfo.InvariantCulture)} rows{(t.Table.RowsExact ? "" : " (estimate)")}").ToList();
        return new ScriptSet(
            Render(report, $"Adoption script of the module {report.Module} ({database})", AdoptionHeader(report, window.Count > 0, rows), online, postgres),
            postgres || window.Count == 0 ? null : Render(report, $"Steps of the adoption of {report.Module} that BLOCK the tables: for a maintenance window", WindowHeader(report, rows), window, postgres),
            Render(report, $"Rollback of the adoption of the module {report.Module} ({database})", RollbackHeader(rollback.Count == 0), rollback, postgres));
    }

    // What the script is going to add, and whatever carries the mark of an earlier run, whether the report still asks for it or not.
    private static List<string> Removed(DbSchema schema, IEnumerable<Target> planned, Func<DbTable, bool> added)
        => [.. planned.Select(t => t.Table.Table).Union(schema.Tables.Where(added).Select(t => t.Name)).OrderDescending(StringComparer.Ordinal)];

    /// <summary>The statements of a script, as they are to be run one by one.</summary>
    public static List<ScriptStep> Parse(string script)
    {
        var marks = StepMarker().Matches(script);
        return [.. marks.Select((m, i) => new ScriptStep(m.Groups[1].Value.Trim(), BatchEnd().Replace(script[(m.Index + m.Length)..(i + 1 < marks.Count ? marks[i + 1].Index : script.Length)], "").Trim()))];
    }

    private static string Render(ImportReport report, string title, IEnumerable<string> header, List<ScriptStep> steps, bool postgres)
    {
        var text = new StringBuilder();
        text.Append("-- ").Append(title).Append(", schema ").Append(Plain(report.Schema)).Append('\n');
        text.Append("-- Written by eolent db import, which has not run it. Do not edit: it is written again on the next import.\n");
        foreach (var line in header)
        {
            text.Append(line).Append('\n');
        }

        for (var i = 0; i < steps.Count; i++)
        {
            text.Append("\n-- step ").Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append(": ").Append(Plain(steps[i].Title)).Append('\n');
            text.Append(steps[i].Sql.ReplaceLineEndings("\n")).Append('\n');
            if (!postgres)
            {
                text.Append("GO\n");
            }
        }

        return text.ToString();
    }

    private static IEnumerable<string> RunLines(string database) =>
    [
        "--",
        "-- Run it as a user that owns the tables, not as the application's user, statement by statement and NOT inside a transaction",
        database == "postgresql" ? "-- (psql -v ON_ERROR_STOP=1 -f <file>; never --single-transaction, never a migration tool that wraps it in one)." : "-- (sqlcmd -I -b -i <file>; never a migration tool that wraps it in a transaction).",
        "-- It can be run again after a stop at any statement.",
    ];

    private static IEnumerable<string> AdoptionHeader(ImportReport report, bool window, List<string> rows)
    {
        yield return "-- BACK UP FIRST, and try it on a copy of the database with the other application's own tests.";
        foreach (var line in RunLines(report.Database))
        {
            yield return line;
        }

        yield return "--";
        yield return rows.Count == 0 ? "-- No table needs a column: nothing is changed." : "-- Tables and rows:";
        foreach (var row in rows)
        {
            yield return row;
        }

        var needed = report.Space.ExtraBytes / 1048576.0;
        yield return $"-- Disk space the fill needs: about {needed.ToString("0", CultureInfo.InvariantCulture)} MB beyond what the tables use now (an estimate; the transaction log comes on top).";
        yield return "-- The fill writes every row: update triggers fire, and every row gets a new version.";
        if (window)
        {
            yield return "--";
            yield return $"-- NOT IN THIS SCRIPT, because they block the table while they run: see {report.Module}.adopt-window.{report.Database}.sql, for a maintenance window.";
        }

        var open = report.Compatibility.Where(q => q.Answer != "safe").ToList();
        if (open.Count > 0)
        {
            yield return "--";
            yield return "-- NOT ANSWERED, or answered that it breaks the other application (compatibility in the report):";
            foreach (var question in open)
            {
                yield return $"--   [{question.Answer ?? "no answer"}] {Plain(question.Question)}";
            }
        }
    }

    private static IEnumerable<string> WindowHeader(ImportReport report, List<string> rows)
    {
        yield return "-- Stop the other application or accept that it waits. Run it after the online script.";
        foreach (var line in RunLines(report.Database))
        {
            yield return line;
        }

        yield return "--";
        yield return "-- eolent_version (rowversion) is filled for every existing row while the table is locked. Without it a table has no ETag: decline it with \"version\": \"absent\" in the report.";
        yield return "-- NOT NULL on eolent_id is optional: the application treats a missing identifier as an error either way. It builds the unique index again while the table is locked, on every edition.";
        foreach (var row in rows)
        {
            yield return row;
        }
    }

    private static IEnumerable<string> RollbackHeader(bool nothing)
    {
        if (nothing)
        {
            yield return "-- Nothing to remove: no table of this report has or gets a column of the adoption.";
            yield break;
        }

        yield return "-- Removes what the adoption added to the tables of this report: the identifiers are gone for good.";
        foreach (var line in RunLines("postgresql"))
        {
            yield return line.StartsWith("-- (", StringComparison.Ordinal) ? "-- (psql -v ON_ERROR_STOP=1 -f <file>, or sqlcmd -I -b -i <file>)." : line;
        }
    }

    private static string Plain(string text) => text.ReplaceLineEndings(" ");

    // ---- PostgreSQL ----

    private static string Pg(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static string Text(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static IEnumerable<ScriptStep> PostgreSqlSession() =>
    [
        new("no statement timeout in this session", "SET statement_timeout = 0;"),
        new("no lock timeout in this session, except where a statement sets its own", "SET lock_timeout = 0;"),
    ];

    private static ScriptStep PostgreSqlLongTransactions() => new("list long transactions, which make the statements below wait", """
        DO $eolent$
        DECLARE t record;
        BEGIN
          FOR t IN SELECT pid, usename, state, now() - xact_start AS age FROM pg_catalog.pg_stat_activity
                   WHERE datname = current_database() AND pid <> pg_backend_pid() AND xact_start < now() - interval '5 seconds' ORDER BY xact_start
          LOOP
            RAISE NOTICE 'long transaction: process %, user %, %, open for %', t.pid, t.usename, t.state, t.age;
          END LOOP;
        END
        $eolent$;
        """);

    /// <summary>A statement that needs a lock on a table: it waits for it a short while only, and tries again after a pause in which the others go on.</summary>
    private static ScriptStep PostgreSqlLocked(string title, string condition, string statement) => new(title, $"""
        DO $eolent$
        BEGIN
          FOR attempt IN 1..{Attempts} LOOP
            BEGIN
              IF {condition} THEN
                PERFORM set_config('lock_timeout', '{LockTimeoutMilliseconds}ms', true);
                {statement};
              END IF;
              RETURN;
            EXCEPTION WHEN lock_not_available OR deadlock_detected THEN
              RAISE NOTICE 'the table is in use, trying again (attempt %)', attempt;
            END;
            PERFORM pg_sleep(1);
          END LOOP;
          RAISE EXCEPTION 'the lock was not got: run the script again when the long transactions have ended';
        END
        $eolent$;
        """);

    private static IEnumerable<ScriptStep> PostgreSqlAdopt(DbSchema schema, ReportTable entry, string module)
    {
        var table = Pg(schema.Schema) + "." + Pg(entry.Table);
        var key = Pg(entry.Key!.Column);
        var relation = $"to_regclass({Text(table)})";
        var check = AdoptionMarks.CheckName(entry.Table);
        var index = AdoptionMarks.IndexName(DbKind.PostgreSql, entry.Table);
        var indexName = Pg(schema.Schema) + "." + Pg(index);
        var column = $"EXISTS (SELECT 1 FROM pg_catalog.pg_attribute WHERE attrelid = {relation} AND attname = 'eolent_id' AND NOT attisdropped)";
        var required = $"EXISTS (SELECT 1 FROM pg_catalog.pg_attribute WHERE attrelid = {relation} AND attname = 'eolent_id' AND attnotnull)";
        var constraint = $"EXISTS (SELECT 1 FROM pg_catalog.pg_constraint WHERE conrelid = {relation} AND conname = {Text(check)})";
        var uuid = schema.MajorVersion >= 18 ? "uuidv7()" : "gen_random_uuid()";

        // The mark is written in the transaction that adds the column, so there is never a column of this script without it.
        yield return PostgreSqlLocked($"{entry.Table}: add eolent_id, marked as added here", "NOT " + column,
            $"ALTER TABLE {table} ADD COLUMN eolent_id uuid;\n        {PostgreSqlMarkIt(table, module)}");
        yield return PostgreSqlRestoreMark(schema.Schema, entry.Table, module);
        yield return new ScriptStep($"{entry.Table}: stop at an eolent_id that this adoption did not add", $"""
            DO $eolent$
            BEGIN
              IF NOT {PostgreSqlMarked(relation, module)} THEN
                RAISE EXCEPTION 'eolent_id of % is not a column that this adoption added: run eolent db import again', {Text(table)};
              END IF;
            END
            $eolent$;
            """);
        yield return PostgreSqlLocked($"{entry.Table}: give new rows an identifier",
            $"NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attrdef d JOIN pg_catalog.pg_attribute a ON a.attrelid = d.adrelid AND a.attnum = d.adnum WHERE d.adrelid = {relation} AND a.attname = 'eolent_id')",
            $"ALTER TABLE {table} ALTER COLUMN eolent_id SET DEFAULT {uuid}");
        yield return new ScriptStep($"{entry.Table}: give the existing rows an identifier, {PostgreSqlBatch} at a time", $"""
            DO $eolent$
            DECLARE
              eolent_last {table}.{key}%TYPE;
              eolent_max {table}.{key}%TYPE;
              eolent_upto {table}.{key}%TYPE;
              eolent_attempt int;
            BEGIN
              -- Rows added from now on have an identifier already, so the walk ends at the last key of now.
              SELECT {key} INTO eolent_max FROM {table} ORDER BY {key} DESC LIMIT 1;
              IF eolent_max IS NULL THEN RETURN; END IF;
              LOOP
                eolent_upto := NULL;
                IF eolent_last IS NULL THEN
                  SELECT k INTO eolent_upto FROM (SELECT {key} AS k FROM {table} ORDER BY {key} LIMIT {PostgreSqlBatch}) AS b ORDER BY k DESC LIMIT 1;
                ELSE
                  EXECUTE 'SELECT k FROM (SELECT {Quoted(key)} AS k FROM {Quoted(table)} WHERE {Quoted(key)} > $1 ORDER BY {Quoted(key)} LIMIT {PostgreSqlBatch}) AS b ORDER BY k DESC LIMIT 1' INTO eolent_upto USING eolent_last;
                END IF;
                EXIT WHEN eolent_upto IS NULL;
                eolent_attempt := 0;
                LOOP
                  BEGIN
                    PERFORM set_config('lock_timeout', '{LockTimeoutMilliseconds}ms', true);
                    IF eolent_last IS NULL THEN
                      EXECUTE 'UPDATE {Quoted(table)} SET eolent_id = {uuid} WHERE {Quoted(key)} <= $1 AND eolent_id IS NULL' USING eolent_upto;
                    ELSE
                      EXECUTE 'UPDATE {Quoted(table)} SET eolent_id = {uuid} WHERE {Quoted(key)} > $1 AND {Quoted(key)} <= $2 AND eolent_id IS NULL' USING eolent_last, eolent_upto;
                    END IF;
                    EXIT;
                  EXCEPTION WHEN lock_not_available OR deadlock_detected THEN
                    eolent_attempt := eolent_attempt + 1;
                    IF eolent_attempt >= {Attempts} THEN RAISE; END IF;
                  END;
                  PERFORM pg_sleep(1);
                END LOOP;
                COMMIT;
                eolent_last := eolent_upto;
                EXIT WHEN eolent_last >= eolent_max;
              END LOOP;
            END
            $eolent$;
            """);
        yield return PostgreSqlLocked($"{entry.Table}: a check that every row has an identifier, not yet verified", $"NOT {required} AND NOT {constraint}",
            $"ALTER TABLE {table} ADD CONSTRAINT {Pg(check)} CHECK (eolent_id IS NOT NULL) NOT VALID");
        yield return PostgreSqlLocked($"{entry.Table}: verify the check (writes go on meanwhile)",
            $"EXISTS (SELECT 1 FROM pg_catalog.pg_constraint WHERE conrelid = {relation} AND conname = {Text(check)} AND NOT convalidated)",
            $"ALTER TABLE {table} VALIDATE CONSTRAINT {Pg(check)}");
        yield return PostgreSqlLocked($"{entry.Table}: make eolent_id required (no new scan)", "NOT " + required, $"ALTER TABLE {table} ALTER COLUMN eolent_id SET NOT NULL");
        yield return PostgreSqlLocked($"{entry.Table}: drop the check, which is no longer needed", constraint, $"ALTER TABLE {table} DROP CONSTRAINT {Pg(check)}");
        yield return PostgreSqlLocked($"{entry.Table}: drop an index that a stopped run left invalid",
            $"{PostgreSqlOurIndex(relation, indexName)} AND EXISTS (SELECT 1 FROM pg_catalog.pg_index WHERE indexrelid = to_regclass({Text(indexName)}) AND NOT indisvalid)",
            $"DROP INDEX {indexName}");
        // CONCURRENTLY waits for older transactions without blocking anybody, so it has no timeout: one would leave an invalid index behind.
        yield return new ScriptStep($"{entry.Table}: the unique index, built while writes go on", $"CREATE UNIQUE INDEX CONCURRENTLY IF NOT EXISTS {Pg(index)} ON {table} (eolent_id);");
        yield return new ScriptStep($"{entry.Table}: check the index", $"""
            DO $eolent$
            BEGIN
              IF NOT ({PostgreSqlOurIndex(relation, indexName)} AND EXISTS (SELECT 1 FROM pg_catalog.pg_index WHERE indexrelid = to_regclass({Text(indexName)}) AND indisvalid)) THEN
                RAISE EXCEPTION 'the unique index of eolent_id is missing or invalid: run the script again; if another index has the name %, rename it first', {Text(indexName)};
              END IF;
            END
            $eolent$;
            """);
    }

    // Whether the index of the adoption's name is the one it makes: unique, on eolent_id of this table and nothing else. A name alone says nothing.
    private static string PostgreSqlOurIndex(string relation, string indexName)
        => $"EXISTS (SELECT 1 FROM pg_catalog.pg_index i JOIN pg_catalog.pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = i.indkey[0] WHERE i.indexrelid = to_regclass({Text(indexName)}) AND i.indrelid = {relation} AND i.indisunique AND i.indnatts = 1 AND a.attname = 'eolent_id')";

    // Inside the text of an EXECUTE an apostrophe is written twice.
    private static string Quoted(string identifier) => identifier.Replace("'", "''", StringComparison.Ordinal);

    private static string PostgreSqlMarkIt(string table, string module) => $"COMMENT ON COLUMN {table}.eolent_id IS {Text(AdoptionMarks.Comment + module)}";

    private static string PostgreSqlMarked(string relation, string module)
        => $"EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a WHERE a.attrelid = {relation} AND a.attname = 'eolent_id' AND NOT a.attisdropped AND pg_catalog.col_description(a.attrelid, a.attnum) = {Text(AdoptionMarks.Comment + module)})";

    // A mark that was lost (a tool that rewrites comments) is put back where the names of the index or the check show whose column it is.
    private static ScriptStep PostgreSqlRestoreMark(string schema, string name, string module)
    {
        var table = Pg(schema) + "." + Pg(name);
        var relation = $"to_regclass({Text(table)})";
        var index = Pg(schema) + "." + Pg(AdoptionMarks.IndexName(DbKind.PostgreSql, name));
        return PostgreSqlLocked($"{name}: put the mark back on an eolent_id that has the names of this script",
            $"EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a WHERE a.attrelid = {relation} AND a.attname = 'eolent_id' AND NOT a.attisdropped AND pg_catalog.col_description(a.attrelid, a.attnum) IS NULL) "
            + $"AND ({PostgreSqlOurIndex(relation, index)} OR EXISTS (SELECT 1 FROM pg_catalog.pg_constraint WHERE conrelid = {relation} AND conname = {Text(AdoptionMarks.CheckName(name))}))",
            PostgreSqlMarkIt(table, module));
    }

    private static IEnumerable<ScriptStep> PostgreSqlRollback(string schema, string name, string module)
    {
        var table = Pg(schema) + "." + Pg(name);
        var relation = $"to_regclass({Text(table)})";
        var check = AdoptionMarks.CheckName(name);
        yield return PostgreSqlRestoreMark(schema, name, module);
        var indexName = Pg(schema) + "." + Pg(AdoptionMarks.IndexName(DbKind.PostgreSql, name));
        var ours = PostgreSqlOurIndex(relation, indexName);
        yield return new ScriptStep($"{name}: name an index of the adoption's name that is not the adoption's", $"""
            DO $eolent$
            BEGIN
              IF to_regclass({Text(indexName)}) IS NOT NULL AND NOT {ours} THEN
                RAISE NOTICE 'the index % is not the one this adoption added: it is left as it is', {Text(indexName)};
              END IF;
            END
            $eolent$;
            """);
        // Not CONCURRENTLY, which cannot be run on a condition: dropping takes the lock for a moment only, as dropping the column below does.
        yield return PostgreSqlLocked($"{name}: drop the unique index that the adoption added", $"{ours} AND {PostgreSqlMarked(relation, module)}", $"DROP INDEX {indexName}");
        yield return PostgreSqlLocked($"{name}: drop the check", $"EXISTS (SELECT 1 FROM pg_catalog.pg_constraint WHERE conrelid = {relation} AND conname = {Text(check)})",
            $"ALTER TABLE {table} DROP CONSTRAINT {Pg(check)}");
        yield return PostgreSqlLocked($"{name}: drop eolent_id, if this adoption added it", PostgreSqlMarked(relation, module),
            $"ALTER TABLE {table} DROP COLUMN eolent_id");
    }

    // ---- SQL Server ----

    private static string Ms(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";

    private static string Object(string schema, string table) => "N" + Text(Ms(schema) + "." + Ms(table));

    private static ScriptStep SqlServerSession() => new("session settings", """
        SET QUOTED_IDENTIFIER ON;
        SET ANSI_NULLS ON;
        SET ANSI_PADDING ON;
        SET ANSI_WARNINGS ON;
        SET ARITHABORT ON;
        SET CONCAT_NULL_YIELDS_NULL ON;
        SET NUMERIC_ROUNDABORT OFF;
        SET NOCOUNT ON;
        SET LOCK_TIMEOUT -1;
        """);

    private static ScriptStep SqlServerLongTransactions() => new("list long transactions, which make the statements below wait", """
        BEGIN TRY
          DECLARE @list nvarchar(max) = N'';
          SELECT @list = @list + N'long transaction: session ' + CAST(s.session_id AS nvarchar(10)) + N', user ' + e.login_name + N', open since ' + CONVERT(nvarchar(30), t.transaction_begin_time, 120) + CHAR(10)
          FROM sys.dm_tran_active_transactions t
          JOIN sys.dm_tran_session_transactions s ON s.transaction_id = t.transaction_id
          JOIN sys.dm_exec_sessions e ON e.session_id = s.session_id
          WHERE s.session_id <> @@SPID AND e.database_id = DB_ID() AND t.transaction_begin_time < DATEADD(second, -5, GETDATE());
          PRINT @list;
        END TRY
        BEGIN CATCH
          PRINT N'long transactions could not be listed (VIEW SERVER STATE is needed)';
        END CATCH;
        """);

    private static string Indent(string text, string by) => text.ReplaceLineEndings("\n").Replace("\n", "\n" + by, StringComparison.Ordinal);

    private static ScriptStep SqlServerLocked(string title, string condition, string statement) => new(title, $"""
        DECLARE @attempt int = 0;
        -- In a transaction of the caller nothing is tried again: the error goes to the caller, who rolls back the whole.
        DECLARE @outer int = @@TRANCOUNT;
        WHILE 1 = 1
        BEGIN
          BEGIN TRY
            SET LOCK_TIMEOUT {LockTimeoutMilliseconds};
            IF {condition}
              {Indent(statement, "      ")};
            BREAK;
          END TRY
          BEGIN CATCH
            IF @outer = 0 AND @@TRANCOUNT > 0 ROLLBACK;
            -- A statement that failed in its transaction has not come to the line that resets this.
            SET XACT_ABORT OFF;
            IF @outer > 0 OR ERROR_NUMBER() NOT IN (1222, 1205) OR @attempt >= {Attempts}
            BEGIN
              SET LOCK_TIMEOUT -1;
              THROW;
            END;
            SET @attempt += 1;
            WAITFOR DELAY '00:00:01';
          END CATCH
        END;
        SET LOCK_TIMEOUT -1;
        """);

    private static string SqlServerMarked(string schema, string table, string column, string module)
        => $"EXISTS (SELECT 1 FROM sys.extended_properties p JOIN sys.columns c ON c.object_id = p.major_id AND c.column_id = p.minor_id WHERE p.class = 1 AND p.name = N{Text(AdoptionMarks.Property)} "
            + $"AND CAST(p.value AS nvarchar(200)) = N{Text(module)} AND p.major_id = OBJECT_ID({Object(schema, table)}) AND c.name = N{Text(column)})";

    // As for PostgreSQL: the index of the adoption is the unique one of its name on eolent_id, not any index of the name.
    private static string SqlServerOurIndex(string id, string index)
        => $"EXISTS (SELECT 1 FROM sys.indexes i JOIN sys.index_columns k ON k.object_id = i.object_id AND k.index_id = i.index_id AND k.key_ordinal = 1 JOIN sys.columns c ON c.object_id = k.object_id AND c.column_id = k.column_id "
            + $"WHERE i.object_id = OBJECT_ID({id}) AND i.name = N{Text(index)} AND i.is_unique = 1 AND c.name = N'eolent_id' AND (SELECT COUNT(*) FROM sys.index_columns x WHERE x.object_id = i.object_id AND x.index_id = i.index_id) = 1)";

    private static string SqlServerMarkIt(string schema, string table, string column, string module)
        => $"EXEC sys.sp_addextendedproperty @name = N{Text(AdoptionMarks.Property)}, @value = N{Text(module)}, @level0type = N'SCHEMA', @level0name = N{Text(schema)}, @level1type = N'TABLE', @level1name = N{Text(table)}, @level2type = N'COLUMN', @level2name = N{Text(column)}";

    // The column and its mark in one transaction: there is never a column of this script without the mark.
    private static string SqlServerAddMarked(string schema, string table, string column, string type, string module) => $"""
        BEGIN
          SET XACT_ABORT ON;
          BEGIN TRANSACTION;
          ALTER TABLE {Ms(schema)}.{Ms(table)} ADD {Ms(column)} {type};
          {SqlServerMarkIt(schema, table, column, module)};
          COMMIT;
          SET XACT_ABORT OFF;
        END
        """;

    private static ScriptStep SqlServerRestoreMark(string schema, string name, string module)
    {
        var id = Object(schema, name);
        return SqlServerLocked($"{name}: put the mark back on an eolent_id that has the names of this script",
            $"COL_LENGTH({id}, N'eolent_id') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.extended_properties p JOIN sys.columns c ON c.object_id = p.major_id AND c.column_id = p.minor_id WHERE p.class = 1 AND p.name = N{Text(AdoptionMarks.Property)} AND p.major_id = OBJECT_ID({id}) AND c.name = N'eolent_id') "
            + $"AND ({SqlServerOurIndex(id, AdoptionMarks.IndexName(DbKind.SqlServer, name))} "
            + $"OR EXISTS (SELECT 1 FROM sys.default_constraints WHERE parent_object_id = OBJECT_ID({id}) AND name = N{Text(AdoptionMarks.DefaultName(name))}))",
            SqlServerMarkIt(schema, name, "eolent_id", module));
    }

    private static IEnumerable<ScriptStep> SqlServerAdopt(DbSchema schema, ReportTable entry, string module)
    {
        var table = Ms(schema.Schema) + "." + Ms(entry.Table);
        var id = Object(schema.Schema, entry.Table);
        var key = Ms(entry.Key!.Column);
        var keyType = entry.Key.DatabaseType;
        yield return SqlServerLocked($"{entry.Table}: add eolent_id, marked as added here", $"COL_LENGTH({id}, N'eolent_id') IS NULL",
            SqlServerAddMarked(schema.Schema, entry.Table, "eolent_id", "uniqueidentifier NULL", module));
        yield return SqlServerRestoreMark(schema.Schema, entry.Table, module);
        yield return new ScriptStep($"{entry.Table}: stop at an eolent_id that this adoption did not add", $"""
            IF NOT {SqlServerMarked(schema.Schema, entry.Table, "eolent_id", module)}
              THROW 50001, N'eolent_id is not a column that this adoption added: run eolent db import again', 1;
            """);
        yield return SqlServerLocked($"{entry.Table}: give new rows an identifier",
            $"NOT EXISTS (SELECT 1 FROM sys.default_constraints d JOIN sys.columns c ON c.object_id = d.parent_object_id AND c.column_id = d.parent_column_id WHERE d.parent_object_id = OBJECT_ID({id}) AND c.name = N'eolent_id')",
            $"ALTER TABLE {table} ADD CONSTRAINT {Ms(AdoptionMarks.DefaultName(entry.Table))} DEFAULT NEWID() FOR [eolent_id]");
        yield return new ScriptStep($"{entry.Table}: give the existing rows an identifier, {SqlServerBatch} at a time", $"""
            DECLARE @last {keyType}, @max {keyType}, @upto {keyType}, @attempt int = 0;
            SET LOCK_TIMEOUT {LockTimeoutMilliseconds};
            -- Rows added from now on have an identifier already, so the walk ends at the last key of now.
            WHILE 1 = 1
            BEGIN
              BEGIN TRY
                IF @max IS NULL
                BEGIN
                  SELECT @max = MAX({key}) FROM {table};
                  IF @max IS NULL BREAK;
                END;
                SET @upto = NULL;
                IF @last IS NULL
                  SELECT @upto = MAX(k) FROM (SELECT TOP ({SqlServerBatch}) {key} AS k FROM {table} ORDER BY {key}) AS b;
                ELSE
                  SELECT @upto = MAX(k) FROM (SELECT TOP ({SqlServerBatch}) {key} AS k FROM {table} WHERE {key} > @last ORDER BY {key}) AS b;
                IF @upto IS NULL BREAK;
                IF @last IS NULL
                  UPDATE {table} SET [eolent_id] = NEWID() WHERE {key} <= @upto AND [eolent_id] IS NULL OPTION (RECOMPILE);
                ELSE
                  UPDATE {table} SET [eolent_id] = NEWID() WHERE {key} > @last AND {key} <= @upto AND [eolent_id] IS NULL OPTION (RECOMPILE);
                SET @last = @upto;
                SET @attempt = 0;
                IF @last >= @max BREAK;
              END TRY
              BEGIN CATCH
                IF ERROR_NUMBER() NOT IN (1222, 1205) OR @attempt >= {Attempts}
                BEGIN
                  SET LOCK_TIMEOUT -1;
                  THROW;
                END;
                SET @attempt += 1;
                WAITFOR DELAY '00:00:01';
              END CATCH
            END;
            SET LOCK_TIMEOUT -1;
            """);
        if (schema.OnlineIndexes)
        {
            yield return SqlServerIndex(schema, entry.Table);
        }
    }

    private static ScriptStep SqlServerIndex(DbSchema schema, string name)
    {
        var table = Ms(schema.Schema) + "." + Ms(name);
        var id = Object(schema.Schema, name);
        var index = AdoptionMarks.IndexName(DbKind.SqlServer, name);
        // Where another index has the name, building fails and says so, rather than passing for built.
        var condition = "NOT " + SqlServerOurIndex(id, index);
        // Not a filtered index: one would refuse the writes of every connection that does not use the SET options it needs.
        var create = $"CREATE UNIQUE NONCLUSTERED INDEX {Ms(index)} ON {table} ([eolent_id])";
        if (!schema.OnlineIndexes)
        {
            return SqlServerLocked($"{name}: the unique index (this edition blocks writes while it is built)", condition, create);
        }

        // From SQL Server 2022 the lock of an online build waits at low priority, so nobody queues behind it. An older one gets the short timeout; a build that is stopped leaves nothing behind on SQL Server.
        return schema.MajorVersion >= 16
            ? new ScriptStep($"{name}: the unique index, built while writes go on", $"""
                IF {condition}
                  {create} WITH (ONLINE = ON (WAIT_AT_LOW_PRIORITY (MAX_DURATION = 10 MINUTES, ABORT_AFTER_WAIT = SELF)));
                """)
            : SqlServerLocked($"{name}: the unique index, built while writes go on", condition, create + " WITH (ONLINE = ON)");
    }

    private static ScriptStep SqlServerAddVersion(string schema, string name, string module)
        => SqlServerLocked($"{name}: add eolent_version (writes every row), marked as added here", $"COL_LENGTH({Object(schema, name)}, N'eolent_version') IS NULL",
            SqlServerAddMarked(schema, name, "eolent_version", "rowversion", module));

    private static ScriptStep SqlServerNotNull(string schema, string name)
    {
        var table = Ms(schema) + "." + Ms(name);
        var id = Object(schema, name);
        var index = AdoptionMarks.IndexName(DbKind.SqlServer, name);
        var nullable = $"EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID({id}) AND name = N'eolent_id' AND is_nullable = 1)";
        // The column cannot change while an index uses it: the index is dropped and built again, in the same transaction.
        return SqlServerLocked($"{name}: optional, make eolent_id required (scans the table)", nullable, $"""
            BEGIN
              SET XACT_ABORT ON;
              BEGIN TRANSACTION;
              IF {SqlServerOurIndex(id, index)}
                DROP INDEX {Ms(index)} ON {table};
              ALTER TABLE {table} ALTER COLUMN [eolent_id] uniqueidentifier NOT NULL;
              CREATE UNIQUE NONCLUSTERED INDEX {Ms(index)} ON {table} ([eolent_id]);
              COMMIT;
              SET XACT_ABORT OFF;
            END
            """);
    }

    private static IEnumerable<ScriptStep> SqlServerRollback(string schema, string name, string module, bool identifier, bool version)
    {
        var table = Ms(schema) + "." + Ms(name);
        var id = Object(schema, name);
        if (identifier)
        {
            var index = AdoptionMarks.IndexName(DbKind.SqlServer, name);
            var fallback = AdoptionMarks.DefaultName(name);
            var marked = SqlServerMarked(schema, name, "eolent_id", module);
            yield return SqlServerRestoreMark(schema, name, module);
            var ours = SqlServerOurIndex(id, index);
            yield return new ScriptStep($"{name}: name an index of the adoption's name that is not the adoption's", $"""
                IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID({id}) AND name = N{Text(index)}) AND NOT {ours}
                  PRINT N{Text("the index " + index + " is not the one this adoption added: it is left as it is")};
                """);
            yield return SqlServerLocked($"{name}: drop the unique index that the adoption added", $"{ours} AND {marked}", $"DROP INDEX {Ms(index)} ON {table}");
            yield return SqlServerLocked($"{name}: drop the default", $"OBJECT_ID(N{Text(Ms(schema) + "." + Ms(fallback))}, N'D') IS NOT NULL AND {marked}", $"ALTER TABLE {table} DROP CONSTRAINT {Ms(fallback)}");
            yield return SqlServerLocked($"{name}: drop eolent_id, if this adoption added it", marked, $"ALTER TABLE {table} DROP COLUMN [eolent_id]");
        }

        if (version)
        {
            yield return SqlServerLocked($"{name}: drop eolent_version, if this adoption added it", SqlServerMarked(schema, name, "eolent_version", module), $"ALTER TABLE {table} DROP COLUMN [eolent_version]");
        }
    }
}
