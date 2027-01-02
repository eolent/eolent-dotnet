using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Eolent.Cli.Db;

/// <summary>The search, the filters, the sorting and the paging of the list of an imported entity.</summary>
internal static class ImportListCode
{
    private static string Member(GenPart part) => part.Alias == "root" ? "Root" : ImportModel.Pascal(part.Alias);

    // The column in the query's shape; a part that may be missing is reached through it.
    private static string Column(GenProperty property) => "x." + Member(property.Part) + (property.Part.Optional ? "!." : ".") + property.Column.Member;

    private static bool IsValueType(string clr) => clr is not ("string" or "byte[]");

    private static bool Nullable(GenProperty property) => property.Column.Nullable || property.Column.Defaulted;

    private static string FilterType(GenListed f)
        => f.Reference is not null ? "IReadOnlyCollection<Guid>?"
        : f.Property.Column.Source.Codes is not null || f.Property.Type == "string" ? "IReadOnlyCollection<string>?"
        : f.Property.Type == "Guid" ? "IReadOnlyCollection<Guid>?"
        : $"ValueFilter<{f.Property.Type}>?";

    private static string FilterDoc(GenListed f)
        => f.Reference is not null ? $"The identifiers one of whose records <c>{f.Wire}</c> refers to, or null."
        : f.Property.Column.Source.Codes is not null ? $"The names of the codes one of which <c>{f.Wire}</c> has, or null."
        : $"The values{(FilterType(f).StartsWith("ValueFilter", StringComparison.Ordinal) ? " and bounds" : "")} of <c>{f.Wire}</c>, or null.";

    public static string Types(GenEntity entity)
    {
        var name = entity.Name;
        var parameters = entity.Filters.Select(static f => $"{FilterType(f)} {f.Name} = null")
            .Prepend("IReadOnlyCollection<Guid>? Id = null")
            .Concat(["string? SearchText = null", "string SortBy = \"id\"", "bool Ascending = true"]);
        var docs = "/// <param name=\"Id\">The identifiers one of which the record has, or null.</param>\n"
            + string.Concat(entity.Filters.Select(static f => $"/// <param name=\"{f.Name}\">{FilterDoc(f)}</param>\n"))
            + "/// <param name=\"SearchText\">The text of the search (<c>q</c>), a condition like the others, or null.</param>\n"
            + "/// <param name=\"SortBy\">The property the list is sorted by; <c>id</c> is the order of the key of the table.</param>\n"
            + "/// <param name=\"Ascending\">The direction.</param>\n";
        return $"/// <summary>The position after which the next page starts: the last record of the previous page.</summary>\n/// <param name=\"Value\">The value of the property the list is sorted by in that record; empty in the order of the key.</param>\n/// <param name=\"Id\">Its identifier.</param>\npublic sealed record {name}Position(string Value, Guid Id);\n\n"
            + $"/// <summary>What a list is asked for; null is no condition.</summary>\n{docs}public sealed record {name}Filter({string.Join(", ", parameters)});\n\n"
            + $"/// <summary>A page of the list.</summary>\n/// <param name=\"Items\">The records.</param>\n/// <param name=\"Next\">Where the next page starts; null on the last.</param>\npublic sealed record {name}Page(IReadOnlyList<{name}> Items, {name}Position? Next);\n\n";
    }

    public static string Sortable(GenEntity entity)
        => string.Join(", ", entity.Sorts.Select(static s => s.Wire).Prepend("id").Select(static n => $"\"{n}\""));

    public static string Filterable(GenEntity entity)
        => string.Join(", ", entity.Filters.Select(static f =>
        {
            var type = f.Reference is not null ? "Uuid" : f.Property.Column.Source.Codes is not null ? "Text" : f.Property.Type switch
            {
                "Guid" => "Uuid",
                "int" => "WholeNumber",
                "long" => "LargeWholeNumber",
                "decimal" => "Number",
                "bool" => "Boolean",
                "DateOnly" => "Date",
                "DateTimeOffset" => "Timestamp",
                _ => "Text",
            };
            var range = type is "WholeNumber" or "LargeWholeNumber" or "Number" or "Date" or "Timestamp";
            return $"new ListFilterSpec(\"{f.Wire}\", ListFilterType.{type}{(range ? ", Range: true" : "")})";
        }).Prepend("new ListFilterSpec(\"id\", ListFilterType.Uuid)"));

