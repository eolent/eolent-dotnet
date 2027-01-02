using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Eolent.Cli.Db;

#pragma warning disable CA1305 // What is interpolated into the generated code is text and names, never a number or a date of a culture.

/// <summary>A file of the generated module: in <c>src/&lt;Prefix&gt;.&lt;Module&gt;/</c>, or in its test project.</summary>
internal sealed record GenFile(string Path, string Text, bool Test = false);

/// <summary>
/// The code of a module over tables that another application made (hub ADR 0018): read-only entities over one table or several that share a key. The project files and the solution entries are
/// those of the module template; these files replace its entity.
/// </summary>
internal static class ImportGenerator
{
    private const string Notice = "Changes that the other application makes are not shown in the history of the record.";

    public static IReadOnlyList<GenFile> Files(string prefix, GenModule module, string version, Func<string, string, ReferenceTarget?> external, IReadOnlyList<string> installed, IReadOnlyList<GenModule>? others, bool access = false)
    {
        Narrower(module, others);
        var p = prefix + "." + module.Name;
        var files = new List<GenFile>();
        files.AddRange(module.Tables.Select(t => Row(p, t)));
        files.Add(Model(p, module));
        if (module.Zoned)
        {
            files.Add(Time(p, module));
        }

        foreach (var entity in module.Entities)
        {
            files.Add(Records(p, module, entity));
            files.Add(Contracts(p, module, entity));
            files.Add(Store(prefix, p, module, entity));
            if (entity.Writable)
            {
                files.AddRange(ImportWriteGenerator.Files(prefix, p, module, entity));
            }

            files.Add(Endpoints(p, module, entity));
            files.Add(Definition(p, module, entity, external));
        }

        if (module.Writes)
        {
            files.Add(ImportWriteGenerator.Input(p));
        }

        files.Add(ModuleClass(p, module));
        files.Add(ModuleEndpoints(p, module));
        files.Add(Manifest(p, module, version, access));
        if (module.Writes)
        {
            files.Add(Texts(p, module));
        }
        files.Add(Notes(p, module));
        files.Add(OperationsTest(prefix, p, module, installed));
        if (others is not null)
        {
            files.Add(ImportStoreTests.File(prefix, p, module, others, installed));
            if (module.Writes)
            {
                files.Add(ImportWriteTests.File(prefix, p, module, others, installed));
            }
        }

        return files;
    }

    // The store asks another module by the key of its table: the column that holds it may be narrower than that key, not wider.
    private static void Narrower(GenModule module, IReadOnlyList<GenModule>? others)
    {
        string[] widths = ["byte", "short", "int", "long"];
        foreach (var reference in module.Entities.SelectMany(static e => e.References).Where(static r => r.Module is not null))
        {
            var target = others?.FirstOrDefault(m => m.Name == reference.Module)?.Entities.FirstOrDefault(e => e.Name == reference.Entity);
            var column = reference.Property.Column;
            if (target is not null && Array.IndexOf(widths, target.Root.KeyClr) is >= 0 and var key && Array.IndexOf(widths, column.Clr) > key)
            {
                throw new ImportException($"{reference.Property.Part.Table.Source.Table}.{column.Source.Column} ({column.Source.DatabaseType}) is wider than the key of {reference.Entity} of the module {reference.Module}: set the column's use to skip");
            }
        }
    }

    internal static string Lower(string text) => char.ToLowerInvariant(text[0]) + text[1..];

    internal static string Quote(string text) => "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    internal static GenFile Code(string p, string layer, string folder, string name, IEnumerable<string> usings, string body)
    {
        var text = new StringBuilder();
        foreach (var u in usings.Distinct())
        {
            text.Append("using ").Append(u).Append(";\n");
        }

        if (text.Length > 0)
        {
            text.Append('\n');
        }

        text.Append("namespace ").Append(p).Append('.').Append(layer).Append(";\n\n").Append(body.TrimEnd()).Append('\n');
        return new GenFile($"{p}.{layer}/{folder}{name}.cs", CSharpUsings.Sort(text.ToString()));
    }

    private static GenFile Row(string p, GenTable table)
    {
        var body = new StringBuilder($"/// <summary>A row of the table {table.Source.Table}, which another application owns.</summary>\npublic sealed class {table.Class}\n{{\n");
        var members = new List<string>();
        if (table.IdentifierIsKey)
        {
            members.Add("    /// <summary>The key of the table and the identifier of the API.</summary>\n    public Guid Key { get; set; }\n");
        }
        else
        {
            if (table.IdentifierMember.Length > 0)
            {
                members.Add("    /// <summary>The identifier of the API, given by the database.</summary>\n    public Guid Id { get; set; }\n");
            }

            members.Add($"    /// <summary>The key of the table; it stays inside the application.</summary>\n    public {table.KeyClr} Key {{ get; set; }}{Initialised(table.KeyClr, false)}\n");
        }

        members.AddRange(table.Columns.Select(c => $"    /// <summary>The column {c.Source.Column}.</summary>\n    public {c.Declared} {c.Member} {{ get; set; }}{Initialised(c.Clr, c.Nullable)}\n"));
        body.Append(string.Join('\n', members)).Append("}\n");
        var needsSystem = table.IdentifierMember.Length > 0 || table.Columns.Any(static c => c.Clr is "Guid" or "DateTime" or "DateTimeOffset" or "DateOnly") || table.KeyClr == "Guid";
        return Code(p, "Domain", "Tables/", table.Class, needsSystem ? ["System"] : [], body.ToString());
    }

    private static string Initialised(string clr, bool nullable) => nullable ? "" : clr switch { "string" => " = string.Empty;", "byte[]" => " = [];", _ => "" };

