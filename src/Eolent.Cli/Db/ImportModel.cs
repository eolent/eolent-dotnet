using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Eolent.Cli.Db;

/// <summary>A column of a row class of the generated module.</summary>
internal sealed record GenColumn(ReportColumn Source, string Member, string Clr, bool Nullable)
{
    /// <summary>A column of a table that is written, whose default the database gives when a create leaves it out: the row holds none then.</summary>
    public bool Defaulted { get; init; }

    /// <summary>The key of the table, shown as a number because people use it (<c>key.shown</c>).</summary>
    public bool Number { get; init; }

    /// <summary>The number of a 64-bit key: the API gives it as a string of its digits, because a browser cannot hold every such number. The server still compares and orders it as a number.</summary>
    public bool AsText => Number && Clr == "long";

    /// <summary>What the generated code writes here on its own: <c>fixed</c>, <c>timeOfCreate</c>, <c>timeOfChange</c> or null.</summary>
    public string? Written { get; init; }

    public string Declared => Clr + (Nullable || Defaulted ? "?" : "");
}

/// <summary>A table of the generated module: the row class that maps it. A table may belong to several entities, the class is one.</summary>
internal sealed record GenTable(ReportTable Source, string Class, string KeyColumn, string KeyClr, string IdentifierMember, IReadOnlyList<GenColumn> Columns, string? VersionMember, string? VersionClr, string? VersionColumn)
{
    /// <summary>The key is the identifier of the API (a UUID primary key): there is one property for both.</summary>
    public bool IdentifierIsKey => IdentifierMember == "Key";

    public GenColumn? Find(string column) => Columns.FirstOrDefault(c => c.Source.Column == column);
}

/// <summary>A table of an entity and the name of its range variable in the entity's query.</summary>
internal sealed record GenPart(GenTable Table, string Alias, bool Optional);

/// <summary>One property of an entity's answer.</summary>
internal sealed record GenProperty(string Name, string Wire, string Type, bool Nullable, bool Omit, GenPart Part, GenColumn Column)
{
    /// <summary>The type of the property in the record that the API answers; <see cref="Type"/> is the type it is compared in.</summary>
    public string Declared => (Column.AsText ? "string" : Type) + (Nullable ? "?" : "");
}

/// <summary>A reference to a record: its API identifier is read with the record (same module) or asked of the other module's contracts (an earlier one).</summary>
internal sealed record GenReference(GenProperty Property, string Alias, GenTable? Target, string? Module, string? Entity);

/// <summary>A property a list is sorted or filtered by: <c>createdAt</c> and <c>updatedAt</c> among them.</summary>
internal sealed record GenListed(string Wire, string Name, GenProperty Property, GenReference? Reference);

internal sealed record GenEntity(ReportEntity Source, IReadOnlyList<GenPart> Parts, IReadOnlyList<GenProperty> Properties, IReadOnlyList<GenReference> References, GenProperty? Created, GenProperty? Updated, GenProperty? Display)
{
    /// <summary>The properties the list is sorted by besides <c>id</c>.</summary>
    public IReadOnlyList<GenListed> Sorts { get; init; } = [];

    /// <summary>The properties the list is filtered by besides <c>id</c>.</summary>
    public IReadOnlyList<GenListed> Filters { get; init; } = [];

    /// <summary>The key of the table where people use it as a number; else null.</summary>
    public GenProperty? Number => Properties.FirstOrDefault(static p => p.Column.Number);

    /// <summary>The columns of the list after the one that names the record, as the screens name them.</summary>
    public IReadOnlyList<string> Columns { get; init; } = [];

    /// <summary>The texts that <c>q</c> searches besides what names the record.</summary>
    public IReadOnlyList<GenProperty> Searched { get; init; } = [];

    /// <summary>The schema of the entity's tables.</summary>
    public required string Schema { get; init; }

    /// <summary>Whether the entity can be created and changed: its writing is switched on in the report and nothing stands against it.</summary>
    public bool Writable { get; init; }

    /// <summary>The report switched delete on for an entity that is written (hub ADR 0018, decisions 9 and 13).</summary>
    public bool Deletable { get; init; }

    public string Name => Source.Name;

