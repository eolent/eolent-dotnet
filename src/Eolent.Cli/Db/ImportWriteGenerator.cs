using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using static Eolent.Cli.Db.ImportGenerator;

namespace Eolent.Cli.Db;

#pragma warning disable CA1305 // What is interpolated into the generated code is text and names, never a number or a date of a culture.

/// <summary>
/// The write side of an imported entity whose writing is switched on (hub ADR 0018, decisions 13 to 16): create and change, all the tables of a record in one transaction; a change locks the rows of
/// the record, root first, and only then compares the version. Delete is generated only where the report switched it on: the parts first, then the root.
/// </summary>
internal static class ImportWriteGenerator
{
    // A property a request may give, and where its value goes.
    internal sealed record Field(GenProperty Property, bool Required)
    {
        public GenColumn Column => Property.Column;

        public GenPart Part => Property.Part;

        public string Name => Property.Name;

        /// <summary>The class of the value as the request gives it: the API's type, a name where the column holds codes.</summary>
        public string Input => Column.Source.Use == "reference" ? "Guid" : Column.Source.Codes is not null ? "string" : Column.Clr == "string" ? "string" : Property.Type;
    }

    internal static List<Field> Fields(GenEntity entity)
        => [.. entity.Properties.Where(static x => x.Column.Written is null && x.Column.Source.Use is "field" or "reference")
            .Select(static x => new Field(x, x.Column.Source.Required?.Answer == "request" || (!x.Column.Nullable && !x.Column.Defaulted)))];

    public static IEnumerable<GenFile> Files(string prefix, string p, GenModule module, GenEntity entity)
    {
        yield return Requests(p, entity);
        yield return Writer(prefix, p, module, entity);
    }

    /// <summary>What every request of the module is read with.</summary>
    public static GenFile Input(string p)
        => Code(p, "Application", "", "RecordInput", ["System", "System.Collections.Generic", "System.Globalization", "System.Text.Json", "Eolent.Kernel.Errors"], """
            /// <summary>A property of a request: whether it was sent, and its value; a property that is absent is left alone, one sent as null has no value.</summary>
            public readonly record struct Given<T>(bool Present, T Value);

            /// <summary>Reads the properties of a request; a value of the wrong type or size is an item of the validation error, and counts as not sent.</summary>
            public static class RecordInput
            {
                /// <summary>A text of at most <paramref name="length"/> characters (no limit when 0).</summary>
                public static Given<string?> Text(JsonElement body, string name, int length, List<ValidationItem> errors)
                {
                    ArgumentNullException.ThrowIfNull(errors);
                    if (!body.TryGetProperty(name, out var value))
                    {
                        return default;
                    }

                    if (value.ValueKind == JsonValueKind.Null)
                    {
                        return new(true, null);
                    }

                    if (value.ValueKind == JsonValueKind.String && value.GetString() is { } text && (length == 0 || text.Length <= length))
                    {
                        return new(true, text);
                    }

                    errors.Add(ValidationItem.Invalid("/" + name));
                    return default;
                }

                /// <summary>A value that <paramref name="read"/> takes from the JSON, which answers null for one it does not accept.</summary>
                public static Given<T?> Value<T>(JsonElement body, string name, Func<JsonElement, T?> read, List<ValidationItem> errors)
                    where T : struct
                {
                    ArgumentNullException.ThrowIfNull(read);
                    ArgumentNullException.ThrowIfNull(errors);
                    if (!body.TryGetProperty(name, out var value))
                    {
                        return default;
                    }

                    if (value.ValueKind == JsonValueKind.Null)
                    {
                        return new(true, null);
                    }

                    if (read(value) is { } result)
                    {
                        return new(true, result);
                    }

                    errors.Add(ValidationItem.Invalid("/" + name));
                    return default;
                }

                /// <summary>A whole number.</summary>
                public static int? Whole(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : null;

                /// <summary>A whole number.</summary>
                public static long? Large(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) ? n : null;

                /// <summary>A number with at most <paramref name="precision"/> digits, <paramref name="scale"/> of them after the point (no limit when 0).</summary>
                public static Func<JsonElement, decimal?> Number(int precision, int scale) => value =>
                {
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var n))
                    {
                        return null;
                    }

                    var limit = precision == 0 ? (double)decimal.MaxValue : Math.Pow(10, precision - scale);
                    return precision == 0 || (decimal.Round(n, scale) == n && (double)Math.Abs(n) < limit) ? n : null;
                };

                /// <summary>True or false.</summary>
                public static bool? Bool(JsonElement value) => value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

                /// <summary>A date, <c>yyyy-MM-dd</c>.</summary>
                public static DateOnly? Date(JsonElement value)
                    => value.ValueKind == JsonValueKind.String && DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

                /// <summary>An instant with its offset.</summary>
                public static DateTimeOffset? Instant(JsonElement value)
                {
                    if (value.ValueKind != JsonValueKind.String || !value.TryGetDateTimeOffset(out var instant))
                    {
                        return null;
                    }

                    // A time without an offset would be read in the zone of this server.
                    var text = value.GetString()!;
                    return text.EndsWith('Z') || (text.Length > 6 && text[^6] is '+' or '-') ? instant.ToUniversalTime() : null;
                }

                /// <summary>A UUID.</summary>
                public static Guid? Uuid(JsonElement value) => value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var id) ? id : null;
            }
            """);

