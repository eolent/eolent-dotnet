using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Eolent.Cli.Db;

/// <summary>A table that an earlier import of another module holds, from that module's report.</summary>
internal sealed record EarlierTable(string Module, string? Entity, string? Key, bool Held = true);

internal sealed record PlanInput(
    string Module,
    DbSchema Schema,
    IReadOnlyCollection<string>? Chosen,
    ImportReport? Previous,
    ImportDescription? Description,
    IReadOnlyDictionary<string, EarlierTable> Earlier,
    IReadOnlySet<string>? Modules = null);

/// <summary>
/// Makes the report from what the reader found: what Eolent proposes, then the description's names, and over both what the owner changed in the report before. The same database, report and description give the same report.
/// </summary>
internal static class ImportPlanner
{
    private const string IdentifierColumn = "eolent_id";
    private const string VersionColumn = "eolent_version";

    private static readonly string[] DjangoTables = ["django_migrations", "django_content_type", "django_session", "django_admin_log", "django_site"];

    private static readonly string[] CreatedNames = ["createdat", "createdon", "created", "datecreated", "createddate", "creationdate", "datacriacao", "datacadastro"];

    private static readonly string[] UpdatedNames = ["updatedat", "updatedon", "updated", "modifiedat", "modifiedon", "modified", "datemodified", "dateupdated", "lastmodified", "lastupdated", "dataedicao", "dataalteracao", "dataatualizacao"];

    private static readonly (string Id, string Question)[] Questions =
    [
        ("insertsWithoutColumnList", "Does any code insert without a column list (INSERT INTO t VALUES (...)) or read by column position (SELECT * mapped by index)? A new column breaks both."),
        ("ormDropsUnknownColumns", "Does the other application's ORM compare its model with the database and drop or refuse columns it does not know (schema update, push or validate at deploy)?"),
        ("copiesByPosition", "Does any report, ETL job or replication copy these tables by column position or with a fixed column list?"),
        ("triggers", "Are there triggers on these tables that filling the new column would fire with an effect that matters?"),
    ];

    // What is known of every Django application, so that the owner is not asked. Whether something copies the tables by position, and what their triggers do, no framework tells.
    private static readonly Dictionary<string, string> DjangoAnswers = new(StringComparer.Ordinal)
    {
        ["insertsWithoutColumnList"] = "Django's ORM names every column it reads and writes. Only SQL written by hand in the application (raw(), cursor.execute()) can differ: look for it.",
        ["ormDropsUnknownColumns"] = "Django's migrations compare the models with the earlier migrations, never with the database, so they do not see a column that was added beside them.",
    };

    // The reasons the reader itself gives for leaving a table or column out: they go when they no longer hold.
    private static readonly string[] AutomaticReasons = ["no primary key", "a composite primary key", "its primary key", "imported by the module", "listed by the module", "the type ", "foreign key to ", "the reference to ", "a partitioned table", "a foreign table", "a temporal table", "a memory-optimized table", "an external table"];

    private const string NotChosen = "not chosen (--tables)";

    /// <summary>An entity that lost a table is said, not asked: nothing is generated for it, and the rest is.</summary>
    public static bool IsLeftOut(string problem) => problem.StartsWith("the entity ", StringComparison.Ordinal) && problem.Contains(LeftOut, StringComparison.Ordinal);

    private const string LeftOut = " is left out: ";

    public static ImportReport Plan(PlanInput input)
    {
        // Without --tables a repeat proposes nothing for the tables that an earlier choice left out.
        var proposal = input;
        if (input is { Chosen: null, Previous: { } previous })
        {
            var outside = previous.Tables.Where(t => t.Decision == "skip" && t.Reason == NotChosen).Select(t => t.Table).ToHashSet(StringComparer.Ordinal);
            if (outside.Count > 0)
            {
                proposal = input with { Chosen = [.. input.Schema.Tables.Select(t => t.Name).Where(t => !outside.Contains(t))] };
            }
        }

        var auto = Propose(proposal with { Description = null, Previous = null });
        var described = input.Description is null ? auto : Propose(proposal with { Previous = null });
        if (input.Description is not null)
        {
            Describe(described, input.Description, input.Modules);
        }

        var result = input.Previous is null ? described : Merge(input.Previous, auto, described, input.Chosen);
        Finish(result, auto, input);
        return result;
    }

    private static ImportReport Propose(PlanInput input)
    {
        var schema = input.Schema;
        var django = schema.Tables.Exists(t => t.Name == "django_migrations");
        var report = new ImportReport
        {
            Module = input.Module,
            Database = schema.Kind == DbKind.PostgreSql ? "postgresql" : "sqlserver",
            ServerVersion = schema.ServerVersion,
            Schema = schema.Schema,
            Django = django,
            Compatibility = [.. Questions.Select(q => django && DjangoAnswers.TryGetValue(q.Id, out var why)
                ? new ReportQuestion { Id = q.Id, Question = q.Question, Answer = "safe", Why = why }
                : new ReportQuestion { Id = q.Id, Question = q.Question })],
        };

        foreach (var view in schema.Views)
        {
            report.Tables.Add(new ReportTable { Table = view.Name, Decision = "skip", Reason = "a view" });
        }

        foreach (var table in schema.Tables)
        {
            var entry = new ReportTable
            {
                Table = table.Name,
                Comment = table.Comment,
                Rows = table.Rows,
                RowsExact = table.RowsExact,
                Bytes = table.Bytes,
                Triggers = table.Triggers.Count > 0 ? [.. table.Triggers] : null,
                Checks = table.Checks.Count > 0 ? [.. table.Checks.Select(c => c.Definition)] : null,
                // The index of the adoption is not the other application's rule, so an adopted table reads as before.
                Indexed = table.LeadingColumns.Count > 0 ? [.. table.LeadingColumns.Order(StringComparer.Ordinal)] : null,
                Unique = table.Uniques.Exists(u => !u.Columns.Contains(IdentifierColumn)) ? [.. table.Uniques.Where(u => !u.Columns.Contains(IdentifierColumn)).Select(u => u.Columns.ToList())] : null,
            };
            report.Tables.Add(entry);
            var reason = WhyNot(schema, table, django);
            if (reason is null && input.Chosen is not null && !input.Chosen.Contains(table.Name))
            {
                reason = NotChosen;
            }

            if (reason is null && input.Earlier.TryGetValue(table.Name, out var earlier))
            {
                // A report can list a table that none of its entities holds: then no module shows its rows, and saying it is imported would hide that.
                reason = earlier.Held
                    ? $"imported by the module {earlier.Module}"
                    : $"listed by the module {earlier.Module}, which holds it in no entity, so nothing shows its rows: give it an entity in the report of {earlier.Module}, or set its decision to skip there and import it in this module";
            }

            if (reason is not null)
            {
                (entry.Decision, entry.Reason) = ("skip", reason);
                continue;
            }

            var key = table.Column(table.PrimaryKey[0])!;
            entry.Key = new ReportKey { Column = key.Name, Type = FieldType(schema.Kind, key)!, DatabaseType = key.Type, Generated = key.Identity || key.Default is not null, FromDefault = key.Default is not null };
        }

        report.Tables.Sort((a, b) => string.CompareOrdinal(a.Table, b.Table));
        var imported = schema.Tables.Where(t => report.Table(t.Name)!.Decision == "import").OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
        var parents = Parents(schema, imported);
        var prefix = django ? null : Naming.CommonPrefix([.. imported.Select(t => t.Name)], 2);
        report.Entities = ProposeEntities(schema, imported, parents, prefix, django);
        var rootless = Rootless(parents);

        foreach (var table in imported)
        {
            var entry = report.Table(table.Name)!;
            var columnPrefix = ColumnPrefix(table);
            foreach (var column in table.Columns.Where(c => c.Name is not (IdentifierColumn or VersionColumn)))
            {
                entry.Columns.Add(Column(input, report, table, column, columnPrefix, parents.ContainsKey(table.Name), rootless));
            }

            entry.Adoption = Adoption(schema, table, parents.ContainsKey(table.Name), report.Module);
        }

        foreach (var entity in report.Entities)
        {
            entity.DisplayField = DisplayField(report, entity);
            (entity.SortBy, entity.FilterBy) = Lists(report, entity);
        }

        return report;
    }

    /// <summary>Why a table cannot be an entity; null when it can.</summary>
    private static string? WhyNot(DbSchema schema, DbTable table, bool django)
    {
        if (django && (DjangoTables.Contains(table.Name) || table.Name.StartsWith("auth_", StringComparison.Ordinal)))
        {
            return "Django's own table";
        }

        if (table.Name.StartsWith("__EFMigrations", StringComparison.Ordinal) || table.Name == "flyway_schema_history" || table.Name == "sysdiagrams")
        {
            return "a migration tool's own table";
        }

        if (table.Unsupported is not null)
        {
            return table.Unsupported;
        }

        if (table.PrimaryKey.Count == 0)
        {
            return "no primary key";
        }

        if (table.PrimaryKey.Count > 1)
        {
            return "a composite primary key";
        }

        var key = table.Column(table.PrimaryKey[0])!;
        return FieldType(schema.Kind, key) is "string" or "int" or "long" or "guid" ? null : $"its primary key has the type {key.Type}, which is not supported";
    }