    public string Plural => Source.Plural;

    public GenTable Root => Parts[0].Table;

    /// <summary>Whether every table of the record has a version, so the record has one.</summary>
    public bool Versioned => Parts.All(p => p.Table.VersionMember is not null);

    public bool Zoned => new[] { Created, Updated }.Concat(Properties).Any(p => p is not null && p.Column.Source.Zone is not null)
        || (Writable && Parts.SelectMany(static p => p.Table.Columns).Any(static c => c.Written is not null && c.Clr == "DateTime"));
}

/// <summary>What the generator writes a module from: an answered report.</summary>
internal sealed record GenModule(ImportReport Report, IReadOnlyList<GenTable> Tables, IReadOnlyList<GenEntity> Entities)
{
    public string Name => Report.Module;

    public string Key => Report.Module.ToLowerInvariant();

    public IEnumerable<string> OtherModules => Entities.SelectMany(e => e.References).Select(r => r.Module).OfType<string>().Distinct().Order(StringComparer.Ordinal);

    public bool Zoned => Entities.Any(e => e.Zoned);

    public bool Writes => Entities.Any(static e => e.Writable);
}

/// <summary>Reads an answered report into the model of a module; <see cref="Open"/> names what has to be answered before.</summary>
internal static class ImportModel
{
    private static readonly string[] Reserved = ["Key", "Id", "Version", "CreatedAt", "UpdatedAt", "Equals", "GetHashCode", "ToString", "GetType", "Read"];

    // Without an entity there is nothing to write; a table belongs to one module, so say which tables another one holds.
    private static string NothingToGenerate(ImportReport report)
    {
        List<string> Of(string start, Func<string, string, string> say) => report.Tables
            .Where(t => t.Decision == "skip" && t.Reason?.StartsWith(start, StringComparison.Ordinal) == true)
            .GroupBy(t => t.Reason![start.Length..].Split(',')[0], StringComparer.Ordinal)
            .Select(g => say(g.Key, string.Join(", ", g.Select(static t => t.Table))))
            .ToList();
        var held = Of("imported by the module ", static (module, tables) => $"the module {module} already holds {tables}");
        // A table that another module only lists is in no entity there: importing into that module alone would change nothing.
        var listed = Of("listed by the module ", static (module, tables) => $"the module {module} lists {tables} and holds them in no entity: give them an entity in the report of {module}, or set their decision to skip there");
        var why = new List<string> { "no entity has all its tables imported" };
        if (held.Count > 0)
        {
            why[0] += $": {string.Join("; ", held)}. A table belongs to one module: choose other tables here (--tables), or import into that module (--module)";
        }

        return string.Join(". ", why.Concat(listed));
    }

    /// <summary>What keeps a module from being generated, in the order of the report; empty when the report is answered.</summary>
    public static IReadOnlyList<string> Open(ImportReport report)
    {
        var open = report.Problems.Where(p => !ImportPlanner.IsLeftOut(p)).ToList();
        open.AddRange(report.Compatibility.Where(q => q.Answer is null).Select(q => $"compatibility.{q.Id} (safe or breaks): {q.Question}"));
        var entities = report.Usable().ToList();
        if (entities.Count == 0)
        {
            open.Add(NothingToGenerate(report));
        }

        foreach (var entity in entities.Where(static e => e.Writing.Enabled))
        {
            open.AddRange(ImportPlanner.AgainstWriting(report, entity).Select(why => $"writing cannot be switched on for {entity.Name}: {why}").Where(line => !open.Contains(line)));
            // The key of a new record comes from the database, or is a new UUID.
            var root = report.Table(entity.Root)!;
            if (root.Key is { Generated: false } key && key.Type != "guid")
            {
                open.Add($"{entity.Name}: the database does not give the key {root.Table}.{key.Column}, so a record cannot be created; leave writing off");
            }
        }

        // Delete is a write: it needs the answers that switching writing on asks for.
        open.AddRange(entities.Where(static e => e.Delete && !e.Writing.Enabled).Select(static e => $"{e.Name}: delete needs writing to be switched on (writing.enabled)"));

        foreach (var table in entities.SelectMany(e => e.AllTables()).Distinct().Select(t => report.Table(t)!))
        {
            // A table that is left out has no rows the module could show or name.
            open.AddRange(table.Columns.Where(c => c is { Use: "reference", References.Module: null } && report.Table(c.References.Table)?.Decision != "import")
                .Select(c => $"{table.Table}.{c.Column} refers to the table {c.References!.Table}, which is not imported: import that table too, or set the column's use to skip"));

            // A name becomes a value of a field, in the API and in the screens: one PascalCase word (spec/api-conventions.md, imported entities).
            open.AddRange(table.Columns.Where(static c => c.Use != "skip").SelectMany(c => (c.Codes ?? []).Where(static x => x.Name is { } name && !EntityDefinition.IsCode(name))
                .Select(x => $"{table.Table}.{c.Column}: the name of the code {x.Value} is \"{x.Name}\", and a name is one PascalCase word, as SaoPaulo: correct the report")));

            open.AddRange(table.Columns.Where(c => c.Timestamp is { Confirmed: null }).Select(c => $"{table.Table}.{c.Column}: is it the time of {(c.Timestamp!.As == "createdAt" ? "create" : "change")} (timestamp.confirmed: true or false)?"));
        }

        return open;
    }