    private static GenFile Requests(string p, GenEntity entity)
    {
        var name = entity.Name;
        var fields = Fields(entity);
        var reads = fields.Select(f =>
        {
            var source = f.Column.Source;
            if (f.Input == "string")
            {
                var length = source.Codes is null ? source.Length ?? 0 : 0;
                return $"RecordInput.Text(body, {Quote(f.Property.Wire)}, {length}, errors)";
            }

            var read = f.Input switch
            {
                "int" => f.Column.Clr is "short" or "byte"
                    ? $"static v => RecordInput.Whole(v) is {{ }} n && n >= {f.Column.Clr}.MinValue && n <= {f.Column.Clr}.MaxValue ? n : null"
                    : "RecordInput.Whole",
                "long" => "RecordInput.Large",
                "decimal" => $"RecordInput.Number({source.Precision ?? 0}, {source.Scale ?? 0})",
                "bool" => "RecordInput.Bool",
                "DateOnly" => "RecordInput.Date",
                "DateTimeOffset" => "RecordInput.Instant",
                _ => "RecordInput.Uuid",
            };
            return $"RecordInput.Value<{f.Input}>(body, {Quote(f.Property.Wire)}, {read}, errors)";
        }).ToList();

        var body = new StringBuilder($"/// <summary>What a request gives to create or change a {name}.</summary>\npublic sealed record {name}Input(");
        body.Append(string.Join(", ", fields.Select(static f => $"Given<{f.Input}?> {f.Name}"))).Append(")\n{\n");
        body.Append($"    /// <summary>Reads a JSON object; what cannot be read is added to <paramref name=\"errors\"/>.</summary>\n    public static {name}Input Read(JsonElement body, List<ValidationItem> errors) => new(\n        ");
        body.Append(string.Join(",\n        ", reads)).Append(");\n}\n\n");
        foreach (var (type, summary, create) in new[] { ("Create", $"What a client sends to create a {name}.", true), ("Update", "What a client sends to change one: a JSON Merge Patch, so an absent property is left alone.", false) })
        {
            body.Append($"/// <summary>{summary} It describes the body; the application reads it property by property.</summary>\npublic sealed class {type}{name}\n{{\n");
            body.Append(string.Join('\n', fields.Select(f =>
            {
                var required = create && f.Required && f.Part is { Optional: false };
                return $"    /// <summary>The property {f.Property.Wire}.</summary>\n    public {(required ? "required " : "")}{f.Input}{(required ? "" : "?")} {f.Name} {{ get; init; }}\n";
            })));
            body.Append("}\n\n");
        }

        body.Append($"/// <summary>Creates and changes the records; the infrastructure layer implements it.</summary>\npublic interface I{name}Writer\n{{\n");
        body.Append($"    /// <summary>Writes a new record into all its tables, or nothing.</summary>\n    Task<{name}> CreateAsync(JsonElement body, CancellationToken cancellationToken);\n\n");
        body.Append("    /// <summary>Changes a record. <paramref name=\"precondition\"/> sees it while its rows are locked and throws to refuse the change.</summary>\n");
        body.Append($"    Task<{name}> UpdateAsync(Guid id, JsonElement body, Action<{name}> precondition, CancellationToken cancellationToken);\n");
        if (entity.Deletable)
        {
            body.Append("\n    /// <summary>Removes a record from all its tables, or from none. <paramref name=\"precondition\"/> sees it while its rows are locked and throws to refuse.</summary>\n");
            body.Append($"    Task DeleteAsync(Guid id, Action<{name}> precondition, CancellationToken cancellationToken);\n");
        }

        body.Append("}\n");
        return Code(p, "Application", "", name + "Input", ["System", "System.Collections.Generic", "System.Text.Json", "System.Threading", "System.Threading.Tasks", "Eolent.Kernel.Errors"], body.ToString());
    }