    private static GenFile Model(string p, GenModule module)
    {
        var sqlServer = module.Report.Database == "sqlserver";
        var body = new StringBuilder($"/// <summary>\n/// The tables of the module as the database has them. No migration of the application creates or changes them (<c>ExcludeFromMigrations</c>): the adoption scripts in <c>import/</c> added\n/// what Eolent needs, and another application writes them too.\n/// </summary>\npublic sealed class {module.Name}Model : IModuleModel\n{{\n    /// <inheritdoc />\n    public void Configure(ModelBuilder modelBuilder)\n    {{\n        ArgumentNullException.ThrowIfNull(modelBuilder);\n");
        body.Append(string.Join('\n', module.Tables.Select(t =>
        {
            var lines = new StringBuilder($"        modelBuilder.Entity<{t.Class}>(static table =>\n        {{\n");
            // SQL Server refuses the usual insert and update of EF Core on a table with a trigger; told of one, it writes in the way that works with and without.
            var triggers = sqlServer && t.Source.Triggers is not null && module.Entities.Any(e => e.Writable && e.Parts.Any(x => x.Table == t));
            lines.Append($"            table.ToTable({Quote(t.Source.Table)}, {Quote(module.Report.Schema)}, static t => {(triggers ? "{ t.ExcludeFromMigrations(); t.HasTrigger(\"of_the_other_application\"); }" : "t.ExcludeFromMigrations()")});\n");
            lines.Append($"            table.HasBoundTenant({Quote(module.Key)});\n");
            lines.Append("            table.HasKey(static r => r.Key);\n");
            lines.Append($"            table.Property(static r => r.Key).HasColumnName({Quote(t.KeyColumn)}){(t.Source.Key!.Generated ? ".ValueGeneratedOnAdd()" : ".ValueGeneratedNever()")};\n");
            if (t.IdentifierMember == "Id")
            {
                lines.Append("            table.Property(static r => r.Id).HasColumnName(\"eolent_id\").IsImportedIdentifier();\n");
            }

            foreach (var c in t.Columns)
            {
                lines.Append($"            table.Property(static r => r.{c.Member}).HasColumnName({Quote(c.Source.Column)}){(c.Source.Column == t.VersionColumn ? ".IsConcurrencyToken()" : "")}{(c.Defaulted ? ".HasDefaultValueSql(\"NULL\")" : "")}{(c.Clr == "DateTime" ? $".HasColumnType({Quote(c.Source.DatabaseType)})" : "")};\n");
            }

            if (t.VersionColumn == "xmin")
            {
                lines.Append("            table.Property<uint>(\"xmin\").HasColumnType(\"xid\").IsRowVersion();\n");
            }
            else if (t.VersionColumn == "eolent_version" && sqlServer)
            {
                lines.Append("            table.Property<byte[]>(\"eolent_version\").IsRowVersion();\n");
            }

            return lines.Append("        });\n").ToString();
        })));
        body.Append("    }\n}\n");
        return Code(p, "Infrastructure", "", module.Name + "Model", ["System", "Eolent.Kernel.Data", p + ".Domain", "Microsoft.EntityFrameworkCore"], body.ToString());
    }

    private static GenFile Time(string p, GenModule module)
        => Code(p, "Infrastructure", "", module.Name + "Time", ["System", "Microsoft.Extensions.Configuration"], $$"""
            /// <summary>The zone of the times that the database keeps without one: the setting <c>{{module.Name}}:TimeZone</c> (an IANA name), UTC by default.</summary>
            public sealed class {{module.Name}}Time(IConfiguration configuration)
            {
                private readonly TimeZoneInfo _zone = TimeZoneInfo.FindSystemTimeZoneById(configuration[{{Quote(module.Name + ":TimeZone")}}] is { Length: > 0 } zone ? zone : "UTC");

                /// <summary>The time of the database of an instant.</summary>
                public DateTime Local(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, _zone).DateTime;

                /// <summary>The instant of a time of the database.</summary>
                public DateTimeOffset At(DateTime local)
                {
                    var time = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
                    return new DateTimeOffset(time, _zone.GetUtcOffset(time)).ToUniversalTime();
                }
            }
            """);

    private static GenFile Records(string p, GenModule module, GenEntity entity)
    {
        var members = new List<string> { "    /// <summary>The identifier.</summary>\n    public required Guid Id { get; init; }\n" };
        members.AddRange(entity.Properties.Select(x => (x.Omit && x.Nullable ? "    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]\n" : "")
            + (x.Column.AsText ? "    [RegularExpression(\"^(0|-?[1-9][0-9]*)$\")]\n" : "")
            + $"    public {(x.Nullable ? "" : "required ")}{x.Declared} {x.Name} {{ get; init; }}\n").Select((text, i) => $"    /// <summary>The property {entity.Properties[i].Wire}.</summary>\n" + text));
        if (entity.Created is { } created)
        {
            members.Add($"    /// <summary>When the other application says it was created.</summary>\n    public {(created.Nullable ? "" : "required ")}DateTimeOffset{(created.Nullable ? "?" : "")} CreatedAt {{ get; init; }}\n");
        }

        if (entity.Updated is { } updated)
        {
            members.Add($"    /// <summary>When the other application says it was changed.</summary>\n    public {(updated.Nullable ? "" : "required ")}DateTimeOffset{(updated.Nullable ? "?" : "")} UpdatedAt {{ get; init; }}\n");
        }

        if (entity.Versioned)
        {
            members.Add("    /// <summary>The version of the record, from the versions of its rows; also the <c>ETag</c>.</summary>\n    [JsonRequired]\n    public string Version { get; set; } = string.Empty;\n");
        }

        var coded = entity.Properties.Where(x => x.Column.Source.Codes is { } codes && (entity.Writable || codes.Exists(c => c.Name is not null))).ToList();
        var body = new StringBuilder($"/// <summary>{(entity.Source.RootOnly ? "Every row of the table, whatever its parts" : "A record of " + entity.Root.Source.Table)}, as the API shows it.{(entity.Writable ? "" : " Read-only.")}</summary>\npublic sealed class {entity.Name}{(entity.Versioned ? " : IVersioned" : "")}\n{{\n")
            .Append(string.Join('\n', members)).Append("}\n\n")
            .Append(ImportListCode.Types(entity))
            .Append($"/// <summary>Reads the records; the infrastructure layer implements it.</summary>\npublic interface I{entity.Name}Store\n{{\n")
            .Append($"    /// <summary>One record, or null.</summary>\n    Task<{entity.Name}?> GetAsync(Guid id, CancellationToken cancellationToken);\n\n")
            .Append("    /// <summary>A page of the records that pass the filter, in its order, after the position <paramref name=\"after\"/>; null when there is no such record to start after.</summary>\n")
            .Append($"    Task<{entity.Name}Page?> ListAsync(int limit, {entity.Name}Position? after, {entity.Name}Filter filter, CancellationToken cancellationToken);\n\n")
            .Append($"    /// <summary>How many records the list has.</summary>\n    Task<int> CountAsync({entity.Name}Filter filter, CancellationToken cancellationToken);\n}}\n");
        foreach (var property in coded)
        {
            body.Append($"\n/// <summary>The names of the codes of {property.Wire}; a stored code without a name is shown as stored.</summary>\npublic static class {entity.Name}{property.Name}Codes\n{{\n    /// <summary>The name of a stored code.</summary>\n    public static string Name(string code) => code switch\n    {{\n");
            foreach (var code in property.Column.Source.Codes!.Where(c => c.Name is not null))
            {
                body.Append($"        {Quote(code.Value)} => {Quote(code.Name!)},\n");
            }

            body.Append("        _ => code,\n    };\n");
            if (entity.Writable)
            {
                body.Append("\n    /// <summary>The code that a request's name stands for, or null for any other text.</summary>\n    public static string? Code(string name) => name switch\n    {\n");
                foreach (var code in property.Column.Source.Codes!.DistinctBy(static c => c.Name ?? c.Value))
                {
                    body.Append($"        {Quote(code.Name ?? code.Value)} => {Quote(code.Value)},\n");
                }

                body.Append("        _ => null,\n    };\n");
            }

            body.Append("}\n");
        }

        var usings = new List<string> { "System", "System.Collections.Generic", "System.Threading", "System.Threading.Tasks" };
        if (entity.Versioned)
        {
            usings.Add("Eolent.Kernel.Domain");
        }

        if (entity.Versioned || entity.Properties.Any(x => x.Omit && x.Nullable))
        {
            usings.Add("System.Text.Json.Serialization");
        }

        if (entity.Number is { Column.AsText: true })
        {
            usings.Add("System.ComponentModel.DataAnnotations");
        }

        usings.AddRange(ImportListCode.RecordUsings(entity));
        return Code(p, "Application", "", entity.Name, usings, body.ToString());
    }