    public static string Arguments(GenEntity entity)
        => string.Join(", ", entity.Filters.Select(static f => FilterType(f) switch
        {
            "IReadOnlyCollection<Guid>?" => $"Ids(request, \"{f.Wire}\")",
            "IReadOnlyCollection<string>?" => $"request.TextsOf(\"{f.Wire}\")",
            _ => $"request.ValuesOf<{f.Property.Type}>(\"{f.Wire}\")",
        }).Prepend("Ids(request, \"id\")").Concat(["request.Search", "request.Sort[0].Property", "!request.Sort[0].Descending"]));

    private static bool Ranged(GenListed f) => FilterType(f).StartsWith("ValueFilter", StringComparison.Ordinal);

    public static IEnumerable<string> StoreUsings(GenEntity entity)
    {
        if (entity.Sorts.Count > 0 || entity.Filters.Any(Ranged))
        {
            yield return "Eolent.Kernel.Persistence";
        }

        if (entity.Number is not null || entity.Filters.Any(static f => f.Reference is null && f.Property.Column.Source.Codes is not null && f.Property.Column.Clr != "string"))
        {
            yield return "System.Globalization";
        }
    }

    public static IEnumerable<string> RecordUsings(GenEntity entity) => entity.Filters.Any(Ranged) ? ["Eolent.Kernel.Persistence"] : [];

    /// <summary>The members of the store: the order, the conditions and the page.</summary>
    public static (string Order, string Filtered, string List) Store(GenEntity entity, string? searched)
    {
        var name = entity.Name;
        var root = entity.Root;
        var id = "x.Root." + root.IdentifierMember;
        var asynchronous = entity.Filters.Any(static f => f.Reference?.Module is not null);
        var sorted = entity.Sorts.Count > 0;

        var order = new StringBuilder();
        if (sorted)
        {
            order.Append(CultureInfo.InvariantCulture, $"    private static readonly ListOrder<Source> Order = new ListOrder<Source>(static x => {id})");
            foreach (var sort in entity.Sorts)
            {
                var value = Column(sort.Property);
                var optional = sort.Property.Column.Nullable || sort.Property.Part.Optional;
                if (optional)
                {
                    // Without its row, or with an empty column, the record has no value.
                    var part = "x." + Member(sort.Property.Part);
                    var clr = sort.Property.Column.Clr;
                    value = sort.Property.Part.Optional
                        ? $"{part} == null ? null : {(IsValueType(clr) ? $"({clr}?)" : string.Empty)}{part}.{sort.Property.Column.Member}"
                        : value;
                }
                else if (Nullable(sort.Property))
                {
                    value += IsValueType(sort.Property.Column.Clr) ? "!.Value" : "!";
                }

                order.Append(CultureInfo.InvariantCulture, $"\n        .By{(optional ? "Optional" : string.Empty)}(\"{sort.Wire}\", static x => {value})");
            }

            order.Append(";\n\n");
        }

        var conditions = new StringBuilder();
        foreach (var filter in entity.Filters)
        {
            conditions.Append(Condition(filter));
        }

        conditions.Append(Search(entity, searched));
        var signature = asynchronous
            ? $"    private async Task<IQueryable<Source>> FilteredAsync({name}Filter filter, CancellationToken cancellationToken)\n"
            : $"    private IQueryable<Source> Filtered({name}Filter filter)\n";
        var filtered = signature + "    {\n        var rows = Filtered(filter.Id);\n" + conditions + "\n        return rows;\n    }\n";
        var rows = asynchronous ? "await FilteredAsync(filter, cancellationToken).ConfigureAwait(false)" : "Filtered(filter)";

        var keyType = root.KeyClr;
        string Beyond(bool greater) => keyType switch
        {
            "string" => $"string.Compare(x.Root.Key, key) {(greater ? ">" : "<")} 0",
            "Guid" => $"x.Root.Key.CompareTo(key) {(greater ? ">" : "<")} 0",
            _ => $"x.Root.Key {(greater ? ">" : "<")} key",
        };
        var find = keyType == "string"
            ? $"var key = await context.Set<{root.Class}>().Where(r => r.{root.IdentifierMember} == start).Select(r => r.Key).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);\n            if (key is null)\n"
            : $"var found = await context.Set<{root.Class}>().Where(r => r.{root.IdentifierMember} == start).Select(r => ({keyType}?)r.Key).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);\n            if (found is not {{ }} key)\n";
        var byKey = $$"""
                        if (after is { Id: var start })
                        {
                            // The cursor holds the identifier; the key of the table it stands for is looked up here and never leaves the server.
                            {{find}}            {
                                return null;
                            }

                            rows = filter.Ascending ? rows.Where(x => {{Beyond(true)}}) : rows.Where(x => {{Beyond(false)}});
                        }

                        rows = filter.Ascending ? rows.OrderBy(static x => x.Root.Key) : rows.OrderByDescending(static x => x.Root.Key);
                """;
        var ordering = sorted
            ? $"        if (filter.SortBy == \"id\")\n        {{\n{string.Join('\n', byKey.Split('\n').Select(static l => l.Length == 0 ? l : "    " + l))}\n        }}\n        else\n        {{\n            rows = Order.Apply(rows, filter.SortBy, filter.Ascending, after?.Value, after?.Id ?? default);\n        }}\n"
            : byKey + "\n";
        var keyOf = sorted ? "filter.SortBy == \"id\" ? string.Empty : Order.KeyOf(last, filter.SortBy)" : "string.Empty";
        var list = $$"""
                /// <inheritdoc />
                public async Task<{{name}}Page?> ListAsync(int limit, {{name}}Position? after, {{name}}Filter filter, CancellationToken cancellationToken)
                {
                    var rows = {{rows}};
            {{ordering}}
                    var page = await rows.Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
                    {{name}}Position? next = null;
                    if (page.Count > limit)
                    {
                        var last = page[limit - 1];
                        next = new {{name}}Position({{keyOf}}, last.Root.{{root.IdentifierMember}});
                    }

                    return new {{name}}Page(await ShowAsync([.. page.Take(limit)], cancellationToken).ConfigureAwait(false), next);
                }

                /// <inheritdoc />
                public {{(asynchronous ? "async " : "")}}Task<int> CountAsync({{name}}Filter filter, CancellationToken cancellationToken){{(asynchronous
            ? "\n        => await (await FilteredAsync(filter, cancellationToken).ConfigureAwait(false)).CountAsync(cancellationToken).ConfigureAwait(false);"
            : " => Filtered(filter).CountAsync(cancellationToken);")}}

            """;
        return (order.ToString(), filtered, list);
    }