    public static GenModule Build(ImportReport report)
    {
        ImportPlanner.CheckShownKeys(report);
        // The report says it as a problem; this is for one edited after the import.
        if (ImportPlanner.ListedWithoutEntity(report).FirstOrDefault() is { } listed)
        {
            throw new ImportException(listed);
        }

        var entities = report.Usable().ToList();
        var writable = entities.Where(e => e.Writing.Enabled && !e.RootOnly && !ImportPlanner.AgainstWriting(report, e).Any()).ToList();
        var written = writable.SelectMany(static e => e.AllTables()).ToHashSet(StringComparer.Ordinal);
        var tables = new Dictionary<string, GenTable>(StringComparer.Ordinal);
        foreach (var name in entities.SelectMany(e => e.AllTables()).Distinct(StringComparer.Ordinal))
        {
            tables[name] = Table(report.Table(name)!, written.Contains(name));
        }

        var built = entities.Select(e => Entity(e, entities, tables, report, writable.Contains(e))).ToList();
        return new GenModule(report, [.. tables.Values.OrderBy(t => t.Class, StringComparer.Ordinal)], built);
    }

    /// <summary>References to a table that no entity covers: the module has no property for them, so the import and the command name each one.</summary>
    public static IReadOnlyList<(string Column, string Table)> Unreachable(ImportReport report)
    {
        var covered = report.Entities.SelectMany(static e => e.AllTables()).ToHashSet(StringComparer.Ordinal);
        return report.Tables.Where(t => covered.Contains(t.Table))
            .SelectMany(static t => t.Columns.Where(static c => c.Use == "reference" && c.References is { Module: null }).Select(c => (Column: t.Table + "." + c.Column, c.References!.Table)))
            .Where(r => !covered.Contains(r.Table))
            .ToList();
    }