    private static GenFile Contracts(string p, GenModule module, GenEntity entity)
        => Code(p, "Contracts", "", entity.Name + "Lookup", ["System", "System.Collections.Generic", "System.Threading", "System.Threading.Tasks"], $$"""
            /// <summary>What another module learns about a record.</summary>
            /// <param name="Id">The identifier.</param>
            /// <param name="Name">What names it to a person.</param>
            public sealed record {{entity.Name}}Info(Guid Id, string Name);

            /// <summary>
            /// The lookups other modules use instead of reading this module's tables (ADR 0009). A module that refers to these records declares the module under <c>dependencies</c>. The keys of the
            /// table are given only here, inside the application, never in the API.
            /// </summary>
            public interface I{{entity.Name}}Lookup
            {
                /// <summary>The records with these identifiers.</summary>
                Task<IReadOnlyList<{{entity.Name}}Info>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

                /// <summary>The keys of the table of the records with these identifiers; an identifier that names none of them is left out.</summary>
                Task<IReadOnlyDictionary<Guid, {{entity.Root.KeyClr}}>> KeysOfIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

                /// <summary>The identifiers of the records with these keys of the table.</summary>
                Task<IReadOnlyDictionary<{{entity.Root.KeyClr}}, Guid>> IdsOfKeysAsync(IReadOnlyCollection<{{entity.Root.KeyClr}}> keys, CancellationToken cancellationToken);
            }
            """);