    /// <summary>The API type of a column; null when the type is not supported.</summary>
    internal static string? FieldType(DbKind kind, DbColumn column) => (kind, column.BaseType) switch
    {
        (DbKind.PostgreSql, "varchar" or "text" or "bpchar") => "string",
        (DbKind.PostgreSql, "int2" or "int4") => "int",
        (DbKind.PostgreSql, "int8") => "long",
        (DbKind.PostgreSql, "numeric") => column.Precision is null or <= 28 ? "decimal" : null,
        (DbKind.PostgreSql, "bool") => "bool",
        (DbKind.PostgreSql, "timestamp" or "timestamptz") => "datetime",
        (DbKind.PostgreSql, "uuid") => "guid",
        (DbKind.SqlServer, "nvarchar" or "varchar" or "nchar" or "char") => "string",
        (DbKind.SqlServer, "tinyint" or "smallint" or "int") => "int",
        (DbKind.SqlServer, "bigint") => "long",
        (DbKind.SqlServer, "decimal" or "numeric") => column.Precision <= 28 ? "decimal" : null,
        (DbKind.SqlServer, "bit") => "bool",
        (DbKind.SqlServer, "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset") => "datetime",
        (DbKind.SqlServer, "uniqueidentifier") => "guid",
        (_, "date") => "date",
        _ => null,
    };

    private static Dictionary<string, string> Parents(DbSchema schema, List<DbTable> imported)
    {
        var names = imported.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        return schema.SharedKeys.Where(s => names.Contains(s.Child) && names.Contains(s.Parent)).ToDictionary(s => s.Child, s => s.Parent, StringComparer.Ordinal);
    }

    private static List<ReportEntity> ProposeEntities(DbSchema schema, List<DbTable> imported, Dictionary<string, string> parents, string? prefix, bool django)
    {
        string Name(string table) => django
            ? Naming.Entity(table, table.Contains('_', StringComparison.Ordinal) ? table[..(table.IndexOf('_', StringComparison.Ordinal) + 1)] : null, singular: false)
            : Naming.Entity(table, prefix, singular: true);

        List<string> Chain(string table)
        {
            var chain = new List<string> { table };
            while (parents.TryGetValue(chain[0], out var parent) && !chain.Contains(parent))
            {
                chain.Insert(0, parent);
            }

            return chain;
        }

        var chains = imported.ToDictionary(t => t.Name, t => Chain(t.Name), StringComparer.Ordinal);
        var entities = new List<ReportEntity>();
        foreach (var root in imported.Where(t => !parents.ContainsKey(t.Name)))
        {
            var below = imported.Where(t => t.Name != root.Name && chains[t.Name][0] == root.Name).ToList();
            if (below.Count == 0)
            {
                entities.Add(Entity(Name(root.Name), root.Name));
                continue;
            }

            // Django's model inheritance names the key of a child <parent>_ptr_id; another table that shares the key beside such children is a part of them.
            var subclasses = django ? below.Where(t => t.PrimaryKey[0].EndsWith("_ptr_id", StringComparison.Ordinal)).ToList() : [];
            var optional = subclasses.Count == 0 ? [] : below.Where(t => !subclasses.Contains(t) && parents[t.Name] == root.Name && below.All(o => parents[o.Name] != t.Name)).ToList();
            foreach (var child in below.Except(optional))
            {
                var entity = Entity(Name(child.Name), root.Name);
                entity.RequiredParts = chains[child.Name].Skip(1).ToList();
                entity.OptionalParts = [.. optional.Select(o => Part(schema, root, o.Name))];
                entities.Add(entity);
            }

            var rootOnly = Entity(Name(root.Name), root.Name);
            rootOnly.RootOnly = true;
            rootOnly.Note = "every row of the root, read-only, for references to the record itself";
            entities.Add(rootOnly);
        }

        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in entities)
        {
            var name = entity.Name;
            for (var i = 2; !used.Add(entity.Name); i++)
            {
                entity.Name = name + i.ToString(CultureInfo.InvariantCulture);
            }

            entity.Plural = Naming.Plural(entity.Name);
        }

        return entities;

