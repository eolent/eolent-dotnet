using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Eolent.Cli.Db;

/// <summary>One thing that the database has now and had not before, or the other way round, and what it means for the generated code. A stop: the code as generated no longer works with the database.</summary>
internal sealed record SchemaChange(bool Stop, string What, string Means);

/// <summary>
/// What changed in the tables between two import reports of a module: tables, columns, keys, references and unique constraints, as the database has them (what the owner answered is not a change of the schema).
/// Against the report that the module was generated from, a change under what a generated entity uses can be a stop; without generated code nothing is.
/// </summary>
internal static class SchemaChanges
{
    private const string Unused = "nothing that is generated uses it";

    public static List<SchemaChange> Compare(ImportReport before, ImportReport after, bool generated, bool importedOnly = false)
    {
        // What a script of the module changes: only the tables it imports, not the others of the same database.
        bool Looked(ReportTable table) => !importedOnly || before.Table(table.Table)?.Decision == "import" || after.Table(table.Table)?.Decision == "import";

        var changes = new List<SchemaChange>();
        var entities = generated ? before.Usable().ToList() : [];
        string Used(string table) => string.Join(", ", entities.Where(e => e.AllTables().Contains(table)).Select(static e => e.Name));
        string Writing(string table) => string.Join(", ", entities.Where(e => e.Writing.Enabled && e.AllTables().Contains(table)).Select(static e => e.Name));
        var nothing = generated ? Unused : "nothing is generated yet";

        foreach (var old in before.Tables.Where(t => after.Table(t.Table) is null && Looked(t)))
        {
            var used = Used(old.Table);
            changes.Add(used.Length > 0
                ? new(true, $"table {old.Table} removed", $"the generated {used} reads it and fails")
                : new(false, $"table {old.Table} removed", nothing));
        }

        foreach (var table in after.Tables.Where(Looked))
        {
            if (before.Table(table.Table) is not { } old)
            {
                changes.Add(new(false, $"table {table.Table} new", table.Decision == "import" ? "`--generate` adds what the report proposes for it" : "it is left out: " + table.Reason));
                continue;
            }

            // A table that is left out may have no columns in the report, so there is nothing to compare.
            if (old.Columns.Count == 0 || table.Columns.Count == 0)
            {
                continue;
            }

            var used = Used(table.Table);
            var writing = Writing(table.Table);
            // A table that the report no longer imports: --tables, the owner's decision, or what it lacks now.
            if (old.Decision == "import" && table.Decision != "import")
            {
                changes.Add(new(used.Length > 0, $"table {table.Table} is left out now: {table.Reason}", used.Length > 0 ? $"`--generate` removes the generated {used}" : nothing));
                continue;
            }

            // A table that is left out need not have its key in the report.
            if (table.Decision == "import" && (old.Key?.Column != table.Key?.Column || old.Key?.DatabaseType != table.Key?.DatabaseType))
            {
                changes.Add(new(used.Length > 0, $"key of {table.Table} changed from {Key(old)} to {Key(table)}",
                    used.Length > 0 ? $"the generated {used} addresses its records by the old key" : nothing));
            }

            foreach (var column in old.Columns.Where(c => table.Columns.All(x => x.Column != c.Column)))
            {
                var uses = used.Length > 0 && Read(column);
                changes.Add(new(uses, $"column {table.Table}.{column.Column} removed", uses ? $"the generated {used} uses it and fails" : nothing));
            }

            foreach (var column in table.Columns)
            {
                var name = $"{table.Table}.{column.Column}";
                if (old.Columns.Find(c => c.Column == column.Column) is not { } was)
                {
                    var required = !column.Nullable && column.Default is null;
                    changes.Add(required && writing.Length > 0
                        ? new(true, $"column {name} new, required and without a default", $"a create of {writing} fails: the generated code gives it no value")
                        : new(false, $"column {name} new, {(column.Nullable ? "nullable" : "required")} ({column.DatabaseType})", "the generated code does not have it until `--generate` is run again"));
                    continue;
                }

                var read = used.Length > 0 && Read(was);
                if (was.DatabaseType != column.DatabaseType)
                {
                    // Another class of the value breaks the reading; a longer or shorter text of the same class does not.
                    var other = was.Type != column.Type || (was.Type is null && Base(was.DatabaseType) != Base(column.DatabaseType)) || (column.Length ?? int.MaxValue) < (was.Length ?? int.MaxValue);
                    changes.Add(new(read && other, $"column {name} changed from {was.DatabaseType} to {column.DatabaseType}",
                        !read ? nothing : other ? $"the generated {used} has the old type" : $"the generated {used} still reads it; its limits are the old ones until `--generate` is run again"));
                }

                if (was.Nullable != column.Nullable)
                {
                    changes.Add(column.Nullable
                        ? new(read, $"column {name} became nullable", read ? $"the generated {used} expects a value and cannot read a NULL" : nothing)
                        : new(false, $"column {name} became required", read ? "a write without it is now refused by the database" : nothing));
                }

                if (was.Default != column.Default)
                {
                    var lost = !column.Nullable && column.Default is null && writing.Length > 0 && !Read(was);
                    changes.Add(new(lost, $"column {name} {(column.Default is null ? "lost its default" : was.Default is null ? "got a default" : "has another default")}",
                        lost ? $"a create of {writing} fails: the database no longer fills it" : "no change of the generated code is needed"));
                }

                if (was.References?.Table != column.References?.Table)
                {
                    var moved = read && was.References is not null && column.References is not null;
                    changes.Add(new(moved, $"reference of {name} {(column.References is null ? $"to {was.References!.Table} removed" : was.References is null ? $"to {column.References.Table} new" : $"moved from {was.References.Table} to {column.References.Table}")}",
                        !read ? nothing : moved ? $"the generated {used} names records of the old table" : "`--generate` changes the generated property"));
                }
            }

            var (uniqueBefore, uniqueAfter) = (Uniques(old), Uniques(table));
            changes.AddRange(uniqueAfter.Except(uniqueBefore).Select(u => new SchemaChange(false, $"unique constraint new on {table.Table} ({u})", writing.Length > 0 ? "a write that repeats a value is now refused by the database" : "no change of the generated code is needed")));
            changes.AddRange(uniqueBefore.Except(uniqueAfter).Select(u => new SchemaChange(false, $"unique constraint removed from {table.Table} ({u})", "no change of the generated code is needed")));
        }

        return changes;
    }

    /// <summary>The changes as lines, the stops first.</summary>
    public static string Lines(IEnumerable<SchemaChange> changes)
    {
        var text = new StringBuilder();
        foreach (var change in changes.OrderByDescending(static c => c.Stop))
        {
            text.Append("- ").Append(change.Stop ? "STOP: " : "").Append(change.What).Append(": ").Append(change.Means).Append('\n');
        }

        return text.ToString();
    }

    private static bool Read(ReportColumn column) => column.Use is "field" or "readOnly" or "reference" or "key" or "version";

    private static string Base(string type) => type.Split('(')[0];

    private static string Key(ReportTable table) => table.Key is { } key ? $"{key.Column} ({key.DatabaseType})" : "none";

    private static List<string> Uniques(ReportTable table) => [.. (table.Unique ?? []).Select(static u => string.Join(", ", u)).Order(StringComparer.Ordinal)];
}