    private static string Literal(GenColumn column, string value)
    {
        string Number<T>(string suffix = "")
            where T : IParsable<T>, IFormattable
            => T.TryParse(value, CultureInfo.InvariantCulture, out var n) ? n.ToString(null, CultureInfo.InvariantCulture) + suffix
                : throw new ImportException($"\"{value}\" is not a value of the column {column.Source.Column} ({column.Source.DatabaseType})");

        return column.Clr switch
        {
            "string" => Quote(value),
            "int" => Number<int>(),
            "short" => Number<short>(),
            "byte" => Number<byte>(),
            "long" => Number<long>("L"),
            "decimal" => Number<decimal>("m"),
            "bool" => value.ToLowerInvariant() is "true" or "1" or "yes" ? "true" : value.ToLowerInvariant() is "false" or "0" or "no" ? "false"
                : throw new ImportException($"\"{value}\" is not true or false ({column.Source.Column})"),
            "Guid" => $"Guid.Parse({Quote(value)})",
            "DateOnly" or "DateTime" or "DateTimeOffset" => $"{column.Clr}.Parse({Quote(value)}, System.Globalization.CultureInfo.InvariantCulture)",
            _ => throw new ImportException($"the column {column.Source.Column} ({column.Source.DatabaseType}) takes no fixed value"),
        };
    }

    // The time of a write, as the column keeps it.
    private static string Now(GenColumn column) => column.Clr switch
    {
        "DateTimeOffset" => "now",
        "DateTime" => "time.Local(now)",
        "DateOnly" => "DateOnly.FromDateTime(now.UtcDateTime)",
        _ => throw new ImportException($"the column {column.Source.Column} ({column.Source.DatabaseType}) cannot hold the time of a write"),
    };

    // The value of a request (held in <value>) as the row holds it.
    private static string Stored(Field field, string value) => field.Column.Source.Use == "reference" ? value
        : field.Column.Source.Codes is not null ? field.Column.Clr == "string" ? value : $"{field.Column.Clr}.Parse({value}, System.Globalization.CultureInfo.InvariantCulture)"
        : field.Column.Clr switch
        {
            "short" or "byte" => $"({field.Column.Clr}){value}",
            "DateTime" => $"time.Local({value})",
            _ => value,
        };

    private static string Variable(GenPart part) => part.Alias;

    private const string OpenBrace = "{";

    private const string CloseBrace = "}";

    /// <summary>The tables that another entity of the module hangs on the same root: a row there keeps the root.</summary>
    internal static IReadOnlyList<GenTable> Siblings(GenModule module, GenEntity entity)
    {
        var own = entity.Parts.Select(static x => x.Table).ToHashSet();
        return [.. module.Entities.Where(e => e != entity && e.Root == entity.Root).SelectMany(static e => e.Parts).Select(static x => x.Table).Where(t => !own.Contains(t)).Distinct()];
    }

    private static string Text(string indent, IEnumerable<string> lines) => string.Concat(lines.Select(l => l.Length == 0 ? "\n" : indent + l + "\n"));