    private static string Condition(GenListed filter)
    {
        var property = filter.Property;
        var clr = property.Column.Clr;
        var column = Column(property);
        var variable = char.ToLowerInvariant(filter.Name[0]) + filter.Name[1..];
        var present = property.Part.Optional ? $"x.{Member(property.Part)} != null && " : "";
        var nullable = Nullable(property);
        var bang = nullable && !IsValueType(clr) ? "!" : "";
        var widen = nullable && IsValueType(clr) ? $".Select(static v => ({clr}?)v)" : "";
        string Block(string body) => $"\n        if (filter.{filter.Name} is {{ }} {variable}Asked)\n        {{\n{body}        }}\n";
        if (filter.Reference is { Target: { } target })
        {
            var keys = nullable && IsValueType(clr) ? $"({clr}?)t.Key" : "t.Key";
            return Block($"            var {variable}Ids = {variable}Asked.ToList();\n"
                + $"            var {variable}Keys = context.Set<{target.Class}>().Where(t => {variable}Ids.Contains(t.{target.IdentifierMember})).Select(t => {keys});\n"
                + $"            rows = rows.Where(x => {present}{variable}Keys.Contains({column}{bang}));\n");
        }

        if (filter.Reference is { Module: { } module, Entity: { } entity })
        {
            var lookup = char.ToLowerInvariant(module[0]) + module[1..] + entity;
            return Block($"            var {variable}Found = await {lookup}.KeysOfIdsAsync({variable}Asked, cancellationToken).ConfigureAwait(false);\n"
                + $"            var {variable}Keys = {variable}Found.Values{widen}.ToList();\n"
                + $"            rows = rows.Where(x => {present}{variable}Keys.Contains({column}{bang}));\n");
        }

        if (property.Column.Source.Codes is { } codes)
        {
            var named = codes.Where(static c => c.Name is not null).ToList();
            var stored = named.Count == 0 ? "n" : "n switch { " + string.Concat(named.Select(c => $"{ImportGenerator.Quote(c.Name!)} => {ImportGenerator.Quote(c.Value)}, ")) + "_ => n }";
            var wanted = clr == "string"
                ? $"{variable}Asked.Select(static n => {stored}).ToList()"
                : $"{variable}Asked.Select(static n => {clr}.TryParse({stored}, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) ? ({clr}?)code : null).OfType<{clr}>(){widen}.ToList()";
            return Block("            // A code is asked for by its name; a stored code without a name is asked for as stored.\n"
                + $"            var {variable}Codes = {wanted};\n"
                + $"            rows = rows.Where(x => {present}{variable}Codes.Contains({column}{bang}));\n");
        }

        if (property.Type is "string" or "Guid")
        {
            return Block($"            var {variable}Values = {variable}Asked{widen}.ToList();\n            rows = rows.Where(x => {present}{variable}Values.Contains({column}{bang}));\n");
        }

        if (clr == "DateTime")
        {
            // The database keeps the time without a zone: the bounds are asked for as instants.
            return Block($"            var {variable}Local = new ValueFilter<DateTime>(null, {Bound("Gte")}, {Bound("Gt")}, {Bound("Lte")}, {Bound("Lt")});\n"
                + $"            rows = rows.WhereValue(static x => (DateTime?){column}, {variable}Local);\n");

            string Bound(string bound) => $"{variable}Asked.{bound} is {{ }} at{bound} ? time.Local(at{bound}) : null";
        }

        return $"\n        rows = rows.WhereValue(static x => ({property.Type}?){column}, filter.{filter.Name});\n";
    }