        static ReportEntity Entity(string name, string root) => new() { Name = name, Root = root };
    }

    /// <summary>The tables whose chain of shared keys never reaches a root: they refer to each other, or share the key of tables that do.</summary>
    private static HashSet<string> Rootless(Dictionary<string, string> parents)
    {
        var rootless = new HashSet<string>(StringComparer.Ordinal);
        foreach (var table in parents.Keys)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var current = table;
            while (parents.TryGetValue(current, out var parent) && seen.Add(current))
            {
                current = parent;
            }

            if (seen.Contains(current))
            {
                rootless.Add(table);
            }
        }

        return rootless;
    }

    // Said while one of them is still to be imported: nothing else would show that no entity holds it.
    private static IEnumerable<string> Cycles(ImportReport report, ImportReport auto, DbSchema schema)
    {
        var parents = Parents(schema, [.. schema.Tables.Where(t => auto.Table(t.Name)!.Decision == "import")]);
        var rootless = Rootless(parents);
        var said = new HashSet<string>(StringComparer.Ordinal);
        foreach (var table in rootless.Order(StringComparer.Ordinal))
        {
            var path = new List<string> { table };
            while (!path.Contains(parents[path[^1]]))
            {
                path.Add(parents[path[^1]]);
            }

            var cycle = path[path.IndexOf(parents[path[^1]])..].Order(StringComparer.Ordinal).ToList();
            if (!said.Add(cycle[0]))
            {
                continue;
            }

            var hanging = rootless.Except(cycle).Where(t => Ends(t, cycle)).Order(StringComparer.Ordinal).ToList();
            if (cycle.Concat(hanging).All(t => report.Table(t)?.Decision != "import"))
            {
                continue;
            }

            yield return $"{string.Join(" and ", cycle)}: their primary keys refer to each other, so none of them can be the root of a record and no entity is proposed for them"
                + (hanging.Count == 0 ? "" : $" or for {string.Join(", ", hanging)}, which share their key")
                + ". Leave them all out (decision: skip), or drop one of these foreign keys and import again";
        }

        bool Ends(string table, List<string> cycle)
        {
            for (var steps = 0; steps <= parents.Count; steps++, table = parents[table])
            {
                if (cycle.Contains(table))
                {
                    return true;
                }
            }

            return false;
        }
    }

    // The codes of the root that tell one of the other tables from the rest: all its rows have one value, and the tables do not all have that one.
    private static string Evidence(DbSchema schema, string root, List<string> children, string own)
    {
        var keys = schema.SharedKeys.Where(s => children.Contains(s.Child)).ToList();
        bool Tells(string column) => keys.Where(s => s.SeenWith.ContainsKey(column)).SelectMany(s => s.SeenWith[column].Keys).Distinct(StringComparer.Ordinal).Skip(1).Any();
        var lines = keys.Where(s => s.Child != own)
            .SelectMany(s => s.SeenWith.Where(c => c.Value.Count == 1 && Tells(c.Key)).Select(c => $"{s.Child} has rows where {root}.{c.Key} is {c.Value.Keys.First()}"))
            .Order(StringComparer.Ordinal).ToList();
        return string.Join("; ", lines);
    }

    private static ReportPart Part(DbSchema schema, DbTable root, string table)
    {
        var part = new ReportPart { Table = table };
        var seen = schema.SharedKeys.Find(s => s.Child == table)?.SeenWith.Where(c => c.Value.Count == 1).Select(c => (Column: c.Key, Value: c.Value.Keys.First())).FirstOrDefault();
        if (seen is { Column: not null } found && root.Column(found.Column) is not null)
        {
            (part.ChosenBy, part.Value) = (Naming.Property(found.Column, null, false), found.Value);
        }

        return part;
    }

    private static ReportColumn Column(PlanInput input, ImportReport report, DbTable table, DbColumn column, string? prefix, bool isPart, HashSet<string> rootless)
    {
        var kind = input.Schema.Kind;
        var entry = new ReportColumn { Column = column.Name, DatabaseType = column.Type, Nullable = column.Nullable, Default = column.Default };
        if (table.PrimaryKey[0] == column.Name)
        {
            (entry.Use, entry.Reason) = ("key", isPart ? "shared with the root" : FieldType(kind, column) == "guid" ? "the identifier of the API" : "the key inside the database, never in the API");
            return entry;
        }

        if (column.BaseType == "rowversion")
        {
            (entry.Use, entry.Reason) = ("version", "the version of the row");
            return entry;
        }

        var link = table.ForeignKeys.Find(f => f.Columns.Contains(column.Name));
        var type = FieldType(kind, column);
        if (Sensitive.LooksSecret(column.Name))
        {
            (entry.Use, entry.Reason) = ("secret", "looks like a secret: left out of the API");
        }
        else if (link is not null)
        {
            Reference(input, report, entry, link, rootless);
        }
        else if (type is null)
        {
            (entry.Use, entry.Reason) = ("skip", $"the type {column.Type} is not supported");
        }
        else if (column.Computed)
        {
            (entry.Use, entry.Reason) = ("readOnly", "computed by the database");
        }
        else if (column.Identity)
        {
            (entry.Use, entry.Reason) = ("readOnly", "generated by the database");
        }

        if (entry.Use is "field" or "readOnly" or "reference")
        {
            entry.Property = PropertyName(column.Name, prefix, entry.Use == "reference");
            entry.Type = entry.Use == "reference" ? "guid" : type;
            entry.ConfirmName = Naming.NeedsConfirmation(column.Name);
            if (entry.Use != "reference")
            {
                (entry.Length, entry.Precision, entry.Scale) = (type == "string" ? column.Length : null, column.Precision, column.Scale);
                if (type == "datetime" && column.BaseType is not ("timestamptz" or "datetimeoffset"))
                {
                    entry.Zone = "configured (UTC by default)";
                }

                entry.Codes = column.Codes?.Select(v => new ReportCode { Value = v }).ToList();
            }

            var flat = string.Concat(Naming.Words(column.Name));
            if (type is "datetime" or "date" && (CreatedNames.Contains(flat) || UpdatedNames.Contains(flat)))
            {
                entry.Timestamp = new ReportTimestamp { As = CreatedNames.Contains(flat) ? "createdAt" : "updatedAt" };
            }
        }

        var given = column.Default is not null || column.Identity || column.Computed || column.Nullable || entry.Use == "version";
        if (!given)
        {
            entry.Required = new ReportRequired();
        }
        else if (column.Default is not null && entry.Timestamp is { As: "updatedAt" })
        {
            entry.Required = new ReportRequired { Needed = false };
        }

        return entry;
    }

    private static void Reference(PlanInput input, ImportReport report, ReportColumn entry, DbForeignKey link, HashSet<string> rootless)
    {
        var target = link.Schema == input.Schema.Schema ? report.Table(link.Table) : null;
        input.Earlier.TryGetValue(link.Schema == input.Schema.Schema ? link.Table : link.Schema + "." + link.Table, out var earlier);
        // A reference is resolved by the primary key: a foreign key to another unique column holds a value of that column.
        var onKey = link.Columns.Count == 1 && (target?.Key?.Column ?? earlier?.Key) == link.ReferencedColumns[0];
        // A table without an entity gives nothing to refer to.
        var usable = target is { Decision: "import" } && !rootless.Contains(link.Table);
        if (usable && onKey)
        {
            (entry.Use, entry.References) = ("reference", new ReportReference { Table = link.Table });
        }
        else if (onKey && earlier is { Entity: not null })
        {
            (entry.Use, entry.References) = ("reference", new ReportReference { Table = link.Table, Module = earlier.Module, Entity = earlier.Entity });
        }
        else
        {
            var why = link.Columns.Count > 1 ? "a foreign key over several columns"
                : usable || earlier is { Entity: not null } ? "it refers to a column that is not the primary key"
                : earlier is not null ? $"the module {earlier.Module} has no entity over every row of that table"
                : target is { Decision: "import" } ? "no entity is proposed for that table"
                : "it refers to a table that is not imported (import that table too to get a reference)";
            (entry.Use, entry.Reason) = ("skip", $"foreign key to {link.Table}: {why}; its value is the other application's key and is not shown");
        }
    }

    private static ReportAdoption Adoption(DbSchema schema, DbTable table, bool isPart, string module)
    {
        var existing = table.Column(IdentifierColumn);
        var uuidKey = FieldType(schema.Kind, table.Column(table.PrimaryKey[0])!) == "guid";
        var identifier = isPart ? "none" : uuidKey ? "key" : "add";
        if (identifier == "add" && existing is not null && !AdoptionMarks.AddedIdentifier(schema.Kind, table, module))
        {
            var reusable = FieldType(schema.Kind, existing) == "guid" && existing.Default is not null && table.Uniques.Any(u => u.Valid && u.Columns.Count == 1 && u.Columns[0] == IdentifierColumn);
            identifier = reusable ? "present" : "add";
        }

        var rowversion = table.Columns.Find(c => c.BaseType == "rowversion");
        var version = schema.Kind == DbKind.PostgreSql ? "xmin" : rowversion is null || AdoptionMarks.AddedVersion(table, module) ? "add" : "reuse:" + rowversion.Name;
        return new ReportAdoption { Identifier = identifier, Version = version };
    }

    // What names a record, the best first: a name or a title; a text that says it is a name; a description; a code; else any text every record has.
    private static string? DisplayField(ImportReport report, ReportEntity entity)
    {
        var columns = entity.RequiredParts.Prepend(entity.Root).SelectMany(t => report.Table(t)?.Columns ?? []).Where(c => c.Use == "field" && c.Type == "string")
            // A code (a few values to choose from, or three letters) tells one record from another badly.
            .Where(c => c.Codes is null && c.Length is null or > 3).ToList();
        return (columns.Find(c => c.Property is "name" or "title")
            ?? columns.Find(c => c.Property!.EndsWith("Name", StringComparison.Ordinal) || c.Property.StartsWith("nome", StringComparison.Ordinal) || c.Property.EndsWith("Nome", StringComparison.Ordinal))
            // A long or an empty description names a record badly.
            ?? columns.Find(c => !c.Nullable && c.Length is <= 255 && Describes(c.Property!))
            ?? columns.Find(c => IsCode(c.Property!))
            ?? columns.Find(c => !c.Nullable))?.Property;
    }

    private static bool Describes(string property) => property is "label" || property.StartsWith("descr", StringComparison.Ordinal)
        || property.EndsWith("Desc", StringComparison.Ordinal) || property.EndsWith("Description", StringComparison.Ordinal) || property.EndsWith("Descricao", StringComparison.Ordinal) || property.EndsWith("Label", StringComparison.Ordinal);

    private static bool IsCode(string property) => property is "code" or "codigo";

    private static void Describe(ImportReport report, ImportDescription description, IReadOnlySet<string>? modules)
    {
        foreach (var (key, table) in description.Tables)
        {
            // A names file of `load add` writes <Module>.<table> where two modules have a table of one name. Another module's entry is
            // passed over, whether or not this schema has its table; a module that has no report is a mistake, and is said.
            var name = key;
            if (report.Table(key) is null && key.IndexOf('.', StringComparison.Ordinal) is var dot and > 0)
            {
                var module = key[..dot];
                if (module == report.Module)
                {
                    name = key[(dot + 1)..];
                }
                else if (modules?.Contains(module) == true)
                {
                    continue;
                }
                else
                {
                    throw new ImportException($"the description names \"{key}\": there is no table of that name, and no import/{module}.import.json of a module {module}");
                }
            }
            else if (description.Tables.ContainsKey($"{report.Module}.{key}"))
            {
                // As in `load add`: a name with the module goes before a plain one.
                continue;
            }

            var entry = report.Table(name) ?? throw new ImportException($"the description names the table \"{name}\", which the schema does not have");
            foreach (var (columnName, column) in table.Columns)
            {
                var target = entry.Columns.Find(c => c.Column == columnName) ?? throw new ImportException($"the description names the column \"{name}.{columnName}\", which is not there or whose table is skipped");
                target.Property = column.Property ?? target.Property;
                foreach (var (value, codeName) in column.Codes)
                {
                    target.Codes ??= [];
                    if (target.Codes.Find(c => c.Value == value) is not { } code)
                    {
                        target.Codes.Add(code = new ReportCode { Value = value });
                        target.Codes.Sort((a, b) => string.CompareOrdinal(a.Value, b.Value));
                    }

                    code.Name = codeName;
                }
            }

            if (table.PartOf is { } part)
            {
                var own = report.Entities.Find(e => !e.RootOnly && e.RequiredParts.Count > 0 && e.RequiredParts[^1] == name);
                var root = own?.Root ?? report.Entities.Find(e => e.OptionalParts.Exists(p => p.Table == name))?.Root
                    ?? throw new ImportException($"the description makes \"{name}\" a part, but it does not share the key of another table");
                if (own is not null)
                {
                    MakeOptional(report, own, name);
                }

                foreach (var chosen in report.Entities.SelectMany(e => e.OptionalParts).Where(p => p.Table == name))
                {
                    (chosen.ChosenBy, chosen.Value) = (part.ChosenBy, part.Value);
                }
            }

            foreach (var entity in report.Entities.Where(e => (e.RootOnly || e.RequiredParts.Count == 0 ? e.Root : e.RequiredParts[^1]) == name && (e.RootOnly || e.Root == name || e.RequiredParts.Count > 0)))
            {
                entity.Name = table.Entity ?? entity.Name;
                entity.Plural = table.Plural ?? (table.Entity is null ? entity.Plural : Naming.Plural(table.Entity));
            }
        }

        foreach (var entity in report.Entities)
        {
            entity.DisplayField = DisplayField(report, entity);
            (entity.SortBy, entity.FilterBy) = Lists(report, entity);
        }
    }

    // The table stops being required: the other entities of the record get it as an optional part, with the parts its own
    // entity had. Without another one, the entity over the root takes it, so that the table never belongs to none.
    private static void MakeOptional(ImportReport report, ReportEntity own, string name)
    {
        report.Entities.Remove(own);
        var targets = report.Entities.Where(e => e.Root == own.Root && !e.RootOnly && !e.RequiredParts.Contains(name)).ToList();
        if (targets.Count == 0)
        {
            var whole = report.Entities.Find(e => e.Root == own.Root && e.RootOnly);
            if (whole is null)
            {
                own.RequiredParts.Remove(name);
                report.Entities.Add(whole = own);
            }

            (whole.RootOnly, whole.Note) = (false, null);
            targets.Add(whole);
        }

        foreach (var target in targets)
        {
            foreach (var table in own.OptionalParts.Select(p => p.Table).Append(name).ToList())
            {
                if (!target.AllTables().Contains(table))
                {
                    var part = own.OptionalParts.Find(p => p.Table == table);
                    target.OptionalParts.Add(new ReportPart { Table = table, ChosenBy = part?.ChosenBy, Value = part?.Value });
                }
            }

            target.OptionalParts.Sort((a, b) => string.CompareOrdinal(a.Table, b.Table));
        }
    }

    // What the database decides: the key cannot be left out or be a field, and what it computes cannot be written.
    private static void Refuse(string table, ReportColumn before, ReportColumn suggested, ReportKey? key)
    {
        var column = $"{table}.{before.Column}";
        if (suggested.Use == "key" && before.Use != "key" && (key is null || key.Column == before.Column) && !(before.Use == "skip" && before.Reason?.StartsWith("the type ", StringComparison.Ordinal) == true))
        {
            throw new ImportException($"{column} is the key of the table and cannot have use \"{before.Use}\": set it back to \"key\", or leave the whole table out (decision: skip)");
        }

        if (suggested is { Use: "readOnly" } && before.Use == "field")
        {
            throw new ImportException($"{column} is {suggested.Reason}, so it cannot be a writable field: set its use to \"readOnly\" or \"skip\"");
        }
    }

    // The lists of an entity name properties: one whose column the database no longer has is taken out of them, or the report could not be generated from.
    private static void Forget(ImportReport previous, ImportReport now, ReportEntity entity, string? display)
    {
        static HashSet<string> Properties(ImportReport report, ReportEntity of)
            => of.AllTables().SelectMany(t => report.Table(t)?.Columns ?? []).Select(static c => c.Property).OfType<string>().ToHashSet(StringComparer.Ordinal);

        // A table that is gone takes its entity out as a whole; its lists stay for when it is back.
        if (entity.AllTables().Any(t => now.Table(t) is null))
        {
            return;
        }

        var gone = Properties(previous, entity);
        gone.ExceptWith(Properties(now, entity));
        if (gone.Count == 0)
        {
            return;
        }

        entity.SortBy?.RemoveAll(gone.Contains);
        entity.FilterBy?.RemoveAll(gone.Contains);
        entity.SearchBy?.RemoveAll(gone.Contains);
        entity.Columns?.RemoveAll(gone.Contains);
        if (entity.DisplayField is { } shown && gone.Contains(shown))
        {
            entity.DisplayField = display;
        }
    }

    /// <summary>The owner's value when they changed it (it differs from what Eolent proposed), else the value of now.</summary>
    private static T Pick<T>(T previous, T auto, T now) => EqualityComparer<T>.Default.Equals(previous, auto) ? now : previous;

    private static List<string>? PickList(List<string>? previous, List<string>? auto, List<string>? now)
        => previous is null || (auto is not null && previous.SequenceEqual(auto, StringComparer.Ordinal)) ? now : previous;

    // What the lists sort and filter by until the owner says otherwise: what a row is named by, the dates and amounts it always has and when it was made; the references and the codes.
    private static (List<string> SortBy, List<string> FilterBy) Lists(ImportReport report, ReportEntity entity)
    {
        var required = entity.RequiredParts.Prepend(entity.Root).SelectMany(t => report.Table(t)?.Columns ?? []).ToList();
        var all = required.Concat(entity.OptionalParts.SelectMany(p => report.Table(p.Table)?.Columns ?? [])).ToList();
        List<string> sort = [.. required.Where(c => !c.Nullable && c.Use is "field" or "readOnly" && c.Property == entity.DisplayField && c.Codes is null).Select(static c => c.Property!)];
        sort.AddRange(required.Where(static c => c is { Nullable: false, Property: not null, Codes: null, Timestamp: null, Use: "field" or "readOnly", Type: "date" or "datetime" or "decimal" }).Select(static c => c.Property!));
        if (required.Exists(c => !c.Nullable && c.Timestamp is { As: "createdAt" }))
        {
            sort.Add("createdAt");
        }

        var covered = report.Entities.SelectMany(static e => e.AllTables()).ToHashSet(StringComparer.Ordinal);
        List<string> filter = [.. all.Where(c => c.Property is not null && ((c.Use == "reference" && (c.References is not { Module: null } to || covered.Contains(to.Table)))
            || (c.Codes is not null && c.Use is "field" or "readOnly"))).Select(static c => c.Property!)];
        return (sort, filter);
    }

    /// <summary>What a list is asked to be sorted or filtered by and cannot be: a reference to a table that no entity covers, for which the module has no property.</summary>
    public static IEnumerable<string> ListedWithoutEntity(ImportReport report, HashSet<(string Table, string Property)>? leftOut = null)
    {
        var covered = report.Entities.SelectMany(static e => e.AllTables()).ToHashSet(StringComparer.Ordinal);
        foreach (var entity in report.Usable())
        {
            var without = entity.AllTables().SelectMany(t => report.Table(t)!.Columns)
                .Where(c => c.Use == "reference" && c.Property is not null && c.References is { Module: null } to && !covered.Contains(to.Table))
                .Select(static c => c.Property!)
                .Concat(leftOut?.Where(c => entity.AllTables().Contains(c.Table)).Select(static c => c.Property) ?? [])
                .ToHashSet(StringComparer.Ordinal);
            foreach (var (list, names) in new[] { ("sortBy", entity.SortBy), ("filterBy", entity.FilterBy) })
            {
                foreach (var name in (names ?? []).Where(without.Contains))
                {
                    yield return $"{entity.Name}: {list} names {name}, which refers to a table without an entity: take it out of {list}, or give the table an entity";
                }
            }
        }
    }

    /// <summary>
    /// What a list is asked to be sorted by and cannot be: a reference, a code, or a value that has no order. The import says it as a problem, so that <c>--generate</c> does not refuse what the import took. A column that may be
    /// empty can be sorted by: its empty values come last.
    /// </summary>
    public static IEnumerable<string> Unsortable(ImportReport report)
    {
        foreach (var entity in report.Usable())
        {
            var columns = entity.AllTables()
                .SelectMany(t => report.Table(t)!.Columns)
                .Where(static c => c.Use is "field" or "readOnly" or "reference")
                .ToList();
            foreach (var name in (entity.SortBy ?? []).Distinct(StringComparer.Ordinal))
            {
                var column = name is "createdAt" or "updatedAt"
                    ? columns.Find(c => c.Timestamp is { Confirmed: true } stamp && stamp.As == name)
                    : columns.Find(c => c.Property == name && c.Timestamp is not { Confirmed: true });
                if (column is null)
                {
                    continue;
                }

                if (column.Use == "reference" || column.Codes is not null || column.Type is not ("string" or "int" or "long" or "decimal" or "date" or "datetime"))
                {
                    yield return $"{entity.Name}: sortBy names {name}, which cannot be sorted by: a list is sorted by a text, a number, a date or a time, not by a code or a reference. Take it out of sortBy";
                }
            }
        }
    }

    // Where the key is a whole number and no field names a record, the owner is asked whether people use the key; an answer stands.
    private static void SettleKeys(ImportReport report)
    {
        var roots = report.Usable().GroupBy(static e => e.Root).ToDictionary(static g => g.Key, static g => g.ToList(), StringComparer.Ordinal);
        foreach (var table in report.Tables.Where(t => t.Decision == "import" && t.Key is not null))
        {
            var key = table.Key!;
            if (key.Shown?.Answer is null)
            {
                var entities = roots.GetValueOrDefault(table.Table);
                var asked = key.Type is "int" or "long" && entities is not null && entities.TrueForAll(static e => e.DisplayField is null);
                key.Shown = asked ? key.Shown ?? new ReportShownKey() : null;
            }
        }

        CheckShownKeys(report);
    }

    /// <summary>Refuses an answer about a shown key that nothing can be made of.</summary>
    public static void CheckShownKeys(ImportReport report)
    {
        var entities = report.Usable().ToList();
        foreach (var table in report.Tables.Where(t => t.Decision == "import" && t.Key?.Shown is { Answer: not null }))
        {
            var (key, shown) = (table.Key!, table.Key!.Shown!);
            if (shown.Answer is not ("yes" or "no"))
            {
                throw new ImportException($"{table.Table}: key.shown.answer is yes, no or null, not \"{shown.Answer}\"");
            }

            if (shown.Answer == "no")
            {
                continue;
            }

            if (key.Type is not ("int" or "long"))
            {
                throw new ImportException($"{table.Table}: key.shown is for a key that is a whole number; the key {key.Column} is not one");
            }

            var taken = entities.Where(e => e.Root == table.Table).SelectMany(static e => e.AllTables()).SelectMany(t => report.Table(t)?.Columns ?? []).Any(c => c.Property == shown.Property);
            if (taken || shown.Property is "id" or "key" or "version" or "createdAt" or "updatedAt" || shown.Property.Length == 0 || !char.IsAsciiLetterLower(shown.Property[0]) || !shown.Property.All(char.IsAsciiLetterOrDigit))
            {
                throw new ImportException($"{table.Table}: key.shown.property is a name in camelCase that no other property of the record has, not \"{shown.Property}\"");
            }
        }
    }

    private const int ColumnCount = 4;

    /// <summary>
    /// The entity that a reference to a table names; null where no entity of the module lies over it. Every table of a record has the key of its root, so the entity is the one the table is a required part of, else
    /// the read-only one over the root (every row), else the first over the root.
    /// </summary>
    public static ReportEntity? Referred(IReadOnlyList<ReportEntity> entities, string table)
        => entities.FirstOrDefault(e => e.AllTables().Contains(table)) is { Root: var root }
            ? entities.FirstOrDefault(e => e.RequiredParts.Contains(table)) ?? entities.Where(e => e.Root == root).OrderByDescending(static e => e.RootOnly).First()
            : null;

    /// <summary>The columns of a list after the one that names the record, where the report does not say them: a code of the record, then in turn a reference with a name, a code or state, an amount and a date.</summary>
    public static List<string> ListColumns(ImportReport report, ReportEntity entity)
    {
        var own = entity.RequiredParts.Prepend(entity.Root).SelectMany(t => report.Table(t)?.Columns ?? []).ToList();
        var columns = own.Concat(entity.OptionalParts.SelectMany(p => report.Table(p.Table)?.Columns ?? []))
            .Where(c => c.Property is not null && c.Use is "field" or "readOnly" or "reference" && c.Timestamp is null or { Confirmed: false } && c.Property != entity.DisplayField
                // A long text is no column.
                && !(c.Type == "string" && c.Use != "reference" && c.Codes is null && c.Length is null or > 500))
            .ToList();
        bool Named(ReportColumn c) => c.References is { } to && (to.Module is not null
            || Referred([.. report.Usable()], to.Table) is { } other && (other.DisplayField is not null || report.Table(other.Root)?.Key?.Shown is { Answer: "yes" }));
        var dates = columns.Where(static c => c.Use != "reference" && c.Type is "date" or "datetime").Select(static c => c.Property!).ToList();
        if (dates.Count == 0 && own.Exists(static c => c.Timestamp is { As: "createdAt", Confirmed: not false }))
        {
            dates.Add("createdAt");
        }

        List<string>[] groups =
        [
            [.. columns.Where(c => c.Use == "reference" && Named(c)).Select(static c => c.Property!)],
            [.. columns.Where(static c => c.Use != "reference" && c.Codes is not null)
                .OrderByDescending(static c => IsState(c.Property!)).ThenByDescending(static c => c.Codes!.Count).Select(static c => c.Property!)],
            [.. columns.Where(static c => c.Use != "reference" && c.Codes is null && c.Type == "decimal")
                .OrderByDescending(static c => c.Property!.Contains("total", StringComparison.OrdinalIgnoreCase)).Select(static c => c.Property!)],
            dates,
        ];
        var code = columns.Find(static c => c.Use != "reference" && c.Codes is null && IsCode(c.Property!))?.Property;
        var picked = groups.Select(static _ => new List<string>()).ToArray();
        var count = code is null ? 0 : 1;
        for (var turn = 0; count < ColumnCount && groups.Any(g => g.Count > turn); turn++)
        {
            for (var i = 0; i < groups.Length && count < ColumnCount; i++)
            {
                if (groups[i].Count > turn)
                {
                    picked[i].Add(groups[i][turn]);
                    count++;
                }
            }
        }

        List<string> chosen = [.. code is null ? Array.Empty<string>() : [code], .. picked.SelectMany(static g => g)];
        chosen.AddRange(columns.Where(c => c.Use != "reference" && !chosen.Contains(c.Property!)).Select(static c => c.Property!).Take(ColumnCount - chosen.Count));
        return chosen;
    }

    /// <summary>A table of this many rows is large enough to say that a search reads all of it.</summary>
    public const long LargeToSearch = 100_000;

    /// <summary>The texts that <c>q</c> searches besides what names the record: the report's own, else the columns shown in the list that are a code or a number by their name, or unique alone.</summary>
    public static List<string> SearchColumns(ImportReport report, ReportEntity entity)
    {
        if (entity.SearchBy is { } chosen)
        {
            return [.. chosen.Distinct(StringComparer.Ordinal).Where(n => n != entity.DisplayField)];
        }

        var shown = entity.Columns ?? ListColumns(report, entity);
        return entity.AllTables().Select(report.Table).OfType<ReportTable>()
            .SelectMany(table => table.Columns
                .Where(c => c.Property is not null && c.Property != entity.DisplayField && shown.Contains(c.Property) && c.Use is "field" or "readOnly" && c.Type == "string" && c.Codes is null)
                .Where(c => !IsPersonal(c.Property!) && !IsPersonal(c.Column)
                    && (IsReferenceNumber(c.Property!) || table.Unique?.Exists(u => u.Count == 1 && u[0] == c.Column) == true)))
            .Select(static c => c.Property!).Distinct(StringComparer.Ordinal).ToList();
    }

    // The words of a property or column name, in lower case: codigo_barras and codigoBarras are codigo and barras.
    private static IEnumerable<string> Words(string name)
    {
        var start = 0;
        for (var i = 1; i <= name.Length; i++)
        {
            if (i == name.Length || name[i] == '_' || (char.IsUpper(name[i]) && !char.IsUpper(name[i - 1])) || (char.IsDigit(name[i]) && !char.IsDigit(name[i - 1])))
            {
                if (name[start..i].Trim('_') is { Length: > 0 } word)
                {
                    yield return word.ToUpperInvariant();
                }

                start = i;
            }
        }
    }

    private static bool IsReferenceNumber(string name) => Words(name).Any(static w => w is "CODE" or "CODIGO" or "NUMBER" or "NUMERO" or "SKU" or "BARCODE" or "EAN" or "REFERENCE" or "REFERENCIA");

    // A number of a person, of their money or one that lets somebody in is never searched unless the owner says so.
    private static bool IsPersonal(string name) => Words(name).Any(static w => w is "CPF" or "CNPJ" or "SSN" or "SIN" or "NIF" or "NIN" or "PESEL" or "RG" or "CNH" or "IBAN" or "PIN" or "OTP"
        or "PASSPORT" or "PASSAPORTE" or "CARD" or "CARTAO" or "ACCOUNT" or "CONTA" or "BANK" or "BANCO" or "CREDIT" or "SOCIAL" or "SECURITY" or "INSURANCE" or "NATIONAL" or "PERSONAL" or "BIRTH"
        or "TAX" or "VAT" or "IDENTITY" or "IDENTIDADE" or "ID" or "DOCUMENT" or "DOCUMENTO" or "LICENSE" or "LICENCE" or "PHONE" or "TELEFONE" or "CELULAR" or "MOBILE"
        or "ACCESS" or "VERIFICATION" or "PASSWORD" or "SENHA" or "SECRET" or "TOKEN" or "RECOVERY" or "INVITE");

    private static bool IsState(string property) => property.Contains("status", StringComparison.OrdinalIgnoreCase) || property.Contains("state", StringComparison.OrdinalIgnoreCase)
        || property.Contains("situacao", StringComparison.OrdinalIgnoreCase) || property.Equals("estado", StringComparison.OrdinalIgnoreCase);

    private static ImportReport Merge(ImportReport previous, ImportReport auto, ImportReport now, IReadOnlyCollection<string>? chosen)
    {
        if (previous.Database != now.Database || previous.Schema != now.Schema)
        {
            throw new ImportException($"the report of the module is of another database or schema ({previous.Database}, {previous.Schema}); use another --module or move the report away");
        }

        foreach (var question in now.Compatibility)
        {
            // The owner's answer wins, also over a ready one, whose reason then goes.
            if (previous.Compatibility.Find(q => q.Id == question.Id)?.Answer is { } answer && answer != question.Answer)
            {
                (question.Answer, question.Why) = (answer, null);
            }
        }

        foreach (var table in now.Tables)
        {
            var was = previous.Table(table.Table);
            var proposed = auto.Table(table.Table)!;
            if (was is null)
            {
                continue;
            }

            // A table the owner skipped stays skipped; --tables chooses anew, and a reason of Eolent's own that no longer holds goes away.
            if (chosen is null && was.Decision == "skip" && table.Decision == "import" && !Automatic(was.Reason))
            {
                (table.Decision, table.Reason) = ("skip", was.Reason);
            }

            if (table.Adoption is not null && was.Adoption is not null)
            {
                // The owner may decline the column; what is there already is read from the database and its marks, not from the old report.
                if (was.Adoption.Version == "absent" && table.Adoption.Version == "add")
                {
                    table.Adoption.Version = "absent";
                }
            }

            if (table.Key is not null && was.Key?.Shown is { } shown)
            {
                table.Key.Shown = shown;
            }

            // A table that is left out keeps what the owner answered, for when it is imported again.
            if (table.Columns.Count == 0 && was.Columns.Count > 0)
            {
                (table.Columns, table.Adoption) = (was.Columns, was.Adoption);
                continue;
            }

            foreach (var column in table.Columns)
            {
                var before = was.Columns.Find(c => c.Column == column.Column);
                var suggested = proposed.Columns.Find(c => c.Column == column.Column);
                if (before is null || suggested is null)
                {
                    continue;
                }

                // A column that the database has in another form now: an answer about the old one is not forced on it, and does not stop the import.
                var another = before.DatabaseType != column.DatabaseType || before.Nullable != column.Nullable || before.Default != column.Default;
                if (!another)
                {
                    Refuse(table.Table, before, suggested, was.Key);
                }

                column.DeclaredReference = before.DeclaredReference;
                var retyped = before.Type != suggested.Type;

                // What the owner may change: leaving a column out, and making a field read-only or writable.
                var leftOut = before.Use == "skip" && suggested.Use != "skip" && !Automatic(before.Reason);
                if (leftOut || (before.Use != suggested.Use && before.Use is "field" or "readOnly" && suggested.Use is "field" or "readOnly" && !(another && suggested.Use == "readOnly")))
                {
                    (column.Use, column.Reason) = (before.Use, before.Reason);
                    column.Property = before.Property ?? column.Property;
                    column.Type ??= before.Type;
                }
                else
                {
                    // The name of an entry that was no field before, or whose declaration the owner now refuses, is made anew.
                    var renew = before.Property is null || (before is { Use: "reference", DeclaredReference.Answer: "no" } && suggested.Use != "reference");
                    column.Property = column.Property is null || renew ? column.Property : Pick(before.Property, suggested.Property, column.Property);
                }

                if ((column.Codes is not null || before.Codes is not null) && !retyped)
                {
                    foreach (var code in before.Codes?.Where(c => c.Name is not null) ?? [])
                    {
                        var target = column.Codes?.Find(c => c.Value == code.Value);
                        if (target is null)
                        {
                            (column.Codes ??= []).Add(target = new ReportCode { Value = code.Value });
                            column.Codes.Sort((a, b) => string.CompareOrdinal(a.Value, b.Value));
                        }

                        target.Name = code.Name;
                    }
                }

                if (column.Timestamp is not null && before.Timestamp is not null)
                {
                    column.Timestamp.As = before.Timestamp.As;
                    column.Timestamp.Confirmed = before.Timestamp.Confirmed;
                }
                else if (before.Timestamp is { Confirmed: true } && !retyped)
                {
                    column.Timestamp = before.Timestamp;
                }

                if (before.Required?.Answer is not null)
                {
                    column.Required ??= new ReportRequired { Needed = false };
                    (column.Required.Answer, column.Required.Value) = (before.Required.Answer, before.Required.Value);
                }
            }
        }

        // The owner's list of entities stands. A table that is new to the report brings its proposal.
        var entities = previous.Entities;
        var known = previous.Tables.Where(t => t.Decision == "import").Select(t => t.Table).ToHashSet(StringComparer.Ordinal);
        // Untouched grouping: what a description now says about it may replace it.
        if (Shape(entities) == Shape(auto.Entities) && Shape(now.Entities) != Shape(auto.Entities))
        {
            foreach (var entity in now.Entities)
            {
                if (entities.Find(e => Same(e, entity)) is { } was)
                {
                    (entity.Writing, entity.Delete) = (was.Writing, was.Delete);
                }
            }

            entities = now.Entities;
        }

        foreach (var entity in entities)
        {
            var proposed = auto.Entities.Find(e => Same(e, entity));
            var described = now.Entities.Find(e => Same(e, entity));
            if (proposed is not null && described is not null)
            {
                entity.Name = Pick(entity.Name, proposed.Name, described.Name);
                entity.Plural = Pick(entity.Plural, proposed.Plural, described.Plural);
                entity.DisplayField = Pick(entity.DisplayField, proposed.DisplayField, described.DisplayField);
                entity.SortBy = PickList(entity.SortBy, proposed.SortBy, described.SortBy);
                entity.FilterBy = PickList(entity.FilterBy, proposed.FilterBy, described.FilterBy);
                entity.FilterBy?.AddRange(Arrived(previous, now, entity).Where(n => described.FilterBy?.Contains(n) == true && !entity.FilterBy.Contains(n)).ToList());
                foreach (var part in entity.OptionalParts)
                {
                    var before = described.OptionalParts.Find(p => p.Table == part.Table);
                    (part.ChosenBy, part.Value) = (part.ChosenBy ?? before?.ChosenBy, part.Value ?? before?.Value);
                }
            }
        }

        foreach (var entity in entities)
        {
            Forget(previous, now, entity, auto.Entities.Find(e => Same(e, entity))?.DisplayField);
        }

        var added = now.Entities.Where(e => e.AllTables().Any(t => !known.Contains(t)) && !entities.Any(x => Same(x, e))).ToList();
        now.Entities = [.. entities, .. added];
        return now;

        // The references that this run brings: their table was not imported, or the column was no reference. A list that the owner keeps could not name them
        // before, and a screen shows the records of another only where the list takes every reference.
        static IEnumerable<string> Arrived(ImportReport previous, ImportReport now, ReportEntity entity)
        {
            foreach (var table in entity.AllTables())
            {
                foreach (var column in now.Table(table)?.Columns ?? [])
                {
                    if (column is not { Use: "reference", Property: { } property, References: { Module: null } to })
                    {
                        continue;
                    }

                    var held = previous.Table(table)?.Columns.Find(c => c.Column == column.Column) is { Use: "reference" } && previous.Table(to.Table)?.Decision == "import";
                    // A table that the owner keeps without an entity has none still: the list could not name it.
                    var nameable = previous.Table(to.Table)?.Decision != "import" || previous.Entities.Any(e => e.AllTables().Contains(to.Table));
                    if (!held && nameable)
                    {
                        yield return property;
                    }
                }
            }
        }

        static bool Automatic(string? reason) => reason is not null && AutomaticReasons.Any(a => reason.StartsWith(a, StringComparison.Ordinal));

        static bool Same(ReportEntity a, ReportEntity b) => a.RootOnly == b.RootOnly && a.Root == b.Root && a.RequiredParts.SequenceEqual(b.RequiredParts);

        static string Shape(List<ReportEntity> list) => string.Join(';', list.Select(e => $"{e.Root}:{string.Join(',', e.RequiredParts)}:{string.Join(',', e.OptionalParts.Select(p => p.Table))}:{e.RootOnly}").Order(StringComparer.Ordinal));
    }

    /// <summary>What follows from the answers: entities that lost a table, what stands against writing, the space, the grants and the risks.</summary>
    private static void Finish(ImportReport report, ImportReport auto, PlanInput input)
    {
        var schema = input.Schema;
        var problems = new List<string>();
        // Such an entity stays in the report, so that it comes back with its table, but nothing is generated for it.
        foreach (var entity in report.Entities)
        {
            var gone = entity.AllTables().Where(t => report.Table(t)?.Decision != "import").ToList();
            if (gone.Count > 0)
            {
                problems.Add($"the entity {entity.Name}{LeftOut}{string.Join(", ", gone)} is not imported");
            }
        }

        if (input.Chosen?.FirstOrDefault(t => report.Table(t) is null) is { } unknown)
        {
            throw new ImportException($"--tables names \"{unknown}\", which the schema does not have");
        }

        foreach (var table in report.Tables.Where(t => t.Decision == "import"))
        {
            var found = schema.Tables.Find(t => t.Name == table.Table)!;
            if (table.Adoption is { Identifier: "add" } && found.Column(IdentifierColumn) is { } identifier)
            {
                var ours = AdoptionMarks.AddedIdentifier(schema.Kind, found, report.Module);
                if (FieldType(schema.Kind, identifier) != "guid" || !ours)
                {
                    var owner = identifier.AddedBy is { } other && other != report.Module ? $"the adoption of the module {other} added it: import as that module" : "it has no mark of this adoption";
                    throw new ImportException($"{table.Table} has a column {IdentifierColumn} that cannot be reused (a uuid with a default and a unique index of its own): {owner}. The import does not rename, change or remove it (hub ADR 0018, decision 7)");
                }
            }

            if (table.Adoption is { Identifier: "add" or "present" } && found.Column(IdentifierColumn) is { Default: null, Nullable: false })
            {
                throw new ImportException($"{table.Table} has a required column {IdentifierColumn} without a default: the import does not reuse it (hub ADR 0018, decision 7)");
            }

            if (found.Column(VersionColumn) is { } version && version.BaseType != "rowversion")
            {
                throw new ImportException($"{table.Table} has a column {VersionColumn} that the database does not maintain: the import does not rename or reuse it (hub ADR 0018, decision 7)");
            }

            table.RowsWithoutPart = null;
        }

        foreach (var root in report.Usable().GroupBy(e => e.Root).Where(g => g.Any(e => e.RootOnly)))
        {
            // "No row without a part" counts every part of the database. With a part that is not imported, rows that have only that one are in no entity over a part, so it is not said then: the screens keep the section
            // of the entity over the root for them.
            if (input.Schema.RowsWithoutPart.TryGetValue(root.Key, out var count)
                && (count > 0 || input.Schema.SharedKeys.Where(s => s.Parent == root.Key).All(s => report.Table(s.Child)?.Decision == "import")))
            {
                report.Table(root.Key)!.RowsWithoutPart = count;
            }
        }

        var unheld = SettleReferences(report, input);
        SettleKeys(report);
        // After the references are settled: a label is made from the property a column ends up with.
        report.Labels = input.Previous is null
            ? ImportLabels.Propose(report, schema, input.Description)
            : ImportLabels.Merge(input.Previous, report, schema, input.Description);

        foreach (var entity in report.Usable().Where(e => e.Writing.Enabled))
        {
            problems.AddRange(AgainstWriting(report, entity).Select(why => $"writing cannot be switched on for {entity.Name}: {why}"));
        }

        foreach (var entity in report.Usable())
        {
            foreach (var part in entity.OptionalParts.Where(p => p.ChosenBy is null || p.Value is null))
            {
                problems.Add($"{entity.Name}: say which value of the root chooses the part {part.Table} (chosenBy, value)");
            }

            var properties = entity.AllTables().SelectMany(t => report.Table(t)!.Columns).Where(c => c.Property is not null).GroupBy(c => c.Property).Where(g => g.Count() > 1).Select(g => g.Key);
            problems.AddRange(properties.Select(p => $"{entity.Name}: two columns give the property {p}; rename one"));
        }

        problems.AddRange((report.Labels?.Entities.SelectMany(static e => new[] { (e.Key, e.Value.One), (e.Key, e.Value.Many) }) ?? [])
            .Concat(report.Labels?.Fields.Select(static f => (f.Key, f.Value)) ?? [])
            .Where(static l => !ImportLabels.IsLabel(l.Item2))
            .Select(static l => $"labels, {l.Item1}: a label is one line of at most 60 characters, without quotes, backslashes, braces, $ or < >"));
        problems.AddRange(ImportLabels.Unfit(report, input.Description)
            .Select(static name => $"labels, names file, {name}: a label is one line of at most 60 characters, without quotes, backslashes, braces, $ or < >"));
        problems.AddRange(ListedWithoutEntity(report, unheld));
        problems.AddRange(Unsortable(report));
        problems.AddRange(Cycles(report, auto, schema));
        problems.AddRange(schema.Tables.Where(t => t.RowSecurity && report.Table(t.Name)!.Decision == "import").OrderBy(t => t.Name, StringComparer.Ordinal)
            .Select(t => $"{t.Name}: row-level security shows this database user only some of the rows, so the counts and codes may be incomplete. Import as a user that sees every row, or leave the table out (decision: skip)"));
        Notes(report, schema);
        problems.AddRange(report.Entities.GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => $"two entities are named {g.Key}; rename one"));

        foreach (var (name, earlier) in input.Earlier)
        {
            // An earlier module's table refers to one of this module: the two modules would depend on each other.
            var back = schema.Tables.Find(t => t.Name == name)?.ForeignKeys.FirstOrDefault(f => f.Schema == schema.Schema && report.Table(f.Table)?.Decision == "import");
            var forward = report.Tables.Where(t => t.Decision == "import").SelectMany(t => t.Columns).Any(c => c.References?.Module == earlier.Module);
            if (back is not null && forward)
            {
                problems.Add($"{name} (module {earlier.Module}) and {back.Table} refer to each other across the two modules: they must be in one module");
            }
        }

        problems.AddRange(About(report, schema.Notes));
        report.Problems = [.. problems.Distinct()];
        report.Space = Space(report);
        report.Grants = Grants(report);
        report.Risks = Risks(report);
        report.Risks.AddRange(NotOurs(report, schema));
        report.Risks.AddRange(About(report, schema.Unchecked));
        var secured = schema.Tables.Where(t => t.RowSecurity && report.Table(t.Name)!.Decision == "import").Select(t => t.Name).Order(StringComparer.Ordinal).ToList();
        if (secured.Count > 0)
        {
            report.Risks.Add($"Row-level security on {string.Join(", ", secured)} limits the application's own database user too: eolent_app sees and changes only the rows that the policies give it. Check the policies before the application runs.");
        }
    }

    // What was said of a table that is left out concerns nobody.
    private static IEnumerable<string> About(ImportReport report, List<DbNote> notes)
        => notes.Where(n => report.Table(n.Table)?.Decision != "skip").Select(n => n.Text);

    /// <summary>The columns of a plan whose rows without a target are worth counting: asked about or declared. A column that is left out has none: its target may have no key to compare with.</summary>
    public static List<(string Table, string Column, string Target)> ReferencesToCount(ImportReport report)
        => [.. report.Tables.Where(t => t.Decision == "import")
            .SelectMany(t => t.Columns.Where(c => c.Use != "skip" && c.DeclaredReference is { Answer: not "no" }).Select(c => (t.Table, c.Column, c.DeclaredReference!.Table)))];

    // Declared references and their questions, then every reference to a table that no entity covers is taken back.
    // Returns the columns that are left out because no entity covers the table they refer to.
    private static HashSet<(string Table, string Property)> SettleReferences(ImportReport report, PlanInput input)
    {
        var schema = input.Schema;
        var covered = report.Usable().SelectMany(e => e.AllTables()).ToHashSet(StringComparer.Ordinal);
        var removed = new HashSet<string>(StringComparer.Ordinal);
        var unheld = new HashSet<(string, string)>();

        // What a reference to a table would say; null when nothing can refer to it.
        ReportReference? To(string name) => input.Earlier.TryGetValue(name, out var earlier)
            ? earlier.Entity is null ? null : new ReportReference { Table = name, Module = earlier.Module, Entity = earlier.Entity }
            : covered.Contains(name) ? new ReportReference { Table = name } : null;

        string? KeyType(string name) => schema.Tables.Find(t => t.Name == name) is { PrimaryKey.Count: 1, Unsupported: null } target ? FieldType(schema.Kind, target.Column(target.PrimaryKey[0])!) : null;

        static bool Fits(string? column, string? key) => column is not null && key is not null && (column == key || (column is "int" or "long" && key is "int" or "long"));

        foreach (var table in report.Tables.Where(t => t.Decision == "import"))
        {
            var found = schema.Tables.Find(t => t.Name == table.Table)!;
            var prefix = ColumnPrefix(found);
            foreach (var column in table.Columns)
            {
                var read = found.Column(column.Column)!;
                var type = FieldType(schema.Kind, read);
                var name = $"{table.Table}.{column.Column}";
                var declared = column.DeclaredReference;
                if (declared is { Answer: not (null or "yes" or "no") })
                {
                    throw new ImportException($"{name}: declaredReference.answer is yes, no or null, not \"{declared.Answer}\"");
                }

                var link = found.ForeignKeys.Find(f => f.Columns.Contains(column.Column));
                if (link is not null)
                {
                    if (declared is { Answer: "yes" } && declared.Table != link.Table)
                    {
                        throw new ImportException($"{name} has a foreign key to {link.Table}, so the reference comes from it: remove its declaredReference");
                    }

                    column.DeclaredReference = null;
                }
                else if (declared is { Answer: "yes" })
                {
                    if (column.Use is "key" or "secret" or "version")
                    {
                        throw new ImportException($"{name} has use \"{column.Use}\" and cannot hold a declared reference: remove its declaredReference");
                    }

                    if (schema.Tables.All(t => t.Name != declared.Table))
                    {
                        throw new ImportException($"{name}: declaredReference names the table \"{declared.Table}\", which the schema does not have");
                    }

                    if (To(declared.Table) is null)
                    {
                        if (column.Use is "field" or "readOnly" or "reference")
                        {
                            var why = input.Earlier.TryGetValue(declared.Table, out var holder) ? $"the module {holder.Module} has no entity over every row of that table" : $"{declared.Table} is not imported (import that table too to get a reference)";
                            LeaveOut(column, prefix, $"the reference to {declared.Table} is declared, but {why}; its value is the other application's key and is not shown");
                        }
                    }
                    else if (!Fits(type, KeyType(declared.Table)))
                    {
                        throw new ImportException($"{name} cannot refer to {declared.Table}: its type {read.Type} does not fit the key of that table");
                    }
                    else if (column.Use is "field" or "readOnly" or "reference")
                    {
                        Refer(column, To(declared.Table)!, prefix);
                    }
                }
                else if (declared?.Answer is null)
                {
                    column.DeclaredReference = null;
                    if (column.Use is "field" or "readOnly")
                    {
                        // The owner may have written the table without an answer; else the name may suggest one.
                        var target = declared is not null && To(declared.Table) is not null && Fits(type, KeyType(declared.Table))
                            ? declared.Table
                            : Suggest(report, input, table.Table, column.Column, t => To(t) is not null && Fits(type, KeyType(t)));
                        column.DeclaredReference = target is null ? null : new ReportDeclaredReference { Table = target };
                    }
                }

                if (column.DeclaredReference is { } asked)
                {
                    asked.RowsWithoutTarget = schema.MissingTargets.TryGetValue((table.Table, column.Column, asked.Table), out var missing) ? missing : null;
                }

                if (column is { Use: "reference", References: { Module: null } reference } && !covered.Contains(reference.Table))
                {
                    if (column.Property is { } gone)
                    {
                        unheld.Add((table.Table, gone));
                    }

                    LeaveOut(column, prefix, $"foreign key to {reference.Table}: it refers to a table that is not imported (import that table too to get a reference); its value is the other application's key and is not shown");
                }
            }
        }

        foreach (var entity in report.Entities.Where(e => e.DisplayField is not null && removed.Contains(e.DisplayField)))
        {
            entity.DisplayField = DisplayField(report, entity);
        }

        return unheld;

        void LeaveOut(ReportColumn column, string? prefix, string reason)
        {
            if (column.Property is not null)
            {
                removed.Add(column.Property);
                // A name the owner gave is kept for when the table is imported again.
                if (column.Property == PropertyName(column.Column, prefix, reference: false) || column.Property == PropertyName(column.Column, prefix, reference: true))
                {
                    column.Property = null;
                }
            }

            (column.Use, column.Reason, column.References) = ("skip", reason, null);
            (column.Type, column.Length, column.Precision, column.Scale) = (null, null, null, null);
            (column.Zone, column.ConfirmName, column.Codes, column.Timestamp) = (null, false, null, null);
        }

        void Refer(ReportColumn column, ReportReference reference, string? prefix)
        {
            // A name the owner gave stays.
            if (column.Property is null || column.Property == PropertyName(column.Column, prefix, reference: false))
            {
                if (column.Property is not null)
                {
                    removed.Add(column.Property);
                }

                column.Property = PropertyName(column.Column, prefix, reference: true);
            }

            (column.Use, column.Reason, column.References, column.Type) = ("reference", null, reference, "guid");
            (column.Length, column.Precision, column.Scale, column.Zone, column.Codes, column.Timestamp) = (null, null, null, null, null, null);
            column.ConfirmName = Naming.NeedsConfirmation(column.Column);
        }
    }

    // A column such as customer_id, id_customer or customerid and a table of customers: the one such table, if there is one.
    private static string? Suggest(ImportReport report, PlanInput input, string table, string column, Func<string, bool> possible)
    {
        var words = Naming.Words(column).ToList();
        var flat = string.Concat(words);
        var stems = new[] { flat.EndsWith("id", StringComparison.Ordinal) ? flat[..^2] : null, words.Count > 1 && words[0] == "id" ? string.Concat(words.Skip(1)) : null };
        var names = input.Schema.Tables.Select(t => t.Name).ToList();
        var prefix = report.Django ? null : Naming.CommonPrefix([.. report.Tables.Where(t => t.Decision == "import").Select(t => t.Table)], 2);
        string Stem(string name) => report.Django && name.Contains('_', StringComparison.Ordinal) ? name[(name.IndexOf('_', StringComparison.Ordinal) + 1)..] : name;
        var targets = names.Where(t => stems.Contains(Naming.Entity(Stem(t), prefix, singular: true), StringComparer.OrdinalIgnoreCase) && possible(t)).ToList();
        return targets.Count == 1 && !(targets[0] == table && input.Schema.Tables.Find(t => t.Name == table)!.PrimaryKey.Contains(column)) ? targets[0] : null;
    }

    private static string? ColumnPrefix(DbTable table)
        => Naming.CommonPrefix([.. table.Columns.Where(c => !c.Name.StartsWith("eolent_", StringComparison.Ordinal)).Select(c => c.Name)], 3);

    // A property of the name of one that every entity has takes "source" in front.
    private static string PropertyName(string column, string? prefix, bool reference)
    {
        var property = Naming.Property(column, prefix, reference);
        return property is "id" or "version" or "createdAt" or "updatedAt" or "deletedAt" or "deletedBy"
            ? "source" + char.ToUpperInvariant(property[0]) + property[1..]
            : property;
    }

    // The note is Eolent's own question about a record over several tables, asked while it is open and only where a code of the root suggests it.
    private static void Notes(ImportReport report, DbSchema schema)
    {
        foreach (var entity in report.Entities.Where(e => !e.RootOnly))
        {
            var siblings = report.Entities.Where(e => !e.RootOnly && e.Root == entity.Root && e.RequiredParts.Count > 0).ToList();
            if (entity.OptionalParts.Count > 0)
            {
                entity.Note = entity.OptionalParts.TrueForAll(p => p.ChosenBy is not null && p.Value is not null) ? null : "confirm which value chooses each optional part";
                continue;
            }

            var evidence = entity.RequiredParts.Count > 0 && siblings.Count > 1 && siblings.TrueForAll(e => e.OptionalParts.Count == 0)
                ? Evidence(schema, entity.Root, [.. siblings.Select(e => e.RequiredParts[^1])], entity.RequiredParts[^1])
                : "";
            entity.Note = evidence.Length > 0
                ? $"is another table of this record a part of this entity, chosen by a value of the root? Then move it to optionalParts and remove its own entity ({evidence})"
                : null;
        }
    }

    /// <summary>What still stands against switching writing on for an entity (hub ADR 0018, decisions 14 and 15); the generator refuses while there is anything.</summary>
    public static IEnumerable<string> AgainstWriting(ImportReport report, ReportEntity entity)
    {
        if (entity.RootOnly)
        {
            yield return "an entity over the root alone is always read-only";
        }

        if (entity.Writing.OtherApplicationKeepsOtherDataUpToDate != "no")
        {
            yield return "the other application must not keep other data up to date from these tables (otherApplicationKeepsOtherDataUpToDate: no)";
        }

        if (entity.Writing.OtherApplicationStoppedWriting is not ("yes" or "no"))
        {
            yield return "answer whether the other application has stopped writing these tables (otherApplicationStoppedWriting)";
        }

        if (KeyCannotBeReadBack(report, report.Table(entity.Root)!))
        {
            yield return $"{entity.Root} has triggers and its key comes from a default: on SQL Server the key of a new record cannot be read back from such a table, only that of an identity column";
        }

        foreach (var table in entity.AllTables())
        {
            var columns = report.Table(table)!.Columns;
            foreach (var column in columns.Where(c => c.Required is { Needed: true } r && c.Use != "key" && (r.Answer is not ("request" or "fixed" or "timeOfCreate" or "timeOfChange") || (r.Answer == "fixed" && r.Value is null) || (r.Answer == "request" && c.Use is not ("field" or "reference")))))
            {
                yield return $"{table}.{column.Column} is required and has no answer that gives it a value";
            }
        }
    }

    // The generated code saves a table with triggers without OUTPUT, and then SQL Server tells only the key an identity column gave (scope_identity).
    private static bool KeyCannotBeReadBack(ImportReport report, ReportTable table)
        => report.Database == "sqlserver" && table is { Triggers: not null, Key.FromDefault: true };

    // Columns with the names of the adoption that it did not add: used as they are, and no rollback removes them.
    private static IEnumerable<string> NotOurs(ImportReport report, DbSchema schema)
    {
        foreach (var table in report.Tables.Where(t => t.Decision == "import"))
        {
            var found = schema.Tables.Find(t => t.Name == table.Table)!;
            if (table.Adoption!.Identifier == "present" && !AdoptionMarks.AddedIdentifier(schema.Kind, found, report.Module))
            {
                yield return $"{table.Table}: {IdentifierColumn} is there already and the adoption of this module did not add it. It is used as it is, and the rollback script does not touch it.";
            }

            if (table.Adoption.Version == "reuse:" + VersionColumn)
            {
                yield return $"{table.Table}: {VersionColumn} is there already and the adoption of this module did not add it. It is used as it is, and the rollback script does not touch it.";
            }
        }
    }

    private static ReportSpace Space(ImportReport report)
    {
        var tables = report.Usable().Select(e => e.Root).Distinct().Order(StringComparer.Ordinal)
            .Select(name => report.Table(name)!)
            .Where(t => t.Adoption!.Identifier == "add")
            // Filling writes every row anew (a second copy until the space is reused) and builds one index over 16 bytes a row.
            .Select(t => new ReportSpaceTable { Table = t.Table, Rows = t.Rows, Bytes = t.Bytes, ExtraBytes = t.Bytes + (t.Rows * 45) })
            .ToList();
        return new ReportSpace
        {
            Note = "An estimate of the disk space the fill needs beyond what the tables use now (the transaction log, and on SQL Server the rewrite of a rowversion step, come on top).",
            ExtraBytes = tables.Sum(t => t.ExtraBytes),
            Tables = tables,
        };
    }

    private static List<string> Grants(ImportReport report)
    {
        var postgres = report.Database == "postgresql";
        string Quote(string name) => postgres ? "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";
        var grants = new List<string>
        {
            // A second module of the same database lists the same statements: they must run again.
            postgres ? "CREATE SCHEMA IF NOT EXISTS eolent AUTHORIZATION eolent_app;" : "IF SCHEMA_ID('eolent') IS NULL EXEC('CREATE SCHEMA eolent AUTHORIZATION eolent_app');",
            // The application's own tables are named without a schema: without this its first migration goes into the default one, where its user may create nothing.
            postgres ? "ALTER ROLE eolent_app SET search_path = eolent;" : "ALTER USER eolent_app WITH DEFAULT_SCHEMA = eolent;",
        };
        if (postgres)
        {
            grants.Add($"GRANT USAGE ON SCHEMA {Quote(report.Schema)} TO eolent_app;");
        }

        foreach (var table in report.Usable().SelectMany(e => e.AllTables()).Distinct().Order(StringComparer.Ordinal))
        {
            var writers = report.Usable().Where(e => e.Writing.Enabled && !AgainstWriting(report, e).Any() && e.AllTables().Contains(table)).ToList();
            var rights = writers.Count == 0 ? "SELECT" : writers.Exists(e => e.Delete) ? "SELECT, INSERT, UPDATE, DELETE" : "SELECT, INSERT, UPDATE";
            var on = Quote(report.Schema) + "." + Quote(table);
            grants.Add(postgres ? $"GRANT {rights} ON {on} TO eolent_app;" : $"GRANT {rights} ON OBJECT::{on} TO eolent_app;");
        }

        return grants;
    }

    private static List<string> Risks(ImportReport report)
    {
        var imported = report.Tables.Where(t => t.Decision == "import").ToList();
        var risks = new List<string>
        {
            "Adding a column changes someone else's table: back up first and run the script against a copy, with the other application's own tests, before the real database.",
            "The other application does not check the version: a form it opened before a change made here and saved after it overwrites that change without a word. One program should write a table at a time.",
            "Changes the other application makes are not in the audit log and are not published as events. Rules that only its code enforces are not in the schema and are not enforced here.",
            "The database lets anyone who may update a table change eolent_id, which breaks links to the record. Eolent adds no trigger against it; generated code never writes the column.",
            "A foreign key never appears as a key of the database in the API; a column that holds one to a table that is not imported is left out.",
        };
        if (report.Database == "postgresql")
        {
            risks.Add("The version is PostgreSQL's xmin: every update changes it, also one that changes nothing (a needless 412), and a dump and restore gives every row a new one.");
        }
        else
        {
            risks.Add("SQL Server adds a rowversion column only by writing every row, which blocks the table while it runs: it is a step of its own for a maintenance window.");
        }

        if (imported.Exists(t => t.Triggers is not null))
        {
            risks.Add("These tables have triggers, which the fill fires: " + string.Join(", ", imported.Where(t => t.Triggers is not null).Select(t => $"{t.Table} ({string.Join(", ", t.Triggers!)})")) + ".");
        }

        var unreadable = imported.Where(t => KeyCannotBeReadBack(report, t)).Select(t => t.Table).ToList();
        if (unreadable.Count > 0)
        {
            risks.Add("These tables have triggers and a key that comes from a default, so no entity over one of them can be written on SQL Server, which tells the key of a new row of a table with triggers only for an identity column: "
                + string.Join(", ", unreadable) + ".");
        }

        if (imported.Exists(t => t.Checks is not null))
        {
            risks.Add("Check constraints are not translated into validation rules; the database refuses the value and the request fails.");
        }

        if (report.Django)
        {
            risks.Add("Django: dumpdata and loaddata do not carry eolent_id, so rows loaded again get new identifiers; only a copy of the database keeps them. Defaults in the models are not in the database: each required column needs an answer. A form that was opened in the Django application before a change here, and is saved after it, writes its old values over the change without a warning.");
        }

        return risks;
    }
}