    private static GenFile Store(string prefix, string p, GenModule module, GenEntity entity)
    {
        var name = entity.Name;
        var root = entity.Root;
        var id = "x.Root." + root.IdentifierMember;
        var external = entity.References.Where(r => r.Module is not null).ToList();
        var lookups = external.Select(r => (r.Module, r.Entity)).Distinct().ToList();
        var ctor = new List<string> { "EolentDbContext context" };
        if (entity.Zoned)
        {
            ctor.Add(module.Name + "Time time");
        }

        ctor.AddRange(lookups.Select(l => $"I{l.Entity}Lookup {Lower(l.Module!)}{l.Entity}"));

        var source = new StringBuilder("    private sealed class Source\n    {\n");
        var query = new StringBuilder($"        from root in context.Set<{root.Class}>().AsNoTracking()\n");
        var init = new List<string>();
        foreach (var part in entity.Parts)
        {
            var member = part.Alias == "root" ? "Root" : ImportModel.Pascal(part.Alias);
            source.Append($"        public {(part.Optional ? "" : "required ")}{part.Table.Class}{(part.Optional ? "?" : "")} {member} {{ get; set; }}\n\n");
            init.Add($"{member} = {part.Alias}");
            if (part.Alias != "root")
            {
                query.Append(part.Optional
                    ? $"        from {part.Alias} in context.Set<{part.Table.Class}>().Where(r => r.Key == root.Key).DefaultIfEmpty()\n"
                    : $"        join {part.Alias} in context.Set<{part.Table.Class}>() on root.Key equals {part.Alias}.Key\n");
            }
        }

        foreach (var r in entity.References.Where(r => r.Target is not null))
        {
            var member = ImportModel.Pascal(r.Alias);
            source.Append($"        public Guid? {member} {{ get; set; }}\n\n");
            query.Append($"        from {r.Alias} in context.Set<{r.Target!.Class}>().Where(t => t.Key == {r.Property.Part.Alias}.{r.Property.Column.Member}).DefaultIfEmpty()\n");
            init.Add($"{member} = (Guid?){r.Alias}.{r.Target.IdentifierMember}");
        }

        var versions = new List<string>();
        if (entity.Versioned)
        {
            for (var i = 0; i < entity.Parts.Count; i++)
            {
                var part = entity.Parts[i];
                var clr = part.Table.VersionClr!;
                var declared = part.Optional && clr is not ("byte[]" or "string") ? clr + "?" : part.Optional ? clr + "?" : clr;
                source.Append($"        public {(part.Optional ? "" : "required ")}{declared} V{i} {{ get; set; }}\n\n");
                var read = $"EF.Property<{clr}>({part.Alias}, {Quote(part.Table.VersionMember!)})";
                init.Add($"V{i} = " + (part.Optional ? $"{part.Alias} == null ? null : ({declared}){read}" : read));
                versions.Add($"x.V{i}");
            }
        }

        source.Length -= 1;
        source.Append("    }\n");
        query.Append("        select new Source { ").Append(string.Join(", ", init)).Append(" };");

        var map = new List<string> { $"Id = x.Root.{root.IdentifierMember}" };
        map.AddRange(entity.Properties.Select(x => $"{x.Name} = {Value(entity, x)}"));
        if (entity.Created is { } created)
        {
            map.Add($"CreatedAt = {Value(entity, created)}");
        }

        if (entity.Updated is { } updated)
        {
            map.Add($"UpdatedAt = {Value(entity, updated)}");
        }

        if (entity.Versioned)
        {
            map.Add($"Version = RowVersions.Combine({string.Join(", ", versions)})");
        }

        var resolve = new StringBuilder();
        foreach (var lookup in lookups)
        {
            var variable = Lower(lookup.Module!) + lookup.Entity;
            foreach (var r in external.Where(r => r.Module == lookup.Module && r.Entity == lookup.Entity))
            {
                var column = r.Property.Column;
                var key = column.Clr;
                var alias = r.Property.Part.Optional ? $"x.{ImportModel.Pascal(r.Property.Part.Alias)}?.{column.Member}" : $"x.{(r.Property.Part.Alias == "root" ? "Root" : ImportModel.Pascal(r.Property.Part.Alias))}.{column.Member}";
                var values = column.Nullable || column.Defaulted || r.Property.Part.Optional
                    ? $"rows.Select(x => {alias}).OfType<{key}>()"
                    : $"rows.Select(x => {alias})";
                resolve.Append($"        var {r.Alias} = await {variable}.IdsOfKeysAsync([.. {values}.Distinct()], cancellationToken).ConfigureAwait(false);\n");
            }
        }

        var search = entity.Display is { Column.Number: false } display ? $"x.{(display.Part.Alias == "root" ? "Root" : ImportModel.Pascal(display.Part.Alias))}.{display.Column.Member}" : null;
        var nameOf = entity.Display is not { } shown ? "x.Id.ToString()"
            : shown.Column.Number && !shown.Column.AsText ? $"x.{shown.Name}.ToString(CultureInfo.InvariantCulture)"
            : $"x.{shown.Name}" + (shown.Nullable ? " ?? string.Empty" : "");
        var keyType = root.KeyClr;
        var lists = ImportListCode.Store(entity, search);

        var body = $$"""
            /// <summary>
            /// Reads the records from the tables. The data layer lets only the bound tenant see them, and a record is there when its required parts are (hub ADR 0018, decision 13).
            /// </summary>
            public sealed class Ef{{name}}Store({{string.Join(", ", ctor)}}) : I{{name}}Store, I{{name}}Lookup
            {
            {{source}}
            {{lists.Order}}    private IQueryable<Source> Query() =>
            {{query}}

                private IQueryable<Source> Filtered(IReadOnlyCollection<Guid>? ids)
                {
                    var rows = Query();
                    if (ids is not null)
                    {
                        var wanted = ids.ToList();
                        rows = rows.Where(x => wanted.Contains({{id}}));
                    }

                    return rows;
                }

            {{lists.Filtered}}
                /// <inheritdoc />
                public async Task<{{name}}?> GetAsync(Guid id, CancellationToken cancellationToken)
                {
                    var rows = await Query().Where(x => {{id}} == id).ToListAsync(cancellationToken).ConfigureAwait(false);
                    return (await ShowAsync(rows, cancellationToken).ConfigureAwait(false)).SingleOrDefault();
                }

            {{lists.List}}
                /// <inheritdoc />
                public async Task<IReadOnlyList<{{name}}Info>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
                {
                    var rows = await Filtered(ids).ToListAsync(cancellationToken).ConfigureAwait(false);
                    return [.. (await ShowAsync(rows, cancellationToken).ConfigureAwait(false)).Select(static x => new {{name}}Info(x.Id, {{nameOf}}))];
                }

                /// <inheritdoc />
                public async Task<IReadOnlyDictionary<Guid, {{keyType}}>> KeysOfIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
                {
                    var wanted = ids.ToList();
                    return await Query().Where(x => wanted.Contains({{id}})).ToDictionaryAsync(static x => x.Root.{{root.IdentifierMember}}, static x => x.Root.Key, cancellationToken).ConfigureAwait(false);
                }

                /// <inheritdoc />
                public async Task<IReadOnlyDictionary<{{keyType}}, Guid>> IdsOfKeysAsync(IReadOnlyCollection<{{keyType}}> keys, CancellationToken cancellationToken)
                {
                    var wanted = keys.ToList();
                    // By the root table alone, as a reference within the module: a record that lacks a part is still the one referred to.
                    return await context.Set<{{root.Class}}>().AsNoTracking().Where(r => wanted.Contains(r.Key)).ToDictionaryAsync(static r => r.Key, static r => r.{{root.IdentifierMember}}, cancellationToken).ConfigureAwait(false);
                }

            {{(lookups.Count == 0
                ? $"    private {(entity.Zoned ? "" : "static ")}Task<List<{name}>> ShowAsync(List<Source> rows, CancellationToken cancellationToken)\n    {{\n        cancellationToken.ThrowIfCancellationRequested();\n        return Task.FromResult(rows.Select(x => new {name}\n        {{\n            {string.Join(",\n            ", map)},\n        }}).ToList());\n    }}"
                : $"    private async Task<List<{name}>> ShowAsync(List<Source> rows, CancellationToken cancellationToken)\n    {{\n{resolve}        return rows.Select(x => new {name}\n        {{\n            {string.Join(",\n            ", map)},\n        }}).ToList();\n    }}")}}
            }
            """;
        var usings = new List<string> { "System", "System.Collections.Generic", "System.Linq", "System.Threading", "System.Threading.Tasks", "Eolent.Kernel.Data", p + ".Application", p + ".Contracts", p + ".Domain", "Microsoft.EntityFrameworkCore" };
        usings.AddRange(lookups.Select(l => $"{prefix}.{l.Module}.Contracts"));
        usings.AddRange(ImportListCode.StoreUsings(entity));
        return Code(p, "Infrastructure", "", name + "Store", usings, body);
    }