    private static GenTable Table(ReportTable table, bool written)
    {
        var adoption = table.Adoption!;
        var key = table.Columns.First(c => c.Use == "key");
        var keyClr = Clr(table.Key!.Type, key.DatabaseType, key.Zone);
        // A part has no identifier; a UUID key is the identifier.
        var identifier = adoption.Identifier == "key" ? "Key" : adoption.Identifier == "none" ? "" : "Id";
        var columns = new List<GenColumn>();
        var reused = adoption.Version.StartsWith("reuse:", StringComparison.Ordinal) ? adoption.Version[6..] : null;
        // A column the generated code writes on its own is mapped whatever the API does with it.
        string? Own(ReportColumn c) => written && c.Use != "key" && c.Required?.Answer is "fixed" or "timeOfCreate" or "timeOfChange" ? c.Required.Answer : null;
        foreach (var column in table.Columns.Where(c => c.Use is "field" or "readOnly" or "reference" || c.Column == reused || Own(c) is not null))
        {
            var clr = column.Use == "reference" ? OfDatabase(column.DatabaseType) : column.Type is { } type ? Clr(type, column.DatabaseType, column.Zone) : OfHidden(column, column.Column == reused);
            var member = column.Property is not null ? Pascal(column.Property) : column.Column == reused ? "Stamp" : Naming.Pascal(Naming.Words(column.Column));
            if (column.Use == "reference")
            {
                // The column holds the key of another record, of the type the database gives the column.
                member = (member.EndsWith("Id", StringComparison.Ordinal) ? member[..^2] : member) + "Key";
            }
            else if (Reserved.Contains(member))
            {
                member = "Source" + member;
            }

            if (columns.Exists(c => c.Member == member))
            {
                member = "Source" + member;
            }

            columns.Add(new GenColumn(column, member, clr, column.Nullable)
            {
                Written = Own(column),
                Defaulted = written && column.Default is not null && column.Use is "field" or "reference" && Own(column) is null,
            });
        }

        var doubled = columns.GroupBy(static c => c.Member, StringComparer.Ordinal).FirstOrDefault(static g => g.Count() > 1);
        if (doubled is not null)
        {
            throw new ImportException($"{table.Table}: the columns {string.Join(" and ", doubled.Select(static c => c.Source.Column))} would both be named {doubled.Key}: give one another property name");
        }

        var (versionMember, versionClr, versionColumn) = adoption.Version switch
        {
            "xmin" => ("xmin", "uint", "xmin"),
            "add" => ("eolent_version", "byte[]", "eolent_version"),
            "absent" => ((string?)null, (string?)null, (string?)null),
            _ => (columns.First(c => c.Source.Column == reused).Member, columns.First(c => c.Source.Column == reused).Clr, reused),
        };
        return new GenTable(table, Naming.Pascal(Naming.Words(table.Table)) + "Row", key.Column, keyClr, identifier, columns, versionMember, versionClr, versionColumn);
    }

    // The class of a column the report gives no type for: one it keeps out of the API.
    private static string OfHidden(ReportColumn column, bool version)
    {
        var database = column.DatabaseType.Split('(', ' ')[0].ToLowerInvariant();
        return database switch
        {
            _ when version => column.Zone is null ? "DateTimeOffset" : "DateTime",
            "varchar" or "character" or "char" or "nvarchar" or "nchar" or "text" or "ntext" => "string",
            "boolean" or "bool" or "bit" => "bool",
            "numeric" or "decimal" or "money" or "smallmoney" => "decimal",
            "date" => "DateOnly",
            "datetimeoffset" or "timestamptz" => "DateTimeOffset",
            "timestamp" => column.DatabaseType.Contains("with time zone", StringComparison.Ordinal) ? "DateTimeOffset" : "DateTime",
            "datetime" or "datetime2" or "smalldatetime" => "DateTime",
            _ when OfDatabase(database) is { } other && other != "string" => other,
            _ => throw new ImportException($"the column {column.Column} has the type {column.DatabaseType}, which the generated code cannot write"),
        };
    }