    private static string Search(GenEntity entity, string? searched)
    {
        // The texts q looks into: the one that names a record, and the codes and numbers of the report.
        List<string> texts = [.. searched is null ? Array.Empty<string>() : [searched + (entity.Display!.Nullable ? "!" : "")],
            .. entity.Searched.Select(p => Column(p) + (Nullable(p) ? "!" : ""))];
        var any = string.Join(" || ", texts.Select(static t => $"{t}.ToLower().Contains(needle)"));
        if (entity.Number is { } number)
        {
            var clr = number.Column.Clr;
            var text = texts.Count == 0 ? "" : $" || {any}";
            var lower = texts.Count == 0 ? "" : "            var needle = filter.SearchText.ToLowerInvariant();\n";
            return $$"""

                        if (!string.IsNullOrEmpty(filter.SearchText))
                        {
                            // People use the key as a number: q is that number, as it is written (not 007, +7 or -0).
                            var written = filter.SearchText.Trim();
                            {{clr}}? number = {{clr}}.TryParse(written, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var asked) && asked.ToString(CultureInfo.InvariantCulture) == written ? asked : null;
                {{lower}}#pragma warning disable CA1304, CA1311, CA1862
                            rows = rows.Where(x => x.Root.Key == number{{text}});
                #pragma warning restore CA1304, CA1311, CA1862
                        }

                """;
        }

        if (searched is not null)
        {
            return $$"""

                        if (!string.IsNullOrEmpty(filter.SearchText))
                        {
                            var needle = filter.SearchText.ToLowerInvariant();
                            // EF Core translates neither a culture nor a comparison: ToLower() becomes the lower case of the database.
                #pragma warning disable CA1304, CA1311, CA1862
                            rows = rows.Where(x => {{any}});
                #pragma warning restore CA1304, CA1311, CA1862
                        }

                """;
        }

        var shortId = $"x.Root.{entity.Root.IdentifierMember}.ToString().ToLower().Substring(28).Contains(needle)";
        var where = texts.Count == 0
            ? $$"""
                            if (needle.Length < 4)
                            {
                                rows = rows.Where(static x => false);
                            }

                            // EF Core translates neither a culture nor a range: ToString() and ToLower() become the text of the id in lower case on both databases.
                #pragma warning disable CA1304, CA1305, CA1311, CA1862, IDE0057
                            rows = rows.Where(x => {{shortId}});
                #pragma warning restore CA1304, CA1305, CA1311, CA1862, IDE0057
                """
            : $$"""
                            var whole = needle.Length >= 4;
                            // EF Core translates neither a culture nor a range: ToString() and ToLower() become the text of the id in lower case on both databases.
                #pragma warning disable CA1304, CA1305, CA1311, CA1862, IDE0057
                            rows = rows.Where(x => (whole && {{shortId}}) || {{any}});
                #pragma warning restore CA1304, CA1305, CA1311, CA1862, IDE0057
                """;
        return $$"""

                    if (!string.IsNullOrEmpty(filter.SearchText))
                    {
                        // No text names a record: q is its short id, the last eight hexadecimal digits of the id, or a part of it of at least four characters. No index holds it: the rows are scanned.
                        var needle = filter.SearchText.Trim().ToLowerInvariant();
            {{where}}
                    }

            """;
    }
}