    // The value of a property from the rows of the query: converted where the row holds another type, named where it is a code.
    private static string Value(GenEntity entity, GenProperty property)
    {
        var part = property.Part;
        var row = "x." + (part.Alias == "root" ? "Root" : ImportModel.Pascal(part.Alias));
        var column = property.Column;
        var missing = part.Optional;
        var access = row + (missing ? "?." : ".") + column.Member;
        if (column.Defaulted && !column.Nullable && !missing)
        {
            // The column is required in the database, so a row that is read holds a value.
            access += column.Clr is "string" or "byte[]" ? "!" : "!.Value";
        }
        if (column.Source.Use == "reference")
        {
            var reference = entity.References.First(r => r.Property == property);
            if (reference.Target is not null)
            {
                return "x." + ImportModel.Pascal(reference.Alias) + (property.Nullable ? "" : "!.Value");
            }

            return property.Nullable
                ? $"{access} is {{ }} k{reference.Alias} && {reference.Alias}.TryGetValue(k{reference.Alias}, out var i{reference.Alias}) ? i{reference.Alias} : null"
                : $"{reference.Alias}[{access}]";
        }

        var nullable = column.Nullable || missing;
        if (column.Source.Codes is { } codes)
        {
            var text = column.Clr == "string" ? access : nullable ? $"{access}?.ToString(System.Globalization.CultureInfo.InvariantCulture)" : $"{access}.ToString(System.Globalization.CultureInfo.InvariantCulture)";
            var named = codes.Exists(c => c.Name is not null) ? $"{entity.Name}{property.Name}Codes.Name" : null;
            return named is null ? text : nullable ? $"{text} is {{ }} c{property.Name} ? {named}(c{property.Name}) : null" : $"{named}({text})";
        }

        return column.Clr switch
        {
            "DateTime" => nullable ? $"{access} is {{ }} t{property.Name} ? time.At(t{property.Name}) : null" : $"time.At({access})",
            _ when column.AsText => $"{access}.ToString(System.Globalization.CultureInfo.InvariantCulture)",
            _ => access,
        };
    }

    private static GenFile Endpoints(string p, GenModule module, GenEntity entity)
    {
        var name = entity.Name;
        var path = "/api/v1/" + ApiRoute.SegmentOf(entity.Plural);
        var id = ApiRoute.IdParamOf(name);
        var operation = ManifestNamingCamel(module.Name) + entity.Plural;
        var permission = $"{module.Name}.{entity.Plural}.Read";
        var etag = entity.Versioned ? "\n            .EmitsETag()" : "";
        var body = $$"""
            /// <summary>The envelope of the list (spec/api-conventions.md section 5).</summary>
            public sealed record {{name}}ListResponse(IReadOnlyList<{{name}}> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

            /// <summary>The operations of the entity: {{(entity.Deletable ? "it is listed, read, created, changed and deleted" : entity.Writable ? "it is listed, read, created and changed, not deleted" : "it is read-only, so there are no others")}}. {{Notice}}</summary>
            public static class {{name}}Endpoints
            {
                private const string Module = {{module.Name}}Endpoints.Module;

                private const string CursorPurpose = {{Quote(module.Key + "-" + ApiRoute.SegmentOf(entity.Plural))}};

                private static readonly ListQuerySpec Spec = new()
                {
                    Sortable = [{{ImportListCode.Sortable(entity)}}],
                    Filterable = [{{ImportListCode.Filterable(entity)}}],
                    // The order of the key of the table: stable and indexed; the key itself is never shown.
                    DefaultSort = new ListSort("id", Descending: false),
                    Searchable = true,
                };

                /// <summary>Maps the operations of the entity.</summary>
                public static IEndpointRouteBuilder Map{{name}}Operations(this IEndpointRouteBuilder endpoints)
                {
                    ArgumentNullException.ThrowIfNull(endpoints);
                    endpoints.MapGet("{{path}}", (Func<HttpContext, I{{name}}Store, ListCursorCodec, Task<IResult>>)ListAsync)
                        .RequirePermission("{{permission}}")
                        .EolentOperation(Module, "{{operation}}List", Tenancy.TenantScoped, "{{name}}", "The {{entity.Plural}}. {{Notice}}")
                        .EolentList(Spec)
                        .EolentImported()
                        .Produces<{{name}}ListResponse>(StatusCodes.Status200OK);
                    endpoints.MapGet("{{path}}/{{{id}}}", (Func<string, HttpContext, I{{name}}Store, Task<IResult>>)GetAsync)
                        .RequirePermission("{{permission}}")
                        .EolentOperation(Module, "{{operation}}Get", Tenancy.TenantScoped, "{{name}}", "One {{name}}. {{Notice}}")
                        .EolentImported(){{etag}}
                        .Produces<{{name}}>(StatusCodes.Status200OK);{{(entity.Writable ? ImportWriteGenerator.Maps(module, entity, path, id) : "")}}
                    return endpoints;
                }

                private static async Task<IResult> GetAsync(string {{id}}, HttpContext context, I{{name}}Store store)
                {
                    var record = Guid.TryParse({{id}}, out var key) ? await store.GetAsync(key, context.RequestAborted).ConfigureAwait(false) : null;
                    if (record is null)
                    {
                        throw EolentException.NotFound();
                    }
            {{(entity.Versioned ? "\n        context.Response.SetETag(record);" : "")}}
                    return Results.Ok(record);
                }

                {{(entity.Writable ? ImportWriteGenerator.Handlers(entity, path, id) : "")}}private static async Task<IResult> ListAsync(HttpContext context, I{{name}}Store store, ListCursorCodec codec)
                {
                    var request = ListQueryParser.Parse(context.Request, Spec);
                    if (request.Sort.Count > 1)
                    {
                        // One property at a time.
                        throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
                    }

                    var filter = new {{name}}Filter({{ImportListCode.Arguments(entity)}});
                    {{name}}Position? after = null;
                    if (request.Cursor is not null)
                    {
                        var position = codec.Decode(CursorPurpose, request, request.Cursor);
                        after = position is { Count: 2 } && Guid.TryParse(position[1], out var last) ? new {{name}}Position(position[0], last) : throw InvalidCursor();
                    }

                    int? total = request.IncludeTotal ? await store.CountAsync(filter, context.RequestAborted).ConfigureAwait(false) : null;
                    var page = await store.ListAsync(request.Limit, after, filter, context.RequestAborted).ConfigureAwait(false) ?? throw InvalidCursor();
                    var next = page.Next is { } position2 ? codec.Encode(CursorPurpose, request, [position2.Value, position2.Id.ToString()]) : null;
                    return Results.Json(new {{name}}ListResponse(page.Items, next, total));
                }

                private static Guid[]? Ids(ListRequest request, string name)
                    => request.Equal.TryGetValue(name, out var values) ? [.. values.Cast<Guid>()] : null;

                private static EolentValidationException InvalidCursor() => new([ValidationItem.InvalidParameter("cursor")]);
            }
            """;
        var usings = new List<string> { "System", "System.Collections.Generic", "System.Linq", "System.Text.Json.Serialization", "System.Threading.Tasks", "Eolent.Kernel.AspNetCore", "Eolent.Kernel.Errors", "Eolent.Kernel.Manifests", p + ".Application", "Microsoft.AspNetCore.Builder", "Microsoft.AspNetCore.Http", "Microsoft.AspNetCore.Routing" };
        if (entity.Writable)
        {
            usings.Add("System.Text.Json");
        }

        return Code(p, "Api", "", name + "Endpoints", usings, body);
    }