    private static GenEntity Entity(ReportEntity entity, List<ReportEntity> all, Dictionary<string, GenTable> tables, ImportReport report, bool writable)
    {
        var parts = new List<GenPart> { new(tables[entity.Root], "root", false) };
        parts.AddRange(entity.RequiredParts.Select((t, i) => new GenPart(tables[t], "p" + (i + 1).ToString(CultureInfo.InvariantCulture), false)));
        parts.AddRange(entity.OptionalParts.Select((t, i) => new GenPart(tables[t.Table], "o" + (i + 1).ToString(CultureInfo.InvariantCulture), true)));

        var properties = new List<GenProperty>();
        var references = new List<GenReference>();
        GenProperty? created = null, updated = null;
        foreach (var part in parts)
        {
            foreach (var column in part.Table.Columns.Where(c => c.Source.Property is not null))
            {
                var source = column.Source;
                // A fixed value is the application's own business: the API does not show it.
                if (writable && column.Written == "fixed")
                {
                    continue;
                }

                var type = source.Use == "reference" ? "Guid" : source.Codes is not null ? "string" : ApiClr(source.Type!);
                // Without a foreign key that the database enforces, a row may name a record that is gone; a record of another
                // module may be one that the module does not answer.
                var nullable = column.Nullable || part.Optional || source is { Use: "reference", References.Enforced: not true } or { Use: "reference", References.Module: not null };
                var name = Pascal(source.Property!);
                if (name == entity.Name || Reserved.Contains(name))
                {
                    name += "Value";
                }

                var property = new GenProperty(name, char.ToLowerInvariant(name[0]) + name[1..], type, nullable, part.Optional, part, column);
                if (source.Timestamp is { Confirmed: true } stamp)
                {
                    if (stamp.As == "createdAt")
                    {
                        created ??= property;
                    }
                    else
                    {
                        updated ??= property;
                    }

                    continue;
                }

                if (source.Use != "reference")
                {
                    properties.Add(property);
                    continue;
                }

                var alias = "r" + (references.Count + 1).ToString(CultureInfo.InvariantCulture);
                if (source.References!.Module is { } module)
                {
                    references.Add(new GenReference(property, alias, null, module, source.References.Entity));
                }
                else
                {
                    // Every table of a record has the root's key, so a reference to a part is one to the root.
                    var root = all.FirstOrDefault(e => e.AllTables().Contains(source.References.Table))?.Root;
                    if (root is null)
                    {
                        continue;
                    }

                    // The entity the reference names: the one the referred table is a required part of, else the read-only one over the root (every row), else the first over the root.
                    var named = all.FirstOrDefault(e => e.RequiredParts.Contains(source.References.Table))
                        ?? all.Where(e => e.Root == root).OrderByDescending(static e => e.RootOnly).First();
                    references.Add(new GenReference(property, alias, tables[root], null, named.Name));
                }

                properties.Add(property);
            }
        }

        if (tables[entity.Root].Source.Key?.Shown is { Answer: "yes" } number)
        {
            var root = parts[0];
            var key = root.Table.Source.Columns.First(c => c.Use == "key");
            var column = new GenColumn(new ReportColumn { Column = key.Column, DatabaseType = key.DatabaseType, Use = "readOnly", Property = number.Property, Type = root.Table.Source.Key!.Type }, "Key", root.Table.KeyClr, false) { Number = true };
            var name = Pascal(number.Property);
            if (name == entity.Name || Reserved.Contains(name))
            {
                throw new ImportException($"{root.Table.Source.Table}: key.shown.property cannot be {number.Property} for {entity.Name}");
            }

            properties.Insert(0, new GenProperty(name, number.Property, ApiClr(root.Table.Source.Key!.Type), false, false, root, column));
        }

        var twice = properties.Select(static p => p.Name).GroupBy(static n => n, StringComparer.Ordinal).FirstOrDefault(static g => g.Count() > 1);
        if (twice is not null)
        {
            throw new ImportException($"{entity.Name} would have two properties named {twice.Key}: give one of the columns another property name");
        }

        // A number that people use names the record unless the report chose another field, or the short id.
        var display = properties.FirstOrDefault(p => p.Column.Source.Property == entity.DisplayField && p.Type == "string" && !p.Part.Optional && p.Column.Source.Codes is null)
            ?? properties.Find(p => p.Column.Number && (entity.DisplayField is null || entity.DisplayField == p.Column.Source.Property));
        GenListed Listed(string name, string list)
        {
            var listed = name == "createdAt" ? created : name == "updatedAt" ? updated : properties.FirstOrDefault(p => p.Column.Source.Property == name);
            if (listed is null)
            {
                throw new ImportException($"{entity.Name}: {list} names {name}, which is not a property of it: correct the report");
            }

            return name is "createdAt" or "updatedAt"
                ? new GenListed(name, char.ToUpperInvariant(name[0]) + name[1..], listed, null)
                : new GenListed(listed.Wire, listed.Name, listed, references.FirstOrDefault(r => r.Property == listed));
        }

        // A column that is named and not shown (left out, a fixed value, a time that was not confirmed) is passed over.
        var known = entity.AllTables().SelectMany(t => report.Table(t)!.Columns).Select(static c => c.Property).OfType<string>().Append("createdAt").ToHashSet(StringComparer.Ordinal);
        bool Shown(string name) => name is "createdAt" or "updatedAt" || !known.Contains(name) || properties.Exists(p => p.Column.Source.Property == name);
        var always = properties.Where(static p => p.Column.Number).Select(static p => p.Column.Source.Property!).ToList();
        var sorts = (entity.SortBy ?? []).Where(Shown).Concat(always).Distinct(StringComparer.Ordinal).Select(n => Listed(n, "sortBy")).ToList();
        if (sorts.Find(static s => s.Reference is not null || s.Property.Nullable || s.Property.Part.Optional || s.Property.Column.Source.Codes is not null
            || s.Property.Type is not ("string" or "int" or "long" or "decimal" or "DateOnly" or "DateTimeOffset")) is { } unsortable)
        {
            throw new ImportException($"{entity.Name}: sortBy names {unsortable.Wire}, which cannot be sorted by: a list is sorted by a text, a number, a date or a time that every record has, not by a code or a reference");
        }

        var filters = (entity.FilterBy ?? []).Where(Shown).Concat(always).Distinct(StringComparer.Ordinal).Select(n => Listed(n, "filterBy")).ToList();
        if (filters.Find(static f => f.Name is "SearchText" or "SortBy" or "Ascending" or "Id"
            || (f.Reference is null && f.Property.Column.Source.Codes is not null && f.Property.Column.Clr is not ("string" or "int" or "long" or "short" or "byte"))) is { } unfiltered)
        {
            throw new ImportException($"{entity.Name}: filterBy names {unfiltered.Wire}, which cannot be filtered by: take it out, or give the column another property name");
        }

        if (entity.Columns?.FirstOrDefault(n => !known.Contains(n) && !properties.Exists(p => p.Column.Source.Property == n)) is { } unknown)
        {
            throw new ImportException($"{entity.Name}: columns names {unknown}, which is not a property of it: correct the report");
        }

        var columns = (entity.Columns ?? ImportPlanner.ListColumns(report, entity)).Distinct(StringComparer.Ordinal)
            .Select(n => n == "createdAt" ? (created is null ? null : "createdAt") : properties.Find(p => p.Column.Source.Property == n)?.Wire)
            .OfType<string>().Where(n => n != display?.Wire).ToList();
        var searched = new List<GenProperty>();
        foreach (var name in ImportPlanner.SearchColumns(report, entity))
        {
            var property = properties.Find(p => p.Column.Source.Property == name && p.Type == "string" && p.Column.Clr == "string" && p.Column.Source.Codes is null)
                ?? throw new ImportException($"{entity.Name}: searchBy names {name}, which is not a text of it: q searches texts that are no codes");
            if (property != display)
            {
                searched.Add(property);
            }
        }

        return new GenEntity(entity, parts, properties, references, created, updated, display) { Searched = searched, Schema = report.Schema, Writable = writable, Deletable = writable && entity.Delete, Sorts = sorts, Filters = filters, Columns = columns };
    }