    private static GenFile Writer(string prefix, string p, GenModule module, GenEntity entity)
    {
        var name = entity.Name;
        var fields = Fields(entity);
        var root = entity.Root;
        var usings = new List<string> { "System", "System.Collections.Generic", "System.Linq", "System.Text.Json", "System.Text.Json.Nodes", "System.Threading", "System.Threading.Tasks", "Eolent.Kernel.Audit", "Eolent.Kernel.Data", "Eolent.Kernel.Errors", "Eolent.Kernel.Persistence", p + ".Application", p + ".Domain", "Microsoft.EntityFrameworkCore" };

        // The lookups the references of a request are resolved with.
        var usesClock = entity.Parts.Any(static x => x.Table.Columns.Any(static c => c.Written is "timeOfCreate" or "timeOfChange"));
        var ctor = new List<string> { "EolentDbContext context", "IUnitOfWork unitOfWork", $"I{name}Store store" };
        if (usesClock)
        {
            ctor.Add("TimeProvider clock");
        }

        // The zone is asked for when a value of the request or of the write is a time that the database keeps without one.
        if (entity.Parts.SelectMany(static x => x.Table.Columns).Any(c => c.Clr == "DateTime" && (c.Written is "timeOfCreate" or "timeOfChange" || fields.Exists(f => f.Column == c))))
        {
            ctor.Add(module.Name + "Time time");
        }

        var lookups = new Dictionary<Field, (string Lookup, GenReference Reference)>();
        foreach (var field in fields.Where(static f => f.Column.Source.Use == "reference"))
        {
            var reference = entity.References.First(r => r.Property == field.Property);
            var variable = Lower((reference.Module ?? "") + reference.Entity + "Lookup");
            // By its full name: two modules may have an entity of the same name.
            var parameter = $"{(reference.Module is null ? "" : $"{prefix}.{reference.Module}.Contracts.")}I{reference.Entity}Lookup {variable}";
            if (reference.Module is null)
            {
                usings.Add(p + ".Contracts");
            }

            if (!ctor.Contains(parameter))
            {
                ctor.Add(parameter);
            }

            lookups[field] = (variable, reference);
        }

        ctor.Add("IAuditTrail? audit = null");

        string Local(Field f) => Lower(f.Name) + "Value";
        // The values of the request, and the keys the references stand for. An update asks only about a reference that it changes: the record may show one
        // that no lookup finds any more, and that must not keep the other values from being saved.
        List<string> Read(bool updating)
        {
            var read = new List<string> { "var errors = new List<ValidationItem>();", $"var input = {name}Input.Read(body, errors);" };
            foreach (var (field, (lookup, _)) in lookups)
            {
                var key = field.Column.Clr;
                var found = $"{Local(field)}Match";
                var changed = updating ? $" && {Local(field)}Id != before.{field.Name}" : "";
                // The column may be narrower than the key it refers to: a key that does not fit names no record this column can hold.
                var number = key is "int" or "long" or "short" or "byte";
                read.Add($"{key}? {Local(field)}Key = null;");
                read.Add($"if (input.{field.Name}.Value is {{ }} {Local(field)}Id{changed})");
                read.Add("{");
                read.Add($"    var keys = await {lookup}.KeysOfIdsAsync([{Local(field)}Id], cancellationToken).ConfigureAwait(false);");
                read.Add($"    if (keys.TryGetValue({Local(field)}Id, out var {found}){(number ? $" && {key}.CreateSaturating({found}) == {found}" : "")})");
                read.Add("    {");
                read.Add($"        {Local(field)}Key = {(number ? $"{key}.CreateSaturating({found})" : found)};");
                read.Add("    }");
                read.Add("    else");
                read.Add("    {");
                read.Add($"        errors.Add(new ValidationItem(\"Eolent.Validation.UnknownValue\", \"/{field.Property.Wire}\"));");
                read.Add("    }");
                read.Add("}");
                read.Add("");
            }

            return read;
        }

        // Takes the value of a request into a row; `missing` says what a value that is not there means.
        List<string> Assign(Field field, string row, string condition, IReadOnlyList<string> otherwise)
        {
            var value = Local(field);
            var member = $"{row}.{field.Column.Member}";
            var lines = new List<string>();
            var source = field.Column.Source;
            if (source.Use == "reference")
            {
                lines.AddRange([$"{(condition.Length > 0 ? condition + " && " : "if (")}{value}Key is {{ }} {value}Found)", "{", $"    {member} = {value}Found;", "}"]);
                if (otherwise.Count > 0)
                {
                    lines.AddRange([$"else if (input.{field.Name}.Value is null)", "{", .. otherwise.Select(static l => "    " + l), "}"]);
                }

                return lines;
            }

            lines.AddRange([$"{(condition.Length > 0 ? condition + " && " : "if (")}input.{field.Name}.Value is {{ }} {value})", "{"]);
            if (source.Codes is null)
            {
                lines.Add($"    {member} = {Stored(field, value)};");
            }
            else
            {
                lines.AddRange([$"    if ({name}{field.Name}Codes.Code({value}) is {{ }} {value}Code)", "    {", $"        {member} = {Stored(field, value + "Code")};", "    }", "    else", "    {",
                    $"        errors.Add(ValidationItem.Invalid(\"/{field.Property.Wire}\"));", "    }"]);
            }

            lines.Add("}");
            if (otherwise.Count > 0)
            {
                lines.AddRange(["else", "{", .. otherwise.Select(static l => "    " + l), "}"]);
            }

            return lines;
        }

        string Required(Field f) => $"errors.Add(ValidationItem.Required(\"/{f.Property.Wire}\"));";

        // The columns the module writes on its own.
        IEnumerable<string> Own(GenPart part) => part.Table.Columns.Where(static c => c.Written is not null)
            .Select(c => $"{Variable(part)}.{c.Member} = {(c.Written == "fixed" ? Literal(c, c.Source.Required!.Value!) : Now(c))};");

        // The optional parts and the value of the root that chooses each.
        var chosen = new Dictionary<string, string>(StringComparer.Ordinal);
        var choosers = new Dictionary<GenColumn, GenProperty?>();
        for (var i = 0; i < entity.Source.OptionalParts.Count; i++)
        {
            var part = entity.Source.OptionalParts[i];
            var column = root.Columns.FirstOrDefault(c => c.Source.Property == part.ChosenBy)
                ?? throw new ImportException($"{name}: the part {part.Table} is chosen by {part.ChosenBy}, which is no property of the table {root.Source.Table}");
            chosen["o" + (i + 1).ToString(CultureInfo.InvariantCulture)] = $"{column.Member} == {Literal(column, part.Value!)}";
            choosers[column] = entity.Properties.FirstOrDefault(x => x.Column == column);
        }

        string Chosen(GenPart part) => "root." + chosen[part.Alias];

        // Create.
        var create = Read(updating: false);
        if (usesClock)
        {
            create.Add("var now = clock.GetUtcNow();");
        }

        foreach (var part in entity.Parts)
        {
            var variable = Variable(part);
            if (part.Optional)
            {
                create.Add($"var {variable} = {Chosen(part)} ? new {part.Table.Class}() : null;");
            }
            else
            {
                create.Add($"var {variable} = new {part.Table.Class}();");
            }

            var own = fields.Where(f => f.Part == part).ToList();
            var lines = new List<string>(Own(part));
            foreach (var field in own)
            {
                lines.AddRange(Assign(field, variable, "", field.Required ? [Required(field)] : []));
            }

            if (part.Optional)
            {
                if (lines.Count > 0)
                {
                    create.AddRange([$"if ({variable} is not null)", "{", .. lines.Select(static l => "    " + l), "}"]);
                }

                // A property of a part that the value does not choose has nowhere to go.
                var chooser = root.Columns.First(c => chosen[part.Alias].StartsWith(c.Member + " ==", StringComparison.Ordinal));
                var property = choosers[chooser];
                foreach (var field in own)
                {
                    // Each condition names the chooser's value anew: a pattern variable lives on in the whole block.
                    var valid = property is null || chooser.Source.Codes is null ? "" : $" && input.{property.Name}.Value is {{ }} of{variable}{field.Name} && {name}{property.Name}Codes.Code(of{variable}{field.Name}) is not null";
                    create.AddRange([$"if ({variable} is null && input.{field.Name}.Value is not null{valid})", "{", $"    errors.Add(ValidationItem.Invalid(\"/{field.Property.Wire}\"));", "}", ""]);
                }
            }
            else
            {
                create.AddRange(lines);
            }

            create.Add("");
        }

        create.AddRange(["if (errors.Count > 0)", "{", "    throw new EolentValidationException(errors);", "}", ""]);
        foreach (var part in entity.Parts)
        {
            var variable = Variable(part);
            var add = new List<string>();
            if (part.Alias != "root")
            {
                add.Add($"{variable}.Key = root.Key;");
            }
            else if (!root.Source.Key!.Generated)
            {
                // A UUID key that the database does not give is made here.
                add.Add($"{variable}.Key = Guid.CreateVersion7();");
            }

            add.Add($"context.Add({variable});");
            // One table at a time: the database orders nothing for us, and each row needs the one above it.
            add.Add("await unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);");
            if (part.Optional)
            {
                create.AddRange([$"if ({variable} is not null)", "{", .. add.Select(static l => "    " + l), "}"]);
            }
            else
            {
                create.AddRange(add);
            }

            create.Add("");
        }

        var identifier = "root." + root.IdentifierMember;
        create.AddRange([
            $"var record = await store.GetAsync({identifier}, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException(\"The record that was just written is not there.\");",
            "if (audit is not null)",
            "{",
            $"    audit.RecordCreate({Quote(module.Key)}, {Quote(name)}, record.Id.ToString(), Changes(null, record));",
            "    await unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);",
            "}",
            "",
            "return record;",
        ]);

        // Update.
        var update = new List<string>
        {
            $"var found = await context.Set<{root.Class}>().Where(r => r.{root.IdentifierMember} == id).Select(r => ({root.KeyClr}?)r.Key).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);",
            "if (found is not { } key)",
            "{",
            "    throw EolentException.NotFound();",
            "}",
            "",
            "// The rows of the record are locked, the root first, and only then read and compared: what the other application commits before that is seen, what it writes after it waits.",
            $"await context.LockAsync([{string.Join(", ", entity.Parts.Select(x => $"new ImportedRow(typeof({x.Table.Class}), key)"))}], cancellationToken).ConfigureAwait(false);",
            "var before = await store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();",
            "precondition(before);",
        };
        if (root.KeyClr == "string")
        {
            update[0] = $"var found = await context.Set<{root.Class}>().Where(r => r.{root.IdentifierMember} == id).Select(r => r.Key).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);";
            update[1] = "if (found is not { } key)";
        }

        update.AddRange(Read(updating: true));
        update.AddRange(entity.Parts.Select(x => $"var {Variable(x)} = await context.Set<{x.Table.Class}>().{(x.Optional ? "SingleOrDefaultAsync" : "SingleAsync")}(r => r.Key == key, cancellationToken).ConfigureAwait(false);"));
        update.Add("");

        // The value that chooses a part cannot be changed; the one the record has is accepted.
        foreach (var (column, property) in choosers)
        {
            if (property is null || fields.All(f => f.Property != property))
            {
                continue;
            }

            update.AddRange([$"if (input.{property.Name}.Present && input.{property.Name}.Value != before.{property.Name})", "{", $"    errors.Add(ValidationItem.Invalid(\"/{property.Wire}\"));", "}", ""]);
        }

        var fixedChoosers = choosers.Values.OfType<GenProperty>().ToHashSet();
        foreach (var part in entity.Parts)
        {
            var variable = Variable(part);
            var own = fields.Where(f => f.Part == part && !fixedChoosers.Contains(f.Property)).ToList();
            if (own.Count == 0)
            {
                continue;
            }

            var assigns = new List<string>();
            foreach (var field in own)
            {
                var empty = field.Column.Nullable && field.Column.Source.Required?.Answer != "request" ? $"{variable}.{field.Column.Member} = null;" : Required(field);
                var lines = Assign(field, variable, "", [empty]);
                if (field.Column.Source.Codes is not null || field.Column.Source.Use == "reference")
                {
                    // What the record shows now is accepted as it is: a stored code that has no name, and no record where the one named is gone.
                    lines = [$"if (input.{field.Name}.Value != before.{field.Name})", "{", .. lines.Select(static l => "    " + l), "}"];
                }

                assigns.AddRange([$"if (input.{field.Name}.Present)", "{", .. lines.Select(static l => "    " + l), "}", ""]);
            }

            assigns.RemoveAt(assigns.Count - 1);
            if (!part.Optional)
            {
                update.AddRange(assigns);
                update.Add("");
                continue;
            }

            var any = string.Join(" || ", own.Select(f => $"input.{f.Name}.Value is not null"));
            update.AddRange([$"if (!({Chosen(part)}))", "{"]);
            foreach (var field in own)
            {
                update.AddRange([$"    if (input.{field.Name}.Value is not null)", "    {", $"        errors.Add(ValidationItem.Invalid(\"/{field.Property.Wire}\"));", "    }"]);
            }

            // The other application may have left the chosen part out: giving one of its properties makes the row.
            var made = new List<string> { $"{variable} = new {part.Table.Class} {{ Key = key }};" };
            made.AddRange(Own(part));
            foreach (var field in own.Where(static f => f.Required))
            {
                made.AddRange([$"if (!input.{field.Name}.Present)", "{", "    " + Required(field), "}"]);
            }

            made.Add($"context.Add({variable});");
            update.AddRange(["}", $"else if ({variable} is not null || {any})", "{", $"    if ({variable} is null)", "    {", .. made.Select(static l => "        " + l), "    }", "", .. assigns.Select(static l => l.Length == 0 ? "" : "    " + l), "}", ""]);
        }

        var changed = new List<string>();
        foreach (var part in entity.Parts)
        {
            var times = part.Table.Columns.Where(static c => c.Written == "timeOfChange").Select(c => $"{Variable(part)}.{c.Member} = {Now(c)};").ToList();
            if (times.Count > 0)
            {
                changed.AddRange(part.Optional ? [$"if ({Variable(part)} is not null)", "{", .. times.Select(static l => "    " + l), "}"] : times);
            }
        }

        if (changed.Count > 0)
        {
            changed.Insert(0, "var now = clock.GetUtcNow();");
        }

        update.AddRange(["if (errors.Count > 0)", "{", "    throw new EolentValidationException(errors);", "}", "", "// Only the tables that changed are written; a request that changes nothing writes nothing.",
            "if (!context.ChangeTracker.HasChanges())", "{", "    return before;", "}", ""]);
        update.AddRange(changed);
        update.AddRange([
            "await unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);",
            "var after = await store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException(\"The record that was just written is not there.\");",
            "if (audit is not null && Changes(before, after) is { Count: > 0 } changes)",
            "{",
            $"    audit.RecordUpdate({Quote(module.Key)}, {Quote(name)}, after.Id.ToString(), changes);",
            "    await unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);",
            "}",
            "",
            "return after;",
        ]);

        // Delete: the same lock and version check, then the parts from the last one up to the root.
        var delete = new List<string>(update.Take(Array.IndexOf([.. update], "precondition(before);") + 1));
        if (entity.Deletable)
        {
            delete.Add("");
            var held = 0;
            foreach (var table in Siblings(module, entity))
            {
                var found = "other" + (++held).ToString(CultureInfo.InvariantCulture);
                delete.AddRange([$"var {found} = await context.Set<{table.Class}>().AnyAsync(r => r.Key == key, cancellationToken).ConfigureAwait(false);", $"if ({found})", "{",
                    $"    // The record is also another entity's record: removing the root would take that one's with it.",
                    $"    throw EolentException.Of({Quote($"{module.Name}.{name}.PartOfAnother")}, 409);", "}", ""]);
            }

            foreach (var part in entity.Parts.Reverse())
            {
                var variable = Variable(part);
                var row = $"var {variable} = await context.Set<{part.Table.Class}>().{(part.Optional ? "SingleOrDefaultAsync" : "SingleAsync")}(r => r.Key == key, cancellationToken).ConfigureAwait(false);";
                string[] remove = [$"context.Remove({variable});", "// One table at a time: each row goes before the one it hangs on.", "await unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);"];
                delete.Add(row);
                if (part.Optional)
                {
                    delete.AddRange([$"if ({variable} is not null)", "{", .. remove.Select(static l => "    " + l), "}"]);
                }
                else
                {
                    delete.AddRange(remove);
                }

                delete.Add("");
            }

            delete.AddRange([
                "if (audit is not null)",
                "{",
                $"    audit.RecordDelete({Quote(module.Key)}, {Quote(name)}, before.Id.ToString());",
                "    await unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);",
                "}",
                "",
                "return before;",
            ]);
        }

        var deleting = entity.Deletable
            ? $"""


                /// <inheritdoc />
                public Task DeleteAsync(Guid id, Action<{name}> precondition, CancellationToken cancellationToken) => WriteAsync(
                    async cancellationToken =>
                    {"{"}
            {Text("            ", delete).TrimEnd('\n')}
                    {"}"},
                    cancellationToken);
            """
            : "";

        var notes = entity.Properties.Select(x => $"Note(changes, before is null, {Quote("/" + x.Wire)}, before?.{x.Name}, after.{x.Name});");
        var duplicate = $"{module.Name}.{name}.Duplicate";
        var body = $$"""
            /// <summary>
            /// Creates and changes the records, all the tables of one in one transaction (hub ADR 0018, decision 13). The values the application writes on its own are those the report answered for the
            /// required columns. A unique index of the database refuses with <c>409 {{duplicate}}</c>; a rule of the other application that the module does not know refuses with <c>409 Eolent.RefusedByDatabase</c>, and either way the request
            /// writes nothing. {{(entity.Deletable ? "A delete that another table's row forbids is refused the same way." : "Nothing is deleted.")}}
            /// </summary>
            public sealed class Ef{{name}}Writer({{string.Join(", ", ctor)}}) : I{{name}}Writer
            {
                private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

                /// <inheritdoc />
                public Task<{{name}}> CreateAsync(JsonElement body, CancellationToken cancellationToken) => WriteAsync(
                    async cancellationToken =>
                    {
            {{Text("            ", create).TrimEnd('\n')}}
                    },
                    cancellationToken);

                /// <inheritdoc />
                public Task<{{name}}> UpdateAsync(Guid id, JsonElement body, Action<{{name}}> precondition, CancellationToken cancellationToken) => WriteAsync(
                    async cancellationToken =>
                    {
            {{Text("            ", update).TrimEnd('\n')}}
                    },
                    cancellationToken);{{deleting}}

                private async Task<{{name}}> WriteAsync(Func<CancellationToken, Task<{{name}}>> work, CancellationToken cancellationToken)
                {
                    try
                    {
                        return await unitOfWork.ExecuteInTransactionAsync(work, cancellationToken).ConfigureAwait(false);
                    }
                    catch (UniqueViolationException)
                    {
                        throw EolentException.Of({{Quote(duplicate)}}, 409);
                    }
                }

                // The one audit entry of the record: its properties, whatever the table of each.
                private static List<AuditChange> Changes({{name}}? before, {{name}} after)
                {
                    var changes = new List<AuditChange>();
            {{Text("        ", notes).TrimEnd('\n')}}
                    return changes;
                }

                private static void Note<TBefore, TAfter>(List<AuditChange> changes, bool created, string path, TBefore before, TAfter after)
                {
                    var (old, now) = (JsonSerializer.SerializeToNode(before, Web), JsonSerializer.SerializeToNode(after, Web));
                    if (created && now is not null)
                    {
                        changes.Add(AuditChange.Created(path, now));
                    }
                    else if (!created && !JsonNode.DeepEquals(old, now))
                    {
                        changes.Add(AuditChange.Changed(path, old, now));
                    }
                }
            }
            """;
        return Code(p, "Infrastructure", "", name + "Writer", usings, body);
    }

    /// <summary>The operations that create and change, beside the reads.</summary>
    public static string Maps(GenModule module, GenEntity entity, string path, string id)
    {
        var name = entity.Name;
        var operation = ManifestNamingCamel(module.Name) + entity.Plural;
        var permission = $"{module.Name}.{entity.Plural}";
        var emits = entity.Versioned ? "\n            .EmitsETag()" : "";
        var matches = entity.Versioned ? "\n            .RequiresIfMatch()" : "";
        return $$"""

                    endpoints.MapPost("{{path}}", (Func<HttpContext, I{{name}}Writer, Task<IResult>>)CreateAsync)
                        .RequirePermission("{{permission}}.Create")
                        .EolentOperation(Module, "{{operation}}Create", Tenancy.TenantScoped, "{{name}}", "Create a {{name}}.")
                        .Idempotent()
                        .Accepts<Create{{name}}>("application/json"){{emits}}
                        .Produces<{{name}}>(StatusCodes.Status201Created);
                    endpoints.MapPatch("{{path}}/{{{id}}}", (Func<string, HttpContext, I{{name}}Writer, Task<IResult>>)UpdateAsync)
                        .RequirePermission("{{permission}}.Update")
                        .EolentOperation(Module, "{{operation}}Update", Tenancy.TenantScoped, "{{name}}", "Change a {{name}} (JSON Merge Patch).")
                        .Accepts<Update{{name}}>("application/merge-patch+json", "application/json"){{matches}}{{emits}}
                        .Produces<{{name}}>(StatusCodes.Status200OK);{{(entity.Deletable ? $"""

            endpoints.MapDelete("{path}/{OpenBrace}{id}{CloseBrace}", (Func<string, HttpContext, I{name}Writer, Task<IResult>>)DeleteAsync)
                .RequirePermission("{permission}.Delete")
                .EolentOperation(Module, "{operation}Delete", Tenancy.TenantScoped, "{name}", "Delete a {name}."){(entity.Versioned ? "\n                .RequiresIfMatch()" : "")}
                .Produces(StatusCodes.Status204NoContent);
    """ : "")}}
            """;
    }

    public static string Handlers(GenEntity entity, string path, string id)
    {
        var name = entity.Name;
        var etag = entity.Versioned ? "\n    context.Response.SetETag(record);" : "";
        var check = entity.Versioned ? "\n            context.Request.CheckIfMatch(current);" : "";
        var handlers = $$"""
            private static async Task<IResult> CreateAsync(HttpContext context, I{{name}}Writer writer)
            {
                var body = await ReadObjectAsync(context).ConfigureAwait(false);
                var record = await writer.CreateAsync(body, context.RequestAborted).ConfigureAwait(false);{{etag}}
                return Results.Created($"{{path}}/{record.Id}", record);
            }

            private static async Task<IResult> UpdateAsync(string {{id}}, HttpContext context, I{{name}}Writer writer)
            {
                if (!Guid.TryParse({{id}}, out var key))
                {
                    throw EolentException.NotFound();
                }

                // The body is read once, before the transaction; what is wrong with it is said after the record is found and its version checked.
                var body = default(JsonElement);
                EolentException? wrong = null;
                try
                {
                    body = await ReadObjectAsync(context).ConfigureAwait(false);
                }
                catch (EolentException exception)
                {
                    wrong = exception;
                }

                var record = await writer.UpdateAsync(
                    key,
                    body,
                    current =>
                    {{{check}}
                        if (wrong is not null)
                        {
                            throw wrong;
                        }
                    },
                    context.RequestAborted).ConfigureAwait(false);{{etag}}
                return Results.Ok(record);
            }

            {{(entity.Deletable ? $$"""
            private static async Task<IResult> DeleteAsync(string {{id}}, HttpContext context, I{{name}}Writer writer)
            {
                if (!Guid.TryParse({{id}}, out var key))
                {
                    throw EolentException.NotFound();
                }

                await writer.DeleteAsync(key, current =>{{(entity.Versioned ? " context.Request.CheckIfMatch(current)" : " { }")}}, context.RequestAborted).ConfigureAwait(false);
                return Results.NoContent();
            }

            """ : "")}}private static async Task<JsonElement> ReadObjectAsync(HttpContext context)
            {
                var body = await context.Request.ReadJsonBodyAsync<JsonElement>(context.RequestAborted).ConfigureAwait(false);
                return body.ValueKind == JsonValueKind.Object ? body : throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
            }

            """;
        return string.Join('\n', handlers.TrimEnd().Split('\n').Select(static (l, i) => l.Length == 0 || i == 0 ? l : "    " + l)) + "\n\n    ";
    }
}