    internal static string ManifestNamingCamel(string module) => char.ToLowerInvariant(module[0]) + module[1..];

    private static GenFile ModuleClass(string p, GenModule module)
    {
        var lines = module.Entities.Select(e => $"        services.TryAddScoped<I{e.Name}Store, Ef{e.Name}Store>();\n        services.TryAddScoped<I{e.Name}Lookup, Ef{e.Name}Store>();\n" + (e.Writable ? $"        services.TryAddScoped<I{e.Name}Writer, Ef{e.Name}Writer>();\n" : ""));
        var body = $$"""
            /// <summary>
            /// The {{module.Name}} module: {{(module.Writes ? "screens" : "read-only screens")}} over tables that another application owns. Its records belong to one tenant, the bound tenant (the setting <c>Eolent:BoundTenants:{{module.Key}}</c>,
            /// or the built-in tenant of a single deployment).
            /// </summary>
            public sealed class {{module.Name}}Module : EolentModule
            {
                /// <inheritdoc />
                public override void ConfigureServices(IServiceCollection services)
                {
                    ArgumentNullException.ThrowIfNull(services);
                    services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, {{module.Name}}Model>());
            {{(module.Zoned ? $"        services.TryAddSingleton<{module.Name}Time>();\n" : "")}}{{string.Concat(lines).TrimEnd()}}
                }
            }
            """;
        return Code(p, "Api", "", module.Name + "Module", ["System", "Eolent.Kernel.Data", "Eolent.Kernel.Modules", p + ".Application", p + ".Contracts", p + ".Infrastructure", "Microsoft.Extensions.DependencyInjection", "Microsoft.Extensions.DependencyInjection.Extensions"], body);
    }

    private static GenFile ModuleEndpoints(string p, GenModule module)
        => Code(p, "Api", "", module.Name + "Endpoints", ["System", "Microsoft.AspNetCore.Routing"], $$"""
            /// <summary>The operations of the module are those of its entities.</summary>
            public static class {{module.Name}}Endpoints
            {
                /// <summary>The module's manifest name.</summary>
                public const string Module = "{{module.Key}}";

                /// <summary>Maps the operations of the module.</summary>
                public static IEndpointRouteBuilder MapEolent{{module.Name}}(this IEndpointRouteBuilder endpoints)
                {
                    ArgumentNullException.ThrowIfNull(endpoints);
            {{string.Join("\n", module.Entities.Select(e => $"        endpoints.Map{e.Name}Operations();"))}}
                    return endpoints;
                }
            }
            """);

    private static GenFile Definition(string p, GenModule module, GenEntity entity, Func<string, string, ReferenceTarget?> external)
    {
        // Where the records are written, the screens require what the create requires, also where the value that is read may be
        // missing: an unenforced reference on a NOT NULL column.
        var requiredToCreate = entity.Writable
            ? ImportWriteGenerator.Fields(entity).Where(static f => f.Required && !f.Part.Optional).Select(static f => f.Name).ToHashSet(StringComparer.Ordinal)
            : null;
        var written = entity.Writable ? ImportWriteGenerator.Fields(entity).Select(static f => f.Name).ToHashSet(StringComparer.Ordinal) : null;
        var fields = entity.Properties.Select(x =>
        {
            var source = x.Column.Source;
            var type = source.Use == "reference" ? FieldType.Guid : source.Codes is not null ? FieldType.String : x.Type switch
            {
                "string" => FieldType.String,
                "int" => FieldType.Int,
                "long" => FieldType.Long,
                "decimal" => FieldType.Decimal,
                "bool" => FieldType.Bool,
                "DateOnly" => FieldType.Date,
                "DateTimeOffset" => FieldType.DateTime,
                _ => FieldType.Guid,
            };
            var values = source.Codes?.Where(c => c.Name is not null).Select(c => c.Name!).ToList();
            var reference = entity.References.FirstOrDefault(r => r.Property == x);
            var required = requiredToCreate?.Contains(x.Name) ?? (!x.Nullable && source.Use != "readOnly" && !x.Column.Defaulted);
            return new EntityField(x.Name, type, required, // A code is shown by its name, which may be longer than the column that holds the code.
                type == FieldType.String ? Math.Max(source.Length ?? 0, values is { Count: > 0 } ? values.Max(static v => v.Length) : 0) : 0, source.Precision ?? 0, source.Scale ?? 0,
                reference?.Entity, values is { Count: > 0 } ? values : null, ReadOnly: written is not null && !written.Contains(x.Name), PeopleNumber: x.Column.Number);
        }).ToList();
        var targets = new Dictionary<string, ReferenceTarget>(StringComparer.Ordinal);
        foreach (var reference in entity.References)
        {
            if (reference.Module is { } other)
            {
                if (external(other, reference.Entity!) is { } described)
                {
                    targets[reference.Property.Name] = described with { Module = other };
                }

                continue;
            }

            var target = module.Entities.First(e => e.Name == reference.Entity);
            targets[reference.Property.Name] = new ReferenceTarget(target.Name, target.Plural, ApiRoute.SegmentOf(target.Plural), ApiRoute.IdParamOf(target.Name), target.Display?.Wire ?? "id", false,
                Label: module.Report.Labels is { } said ? said.Entities.GetValueOrDefault(target.Name)?.One ?? ImportLabels.Words(target.Name) ?? target.Name : null);
        }

        var definition = new EntityDefinition(entity.Name, entity.Plural, fields, Delete: entity.Deletable, Create: entity.Writable, Update: entity.Writable);
        return new GenFile($"entities/{entity.Name}.json", WebDefinition.Text(module.Name, definition, targets, imported: true, createdAt: entity.Created is not null,
            // The screens put a section of these records under a record they refer to, which filters the list by that reference.
            listFilters: FiltersByReferences(entity) && !ShownByItsParts(module, entity),
            sameRecordAs: SameRecordAs(module, entity),
            // A shared table is reached through the entities over its parts where every one of its rows is in one of them.
            menu: !ReachedThroughParts(module, entity),
            // The screens would otherwise pick a text field of their own, also one that may be empty.
            display: entity.Display?.Wire ?? "id",
            columns: entity.Columns,
            labels: Labels(module.Report, entity)));
    }