    /// <summary>The class of a column as the row holds it: narrow integers stay narrow, a time without a zone is a <c>DateTime</c>.</summary>
    private static string Clr(string type, string databaseType, string? zone) => type switch
    {
        "string" => "string",
        "int" when databaseType.StartsWith("tinyint", StringComparison.Ordinal) => "byte",
        "int" when databaseType.StartsWith("smallint", StringComparison.Ordinal) || databaseType == "int2" => "short",
        "datetime" => zone is null ? "DateTimeOffset" : "DateTime",
        _ => ApiClr(type),
    };

    private static string OfDatabase(string databaseType) => databaseType.Split('(', ' ')[0] switch
    {
        "tinyint" => "byte",
        "smallint" or "int2" => "short",
        "integer" or "int" or "int4" => "int",
        "bigint" or "int8" => "long",
        "uuid" or "uniqueidentifier" => "Guid",
        _ => "string",
    };

    private static string ApiClr(string type) => type switch
    {
        "string" => "string",
        "int" => "int",
        "long" => "long",
        "decimal" => "decimal",
        "bool" => "bool",
        "date" => "DateOnly",
        "datetime" => "DateTimeOffset",
        "guid" => "Guid",
        _ => throw new ImportException($"the report names the type {type}, which the generator does not know"),
    };

    public static string Pascal(string property) => char.ToUpperInvariant(property[0]) + property[1..];
}