    private static ScreenLabels? Labels(ImportReport report, GenEntity entity)
    {
        if (report.Labels is not { } labels)
        {
            return null;
        }

        var said = labels.Entities.GetValueOrDefault(entity.Name);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in entity.Properties)
        {
            if (labels.Fields.GetValueOrDefault(ImportLabels.Key(property.Part.Table.Source.Table, property.Column.Source.Column)) is { } label)
            {
                fields[property.Wire] = label;
            }
        }

        return new ScreenLabels(said?.One ?? ImportLabels.Words(entity.Name) ?? entity.Name, said?.Many ?? ImportLabels.Words(entity.Plural) ?? entity.Plural, fields);
    }

    private static bool FiltersByReferences(GenEntity entity) => entity.References.All(r => entity.Filters.Any(f => f.Reference == r));

    // Every row of the entity over the root alone is also a record of an entity over one of its parts, whose section under a
    // referred record shows it: a section of its own would list the same records again. Only when each part of the root has an
    // entity of just that part with such a section, and no row is without a part: otherwise some rows would be in no section.
    private static bool ShownByItsParts(GenModule module, GenEntity entity)
    {
        if (!entity.Source.RootOnly || entity.References.Count == 0 || module.Report.Table(entity.Source.Root)!.RowsWithoutPart != 0)
        {
            return false;
        }

        var over = module.Entities.Where(other => other.Source.Root == entity.Source.Root && !other.Source.RootOnly).ToList();
        var parts = over.SelectMany(static other => other.Source.RequiredParts.Take(1).Concat(other.Source.OptionalParts.Select(static p => p.Table))).Distinct().ToList();
        return parts.Count > 0 && parts.All(part => over.Any(other => other.Source.RequiredParts.Count == 1 && other.Source.RequiredParts[0] == part && FiltersByReferences(other)
            && entity.References.All(r => other.References.Any(x => x.Property.Column.Source.Column == r.Property.Column.Source.Column))));
    }

    // Every row of the entity over the root alone is also a record of an entity over one of its parts, and each part has an entity
    // of just that part: the people under customers and suppliers need no place in the menu of their own.
    private static bool ReachedThroughParts(GenModule module, GenEntity entity)
    {
        if (!entity.Source.RootOnly || module.Report.Table(entity.Source.Root)!.RowsWithoutPart != 0)
        {
            return false;
        }

        var over = module.Entities.Where(other => other.Source.Root == entity.Source.Root && !other.Source.RootOnly).ToList();
        var parts = over.SelectMany(static other => other.Source.RequiredParts.Take(1).Concat(other.Source.OptionalParts.Select(static p => p.Table))).Distinct().ToList();
        return parts.Count > 0 && parts.All(part => over.Any(other => other.Source.RequiredParts.Count == 1 && other.Source.RequiredParts[0] == part));
    }

    // The referred entities whose records include these under the same id: the same first table, and no table that these may lack. A sales order is the sale it is, so the lines of the sale are its lines.
    private static List<string> SameRecordAs(GenModule module, GenEntity entity)
    {
        var own = entity.Parts.Where(static x => !x.Optional).Select(static x => x.Table).ToHashSet();
        var referred = module.Entities.SelectMany(static e => e.References).Where(static r => r.Module is null).Select(static r => r.Entity).ToHashSet(StringComparer.Ordinal);
        return module.Entities.Where(other => other != entity && referred.Contains(other.Name) && other.Root == entity.Root && other.Parts.Where(static x => !x.Optional).All(x => own.Contains(x.Table)))
            .Select(static other => other.Name)
            .ToList();
    }

    // The texts of the refusals that the module's own code gives.
    private static GenFile Texts(string p, GenModule module)
    {
        var texts = new JsonObject();
        foreach (var entity in module.Entities.Where(static e => e.Writable))
        {
            texts[$"{module.Name}.{entity.Name}.Duplicate.Title"] = "Another record has one of these values, and it must be unique; nothing was written";
            if (KeepsRoot(module, entity))
            {
                texts[$"{module.Name}.{entity.Name}.PartOfAnother.Title"] = "This record is also a record of another kind, which deleting it would take along; nothing was written";
            }
        }

        return new GenFile($"{p}.Api/i18n/en.json", texts.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n");
    }

    // A delete of this entity can be refused because another entity keeps a part on the same root (decision 13).
    private static bool KeepsRoot(GenModule module, GenEntity entity) => entity.Deletable && ImportWriteGenerator.Siblings(module, entity).Count > 0;

    private static GenFile Manifest(string p, GenModule module, string version, bool access)
    {
        var permissions = new JsonArray();
        var entities = new JsonArray();
        var operations = new JsonArray();
        foreach (var entity in module.Entities)
        {
            var permission = $"{module.Name}.{entity.Plural}";
            permissions.Add(new JsonObject { ["name"] = permission, ["displayName"] = entity.Plural });
            permissions.Add(new JsonObject { ["name"] = permission + ".Read", ["displayName"] = "Read " + entity.Plural, ["parent"] = permission });
            if (entity.Writable)
            {
                permissions.Add(new JsonObject { ["name"] = permission + ".Create", ["displayName"] = "Create " + entity.Plural, ["parent"] = permission });
                permissions.Add(new JsonObject { ["name"] = permission + ".Update", ["displayName"] = "Change " + entity.Plural, ["parent"] = permission });
            }

            if (entity.Deletable)
            {
                permissions.Add(new JsonObject { ["name"] = permission + ".Delete", ["displayName"] = "Delete " + entity.Plural, ["parent"] = permission });
            }

            entities.Add(new JsonObject { ["name"] = entity.Name, ["tenancy"] = "boundTenant", ["auditing"] = true });
            var path = "/api/v1/" + ApiRoute.SegmentOf(entity.Plural);
            var operation = ManifestNamingCamel(module.Name) + entity.Plural;
            JsonObject Operation(string suffix, string url, string description, string method = "GET", string right = "Read") => new()
            {
                ["operationId"] = operation + suffix,
                ["method"] = method,
                ["path"] = url,
                ["description"] = description,
                ["permission"] = permission + "." + right,
                ["tenancy"] = "tenantScoped",
                ["entity"] = entity.Name,
            };
            operations.Add(Operation("List", path, $"The {entity.Plural}. {Notice}"));
            operations.Add(Operation("Get", path + "/{" + ApiRoute.IdParamOf(entity.Name) + "}", $"One {entity.Name}. {Notice}"));
            if (entity.Writable)
            {
                operations.Add(Operation("Create", path, $"Create a {entity.Name}.", "POST", "Create"));
                operations.Add(Operation("Update", path + "/{" + ApiRoute.IdParamOf(entity.Name) + "}", $"Change a {entity.Name} (JSON Merge Patch).", "PATCH", "Update"));
            }

            if (entity.Deletable)
            {
                operations.Add(Operation("Delete", path + "/{" + ApiRoute.IdParamOf(entity.Name) + "}", $"Delete a {entity.Name}.", "DELETE", "Delete"));
            }
        }

        if (access)
        {
            // What MapEolentAccess declares; the module's manifest check holds the two together.
            operations.Add(new JsonObject
            {
                ["operationId"] = ManifestNamingCamel(module.Name) + "MeAccessGet",
                ["method"] = "GET",
                ["path"] = "/api/v1/me/access",
                ["description"] = "What the current caller may do in the current tenant: the permissions and the features.",
                ["tenancy"] = "tenantScoped",
            });
        }

        var manifest = new JsonObject
        {
            ["manifestVersion"] = "0.2",
            ["name"] = module.Key,
            ["version"] = version,
            ["displayName"] = module.Name,
            ["description"] = $"{(module.Writes ? "Screens" : "Read-only screens")} over tables of the schema {module.Report.Schema} that another application owns. {Notice}",
        };
        if (module.OtherModules.Any())
        {
            manifest["dependencies"] = new JsonArray([.. module.OtherModules.Select(m => (JsonNode)new JsonObject { ["name"] = m.ToLowerInvariant() })]);
        }

        manifest["permissions"] = permissions;
        manifest["entities"] = entities;
        manifest["operations"] = operations;
        if (module.Writes)
        {
            JsonObject Refusal(string code, string description) => new() { ["code"] = code, ["status"] = 409, ["description"] = description };
            var errors = module.Entities.Where(static e => e.Writable).Select(e => (JsonNode)Refusal($"{module.Name}.{e.Name}.Duplicate", $"A unique index of the database refuses the {e.Name}: another record has one of its values."));
            var kept = module.Entities.Where(e => KeepsRoot(module, e)).Select(e => (JsonNode)Refusal($"{module.Name}.{e.Name}.PartOfAnother", $"The {e.Name} is also a record of another entity of the module, so it is not deleted."));
            manifest["errors"] = new JsonArray([.. errors, .. kept]);
            manifest["localization"] = new JsonObject { ["defaultCulture"] = "en", ["resources"] = new JsonArray("i18n/en.json") };
        }

        return new GenFile($"{p}.Api/module.json", manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n");
    }

    private static GenFile Notes(string p, GenModule module)
        => new GenFile("AGENTS.md", $"""
            # The {module.Name} module

            Screens over the schema `{module.Report.Schema}` of a database that another application owns and keeps writing. Generated by `eolent db import` from `import/{module.Name}.import.json`; the code is yours.

            - {(module.Writes ? $"Created and changed through the API, as the report switched writing on: {string.Join(", ", module.Entities.Where(static e => e.Writable).Select(static e => e.Name))}. {(module.Entities.Any(static e => e.Deletable) ? "Deleted: " + string.Join(", ", module.Entities.Where(static e => e.Deletable).Select(static e => e.Name)) + "." : "Nothing is deleted.")} The other application checks no version, so it must have stopped writing these tables, or it can overwrite a change without a word." : "Every entity is read-only.")} **{Notice}** Say so on the screens you build over it.
            - The tables are not in the migrations. The scripts in `import/` added what Eolent needs (`eolent_id`, on SQL Server `eolent_version`); run them before the application, and `rollback` to remove them.
            - The records belong to one tenant: set `Eolent:BoundTenants:{module.Key}` to its id (a single-tenant deployment needs no setting).
            - The key of a table never leaves the server: the API names a row by `eolent_id` (or by its UUID key).
            - A column that looks like a secret, and one of a type that is not supported, is not in the module.
            - A reference that no foreign key enforces is optional: a row that names a record that is gone is shown without it.
            - `auditing` in `module.json` is for what the API writes{(module.Writes ? ": the history holds the changes made through the API, never those of the other application." : ", and this module writes nothing, so the history of its records stays empty.")} The row classes (`…Row`) are not the entities of the manifest: code of yours that saves one records nothing unless it says so with `IAuditTrail`.

            """);

    // The modules it refers to are installed beside it, since the manifest depends on them.
    private static GenFile OperationsTest(string prefix, string p, GenModule module, IReadOnlyList<string> installed)
    {
        // A read-only module asks for reads of its own operations only: a module it refers to may write.
        var reads = module.Writes ? "" : installed.Count == 0
            ? "        Assert.All(operations, static o => Assert.Equal(\"GET\", o.Method));\n"
            : $"        Assert.All(operations.Where(static o => o.Module == \"{module.Key}\"), static o => Assert.Equal(\"GET\", o.Method));\n";
        return new("ManifestOperationsTests.cs", CSharpUsings.Sort($$"""
            using System;{{(!module.Writes && installed.Count > 0 ? "\nusing System.Linq;" : "")}}
            using Eolent.Kernel.AspNetCore;
            using Eolent.Kernel.Modules;
            using {{p}}.Api;{{string.Concat(installed.Select(m => $"\nusing {prefix}.{m}.Api;"))}}
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Routing;
            using Microsoft.Extensions.DependencyInjection;

            namespace {{p}}.Tests;

            /// <summary>The manifest <c>operations</c> of the module are those its endpoints declare{{(module.Writes ? "" : ", all of them reads")}}.</summary>
            public sealed class ManifestOperationsTests
            {
                [Fact]
                public void The_manifest_lists_exactly_the_operations_the_endpoints_declare()
                {
                    // Production: only the endpoints are read, and Development would check that every service can be built in a host without a database.
                    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
                    builder.Services.AddEolent(b => b{{string.Concat(installed.Select(m => $".AddModule(new {m}Module())"))}}.AddModule(new {{module.Name}}Module()));
                    builder.Services.AddEolentListQueries();
                    using var app = builder.Build();
                    app.MapEolent{{module.Name}}();{{string.Concat(installed.Select(m => $"\n        app.MapEolent{m}();"))}}
                    var operations = OpenApiDocument.Operations(((IEndpointRouteBuilder)app).DataSources);

                    var problems = ManifestOperations.Check(operations, app.Services.GetRequiredService<IModuleCatalog>());
                    Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
            {{reads}}    }
            }

            """), Test: true);
    }
}
