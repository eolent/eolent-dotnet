using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Eolent.Cli;

/// <summary>The one computed value <c>--total total=quantity*unitPrice</c> names: the sum over the lines of the product of two of their fields.</summary>
/// <param name="Name">The property of the record that holds the sum (<c>Total</c>).</param>
/// <param name="First">The first factor, a field of the lines.</param>
/// <param name="Second">The second factor.</param>
internal sealed record LineTotal(string Name, EntityField First, EntityField Second)
{
    /// <summary>The property of a line that holds its product.</summary>
    public const string Amount = "Amount";

    /// <summary>The name of the record's property on the wire.</summary>
    public string Wire => char.ToLowerInvariant(Name[0]) + Name[1..];
}

/// <summary>What the command knows about the lines it adds and about the record that gets them.</summary>
/// <param name="Prefix">The application's prefix.</param>
/// <param name="Module">The module.</param>
/// <param name="Parent">The record's entity (<c>Order</c>).</param>
/// <param name="ParentPlural">Its plural, as its permissions name it.</param>
/// <param name="ParentRoute">Where the record's list is.</param>
/// <param name="CreateParameters">The parameters of the record's create request, as its rules file declares them.</param>
/// <param name="RequiredParent">The wire names of the record's required properties, which a change cannot clear.</param>
/// <param name="Line">The lines' entity, as <c>entity add</c> would read it.</param>
/// <param name="Total">The computed value, or null when none was asked for.</param>
internal sealed record LinesShape(string Prefix, string Module, string Parent, string ParentPlural, ApiRoute ParentRoute, string CreateParameters, IReadOnlyList<string> RequiredParent, EntityDefinition Line, LineTotal? Total)
{
    public string Ns => Prefix + "." + Module;

    public string ModuleKey => char.ToLowerInvariant(Module[0]) + Module[1..];

    public string Child => Line.Name;

    /// <summary>The property of a line that holds the id of its record.</summary>
    public string ParentId => Parent + "Id";

    public string ParentIdWire => char.ToLowerInvariant(Parent[0]) + Parent[1..] + "Id";

    public string Service => Parent + "LinesService";

    public string Totals => Parent + "Totals";

    public string Segment => ApiRoute.SegmentOf(Line.Plural);

    /// <summary>The fields of a line that a request names.</summary>
    public IReadOnlyList<EntityField> Client => Line.ClientFields;

    /// <summary>The other entities the fields of a line point at.</summary>
    public IReadOnlyList<string> Targets => [.. Line.Fields.Select(static f => f.Reference).OfType<string>().Distinct(StringComparer.Ordinal)];
}

/// <summary>
/// The files of the lines of a record (hub ADR 0046, spec/lines.md; <c>entity add --lines-of</c>), as text: what the sample writes by hand in one file, split along the layers of a module. The record's own files are
/// edited, not replaced (<c>LinesAdd.cs</c>). The computing function is in the Domain layer and is the one that both the save and the preview call.
/// </summary>
internal static partial class LinesGenerator
{
    private static readonly Regex ExtraBlankLines = new(@"\n([ \t]*\n)+(?=[ \t]*\n)|(?<=\{[ \t]*\n)([ \t]*\n)+|\n([ \t]*\n)+(?=[ \t]*\}|[ \t]*\)[;,]?[ \t]*\n)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string Tidy(string text) => ExtraBlankLines.Replace(text.Replace("\r\n", "\n", StringComparison.Ordinal), "\n");

    /// <summary>The new files, as paths relative to the module's folder, with their text.</summary>
    public static IReadOnlyList<(string Path, string Text)> Files(LinesShape s)
    {
        ArgumentNullException.ThrowIfNull(s);
        return
        [
            ($"{s.Ns}.Domain/{s.Child}.cs", Tidy(Domain(s))),
            ($"{s.Ns}.Domain/{s.Totals}.cs", Tidy(TotalsFile(s))),
            ($"{s.Ns}.Application/{s.Child}Rules.cs", Tidy(Rules(s))),
            ($"{s.Ns}.Application/{s.Child}Store.cs", Tidy(StoreInterface(s))),
            ($"{s.Ns}.Application/{s.Service}.cs", Tidy(ServiceFile(s))),
            ($"{s.Ns}.Application/{s.Child}Service.cs", Tidy(LoadFile(s))),
            ($"{s.Ns}.Infrastructure/{s.Child}Store.cs", Tidy(Infrastructure(s))),
            ($"{s.Ns}.Api/{s.Parent}Lines.cs", Tidy(Endpoints(s))),
            ($"../../tests/{s.Ns}.Tests/{s.Parent}LinesTests.cs", Tidy(Tests(s))),
        ];
    }

    private static string Join(IEnumerable<string> parts, string separator = "\n") => string.Join(separator, parts);

    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    // A client field of a request: always nullable, so that a preview takes unfinished input and a missing value is told apart from zero.
    private static string Optional(EntityField f) => f.Clr + "?";

    private static string Domain(LinesShape s)
    {
        var fields = Join(s.Line.Fields.Select(f => $"    /// <summary>The {f.Wire}.</summary>\n    public {f.PropertyType} {f.Name} {{ get; set; }}{(f is { IsText: true, Required: true } ? " = string.Empty;" : f is { IsJson: true, Required: true } ? " = JsonField.Parse(\"{}\");" : string.Empty)}\n"));
        var amount = s.Total is null ? string.Empty : $"\n    /// <summary>{s.Total.First.Name} times {s.Total.Second.Name}, computed by <see cref=\"{s.Totals}\"/> when the line is saved.</summary>\n    public decimal Amount {{ get; set; }}\n";
        return $$"""
            using System;
            using Eolent.Kernel.Domain;
            using Eolent.Kernel.Tenants;

            namespace {{s.Ns}}.Domain;

            /// <summary>
            /// A line of a {{s.Parent}} (hub ADR 0046): a part of it, saved with it. It has no version, no permission and no operation of its own but its list: the {{s.Parent}}'s cover it. The data layer shows a
            /// line only where its {{s.Parent}} is seen, and removes the lines with a {{s.Parent}} that goes for good.
            /// </summary>
            public sealed class {{s.Child}} : ITenantScoped, IRecordLine
            {
                /// <summary>The identifier, a UUIDv7 from <c>IIdGenerator</c>.</summary>
                public Guid Id { get; set; }

                /// <summary>The tenant the row belongs to; the data layer stamps it and never lets it change.</summary>
                public Guid TenantId { get; set; }

                /// <summary>The {{s.Parent}} of the line. It is set once: a line never moves to another record.</summary>
                public Guid {{s.ParentId}} { get; set; }

                /// <summary>The place of the line, from the order of the request.</summary>
                public int Position { get; set; }

            {{fields}}{{amount}}}

            """;
    }

    private static string TotalsFile(LinesShape s)
    {
        var values = s.Total is null ? string.Empty : $"decimal? {s.Total.First.Name}, decimal? {s.Total.Second.Name}";
        var doc = s.Total is null
            ? $"/// <summary>\n/// What the server computes of the lines of a {s.Parent}: the one function that both the save and the preview call, so that a save stores what the preview showed. No total was asked for: add the values\n/// it needs to <see cref=\"{s.Child}Values\"/> and the results to <see cref=\"{s.Parent}Amounts\"/>, and compute them here.\n/// </summary>"
            : $"/// <summary>\n/// What the server computes of the lines of a {s.Parent}: the one function that both the save and the preview call, so that a save stores what the preview showed. It is yours to change: another formula, a\n/// discount or a tax goes here, with the values it needs in <see cref=\"{s.Child}Values\"/>.\n/// </summary>";
        var record = s.Total is null
            ? $"/// <summary>The values of one line that the computation reads.</summary>\npublic sealed record {s.Child}Values();\n\n/// <summary>What is computed: nothing yet. <paramref name=\"Count\"/> is the number of lines.</summary>\n/// <param name=\"Count\">The number of lines.</param>\npublic sealed record {s.Parent}Amounts(int Count);"
            : $"/// <summary>The values of one line that the computation reads; one that is not there yet is null.</summary>\n/// <param name=\"{s.Total.First.Name}\">The {s.Total.First.Wire} of the line.</param>\n/// <param name=\"{s.Total.Second.Name}\">The {s.Total.Second.Wire} of the line.</param>\npublic sealed record {s.Child}Values({values});\n\n/// <summary>What is computed; a value that cannot be computed yet, or that does not fit its column, is null.</summary>\n/// <param name=\"{s.Total.Name}\">The sum of the amounts that could be computed.</param>\n/// <param name=\"Amounts\">The amount of each line, in the order of the lines.</param>\npublic sealed record {s.Parent}Amounts(decimal? {s.Total.Name}, IReadOnlyList<decimal?> Amounts);";
        var body = s.Total is null
            ? $$"""
                    /// <summary>Computes over the lines, in their order.</summary>
                    public static {{s.Parent}}Amounts Of(IReadOnlyList<{{s.Child}}Values> lines)
                    {
                        ArgumentNullException.ThrowIfNull(lines);
                        return new {{s.Parent}}Amounts(lines.Count);
                    }
                """
            : $$"""
                    // What a column of precision 19 and scale 4 holds is below this.
                    private const decimal Most = 1000000000000000m;

                    /// <summary>Computes over the lines, in their order: each amount rounded to four decimals, half away from zero, and their sum.</summary>
                    public static {{s.Parent}}Amounts Of(IReadOnlyList<{{s.Child}}Values> lines)
                    {
                        ArgumentNullException.ThrowIfNull(lines);
                        var amounts = lines.Select(static line => Amount(line.{{s.Total.First.Name}}, line.{{s.Total.Second.Name}})).ToList();
                        decimal? sum = 0m;
                        foreach (var amount in amounts)
                        {
                            sum = Fit(sum + (amount ?? 0m));
                        }

                        return new {{s.Parent}}Amounts(sum, amounts);
                    }

                    private static decimal? Amount(decimal? first, decimal? second)
                    {
                        try
                        {
                            return first is { } a && second is { } b ? Fit(Math.Round(a * b, 4, MidpointRounding.AwayFromZero)) : null;
                        }
                        catch (OverflowException)
                        {
                            return null;
                        }
                    }

                    private static decimal? Fit(decimal? value) => value is { } v && Math.Abs(v) < Most ? v : null;
                """;
        var usings = "using System;\nusing System.Collections.Generic;\n" + (s.Total is null ? string.Empty : "using System.Linq;\n");
        return $$"""
            {{usings}}
            namespace {{s.Ns}}.Domain;

            {{record}}

            {{doc}}
            public static class {{s.Totals}}
            {
            {{body}}
            }

            """;
    }

    // The request of one line and its rules. The rules are those `entity add` writes for a create of the same fields (read from the file it would write), over a request whose values are all optional.
    private static string Rules(LinesShape s)
    {
        var rules = EntityGenerator.Files(s.Prefix, s.Module, s.Line).First(f => f.Path.EndsWith($"{s.Child}Rules.cs", StringComparison.Ordinal)).Text;
        var head = $"public sealed class Create{s.Child}Validator : AbstractValidator<Create{s.Child}>\n{{\n";
        var constructor = $"    /// <summary>Creates the validator.</summary>\n    public Create{s.Child}Validator()\n    {{\n";
        var start = rules.IndexOf(head, StringComparison.Ordinal) + head.Length;
        var middle = rules.IndexOf(constructor, start, StringComparison.Ordinal);
        // From the line break that ends the constructor's head, so that a constructor with no rule (a line of references only) is found too.
        var bodyStart = middle + constructor.Length;
        var end = middle < 0 ? -1 : rules.IndexOf("\n    }\n}", bodyStart - 1, StringComparison.Ordinal);
        if (start < head.Length || middle < 0 || end < 0)
        {
            throw new InvalidOperationException("the rules of the lines could not be read from the generator's own output");
        }

        var consts = rules[start..middle].TrimEnd('\n');
        var body = end < bodyStart ? string.Empty : rules[bodyStart..end];
        // A column keeps only its scale: more decimals would be rounded on the way in, and the amounts would not be those of the stored values.
        var scales = Join(s.Client.Where(static f => f.Type == FieldType.Decimal).Select(static f => $"        RuleFor(static e => e.{f.Name}).Must(static v => v is null || decimal.Round(v.Value, {f.Scale.ToString(CultureInfo.InvariantCulture)}) == v.Value);"));
        var parameters = Join(s.Client.Select(f => $"{Optional(f)} {f.Name}").Prepend("string? Id"), ", ");
        var docs = Join(s.Client.Select(static f => $"/// <param name=\"{f.Name}\">The {f.Wire}.</param>").Prepend("/// <param name=\"Id\">The id of the line of the record that this is; none for a new line.</param>"));
        var usings = Join(rules.Split('\n').TakeWhile(static l => l.Length > 0).Where(static l => l.StartsWith("using ", StringComparison.Ordinal)));
        return $$"""
            {{usings}}

            namespace {{s.Ns}}.Application;

            /// <summary>One line as a create, a change or a preview sends it. A line is sent whole: an optional value that is left out is no value.</summary>
            {{docs}}
            public sealed record {{s.Child}}Input({{parameters}});

            /// <summary>The rules of one line. They live here, in one place, and every wrong value of every line is named in one answer.</summary>
            public sealed class {{s.Child}}Validator : AbstractValidator<{{s.Child}}Input>
            {
            {{consts}}

                /// <summary>Creates the validator.</summary>
                public {{s.Child}}Validator()
                {
            {{Join(new[] { body, scales }.Where(static t => t.Length > 0))}}
                }
            }

            """;
    }

    private static string StoreInterface(LinesShape s) => $$"""
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using {{s.Ns}}.Domain;

        namespace {{s.Ns}}.Application;

        /// <summary>Where the list of the lines is after one page: the record, the place among its lines and the id.</summary>
        public sealed record {{s.Child}}Position(Guid {{s.ParentId}}, int Position, Guid Id);

        /// <summary>One page of lines.</summary>
        public sealed record {{s.Child}}Page(IReadOnlyList<{{s.Child}}> Items, bool HasMore);

        /// <summary>The lines of the {{s.ParentPlural}}. Nothing here saves: the lines are saved with their record, by its unit of work.</summary>
        public interface I{{s.Child}}Store
        {
            /// <summary>The lines of one record, in their order, tracked: a change of them is saved with the record.</summary>
            Task<IReadOnlyList<{{s.Child}}>> OfAsync(Guid {{s.ParentIdWire}}, CancellationToken cancellationToken);

            /// <summary>A page of the lines of the records the caller may read, or of those named, ordered by record (backwards when <paramref name="descending"/>) and then by place.</summary>
            Task<{{s.Child}}Page> ListAsync(int limit, {{s.Child}}Position? after, IReadOnlyCollection<Guid>? records, bool descending, CancellationToken cancellationToken);

            /// <summary>How many lines the list has.</summary>
            Task<int> CountAsync(IReadOnlyCollection<Guid>? records, CancellationToken cancellationToken);

            /// <summary>Adds a new line to be saved.</summary>
            void Add({{s.Child}} line);

            /// <summary>Removes a line for good when its record is saved.</summary>
            void Remove({{s.Child}} line);
        }

        """;

    private static string ServiceFile(LinesShape s)
    {
        var parent = s.Parent;
        var child = s.Child;
        var lookups = s.Targets;
        static string Field(string t) => "_" + Camel(t) + "Lookup";
        var fields = string.Concat(lookups.Select(t => $"    private readonly I{t}Lookup {Field(t)};\n"));
        var parameters = string.Concat(lookups.Select(t => $", I{t}Lookup {Camel(t)}Lookup"));
        var assigns = string.Concat(lookups.Select(t => $"\n        ArgumentNullException.ThrowIfNull({Camel(t)}Lookup);\n        {Field(t)} = {Camel(t)}Lookup;"));
        var referenceChecks = Join(s.Line.Fields.Where(static f => f.Reference is not null).Select(f => $"                if (line.{f.Name} is {{ }} {f.Wire} && await {Field(f.Reference!)}.GetAsync({f.Wire}, cancellationToken).ConfigureAwait(false) is null)\n                {{\n                    errors.Add(ValidationItem.Invalid(RecordLines.PointerOf(index, \"{f.Wire}\")));\n                }}\n"));
        string Value(EntityField f) => f.Default is not null
            ? $"line.{f.Name} = input.{f.Name} ?? {child}Validator.{f.Name}Default;"
            : f.Required ? $"line.{f.Name} = input.{f.Name}{(f.IsValue ? "!.Value" : "!")};"
            : f.IsText ? $"line.{f.Name} = string.IsNullOrEmpty(input.{f.Name}) ? null : input.{f.Name};"
            : $"line.{f.Name} = input.{f.Name};";
        var values = Join(s.Client.Select(f => "            " + Value(f)));
        // A server value is the module's: a new line starts with its default, an existing one keeps what it has.
        var servers = Join(s.Line.Fields.Where(static f => f.Server && f.Default is not null).Select(f => $"                line.{f.Name} = {child}Validator.{f.Name}Default;"));
        var computed = s.Total is null ? string.Empty : $"\n        var amounts = {s.Totals}.Of([.. set.Sent.Select(static l => Values(l.Input))]);";
        var amount = s.Total is null ? string.Empty : $"\n            line.Amount = amounts.Amounts[number] ?? 0m;";
        var total = s.Total is null ? string.Empty : $"\n        record.{s.Total.Name} = amounts.{s.Total.Name} ?? 0m;";
        var valuesOf = s.Total is null
            ? $"    private static {child}Values Values({child}Input? line) => new();"
            : $"    private static {child}Values Values({child}Input? line) => new(line?.{s.Total.First.Name}, line?.{s.Total.Second.Name});";
        var fits = s.Total is null ? string.Empty : $$"""

                    // A result that does not fit its column is refused at the line that gives it, never saved as something else.
                    var computed = {{s.Totals}}.Of([.. sent.Select(Values)]);
                    var tooLarge = false;
                    for (var index = 0; index < sent.Count; index++)
                    {
                        if (sent[index] is { {{s.Total.First.Name}}: not null, {{s.Total.Second.Name}}: not null } && computed.Amounts[index] is null)
                        {
                            errors.Add(new ValidationItem("Eolent.Validation.OutOfRange", RecordLines.PointerOf(index)));
                            tooLarge = true;
                        }
                    }

                    if (!tooLarge && computed.{{s.Total.Name}} is null)
                    {
                        errors.Add(new ValidationItem("Eolent.Validation.OutOfRange", "/lines"));
                    }

            """;
        // A reference of a line is asked of the target's lookup; without one the check needs nothing but the request.
        var asks = referenceChecks.Length > 0;
        var check = asks ? "await CheckAsync" : "Check";
        var token = asks ? ", cancellationToken" : string.Empty;
        var awaited = asks ? ".ConfigureAwait(false)" : string.Empty;
        var signature = asks
            ? $"private async Task<LineSet<{child}, {child}Input>> CheckAsync(IReadOnlyList<{child}> existing, IReadOnlyList<{child}Input?> sent, List<ValidationItem> errors, CancellationToken cancellationToken)"
            : $"private static LineSet<{child}, {child}Input> Check(IReadOnlyList<{child}> existing, IReadOnlyList<{child}Input?> sent, List<ValidationItem> errors)";
        var contracts = lookups.Count > 0 ? $"using {s.Ns}.Contracts;\n" : string.Empty;
        return $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using Eolent.Kernel.Errors;
            using Eolent.Kernel.Identifiers;
            using Eolent.Kernel.Lines;
            using Eolent.Kernel.Validation;
            {{contracts}}using {{s.Ns}}.Domain;

            namespace {{s.Ns}}.Application;

            /// <summary>
            /// The use cases of a {{parent}} with its lines (spec/lines.md): one request names everything that is wrong with the record and with its lines, and both are saved by one unit of work, the record's.
            /// A line is changed only on a record that is loaded, which is how every change of the lines gives the {{parent}} a new version.
            /// </summary>
            public sealed class {{s.Service}}
            {
                private readonly {{parent}}Service _records;
                private readonly I{{child}}Store _lines;
                private readonly IIdGenerator _ids;
                private readonly TimeProvider _time;
            {{fields}}
                /// <summary>Creates the service.</summary>
                public {{s.Service}}({{parent}}Service records, I{{child}}Store lines, IIdGenerator ids, TimeProvider time{{parameters}})
                {
                    ArgumentNullException.ThrowIfNull(records);
                    ArgumentNullException.ThrowIfNull(lines);
                    ArgumentNullException.ThrowIfNull(ids);
                    ArgumentNullException.ThrowIfNull(time);
                    _records = records;
                    _lines = lines;
                    _ids = ids;
                    _time = time;{{assigns}}
                }

                /// <summary>The lines of a record the caller has loaded, in their order.</summary>
                public Task<IReadOnlyList<{{child}}>> OfAsync(Guid {{s.ParentIdWire}}, CancellationToken cancellationToken) => _lines.OfAsync({{s.ParentIdWire}}, cancellationToken);

                /// <summary>A page of the list of the lines.</summary>
                public Task<{{child}}Page> ListAsync(int limit, {{child}}Position? after, IReadOnlyCollection<Guid>? records, bool descending, CancellationToken cancellationToken)
                    => _lines.ListAsync(limit, after, records, descending, cancellationToken);

                /// <summary>How many lines the list has.</summary>
                public Task<int> CountAsync(IReadOnlyCollection<Guid>? records, CancellationToken cancellationToken) => _lines.CountAsync(records, cancellationToken);

                /// <summary>Creates a {{parent}} with its lines. <paramref name="errors"/> holds what reading the body found; what the rules find is added to it.</summary>
                public async Task<({{parent}} Record, IReadOnlyList<{{child}}> Lines)> CreateAsync(Create{{parent}} request, IReadOnlyList<{{child}}Input?> sent, List<ValidationItem> errors, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(request);
                    ArgumentNullException.ThrowIfNull(sent);
                    ArgumentNullException.ThrowIfNull(errors);
                    new Create{{parent}}Validator().Validate(request).AddTo(errors);
                    var set = {{check}}([], sent, errors{{token}}){{awaited}};
                    IReadOnlyList<{{child}}> saved = [];
                    var record = await _records.CreateAsync(request, record => saved = Apply(record, set), cancellationToken).ConfigureAwait(false);
                    return (record, saved);
                }

                /// <summary>
                /// Changes a loaded {{parent}} and, when the request has lines, makes them its whole set; without them they are not touched. The caller has checked the precondition of the version.
                /// </summary>
                public async Task<IReadOnlyList<{{child}}>> UpdateAsync({{parent}} entity, Update{{parent}} change, IReadOnlyList<{{child}}Input?>? sent, List<ValidationItem> errors, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(entity);
                    ArgumentNullException.ThrowIfNull(change);
                    ArgumentNullException.ThrowIfNull(errors);
                    new Update{{parent}}Validator().Validate(change).AddTo(errors);
                    // A required value that the change clears is named with the rest; the {{parent}}'s own service refuses it again when nothing else is wrong.
                    errors.AddRange(Required().Where(change.Cleared.Contains).Select(static name => ValidationItem.Required("/" + name)));
                    var existing = await _lines.OfAsync(entity.Id, cancellationToken).ConfigureAwait(false);
                    var set = {{check}}(sent is null ? [] : existing, sent ?? [], errors{{token}}){{awaited}};
                    var saved = existing;
                    await _records.UpdateAsync(entity, change, record =>
                    {
                        if (sent is not null)
                        {
                            saved = Apply(record, set);
                            record.UpdatedAt = _time.GetUtcNow();
                        }
                    }, cancellationToken).ConfigureAwait(false);
                    return saved;
                }

                /// <summary>What a save of these lines would compute, from the same function; nothing is written. A named record that the caller does not see is not found.</summary>
                public async Task<{{parent}}Amounts> PreviewAsync(Guid? id, IReadOnlyList<{{child}}Input?> sent, CancellationToken cancellationToken)
                {
                    ArgumentNullException.ThrowIfNull(sent);
                    if (id is { } named)
                    {
                        await _records.GetRequiredAsync(named, cancellationToken).ConfigureAwait(false);
                    }

                    return {{s.Totals}}.Of([.. sent.Select(Values)]);
                }

                // The required values of a {{parent}} that a change can send, by their names on the wire.
                private static string[] Required() => [@Required@];

            {{valuesOf}}

                // Everything that is wrong, in one answer: the set of the request against the lines of the record, each line's own rules, and what can only be asked of the data.
                {{signature}}
                {
                    var set = RecordLines.Match(existing, sent, static line => line.Id, errors);
                    var validator = new {{child}}Validator();
                    for (var index = 0; index < sent.Count; index++)
                    {
                        if (sent[index] is { } line)
                        {
                            validator.Validate(line).AddTo(errors, RecordLines.PointerOf(index));
            {{referenceChecks}}
                        }
                    }
            {{fits}}
                    return errors.Count > 0 ? throw new EolentValidationException(errors) : set;
                }

                // The lines sent become the lines of the record: each one whole, in the order sent; a line that is not sent is removed for good.
                private List<{{child}}> Apply({{parent}} record, LineSet<{{child}}, {{child}}Input> set)
                {
                    var saved = new List<{{child}}>(set.Sent.Count);{{computed}}
                    for (var number = 0; number < set.Sent.Count; number++)
                    {
                        var (index, input, existing) = set.Sent[number];
                        var line = existing ?? new {{child}} { Id = _ids.NewId(), {{s.ParentId}} = record.Id };
                        line.Position = index;
            {{values}}{{amount}}
                        if (existing is null)
                        {
            {{servers}}
                            _lines.Add(line);
                        }

                        saved.Add(line);
                    }

                    foreach (var removed in set.Removed)
                    {
                        _lines.Remove(removed);
                    }{{total}}
                    return saved;
                }
            }

            """.Replace("@Required@", Join(s.RequiredParent.Select(static name => "\"" + name + "\""), ", "), StringComparison.Ordinal);
    }

    private static string Infrastructure(LinesShape s)
    {
        var props = new StringBuilder();
        foreach (var f in s.Line.Fields)
        {
            props.Append(CultureInfo.InvariantCulture, $"            entity.Property(static e => e.{f.Name})");
            if (f.Type == FieldType.String)
            {
                props.Append(CultureInfo.InvariantCulture, $".HasMaxLength({s.Child}Validator.{f.Name}Length)");
            }

            if (f.Type == FieldType.Decimal)
            {
                props.Append(CultureInfo.InvariantCulture, $".HasPrecision({f.Precision.ToString(CultureInfo.InvariantCulture)}, {f.Scale.ToString(CultureInfo.InvariantCulture)})");
            }

            if (f.Required && f.IsText)
            {
                props.Append(".IsRequired()");
            }

            props.Append(";\n");
        }

        if (s.Total is not null)
        {
            props.Append("            entity.Property(static e => e.Amount).HasPrecision(19, 4);\n");
        }

        foreach (var f in s.Line.Fields.Where(static f => f.Reference is not null))
        {
            props.Append(CultureInfo.InvariantCulture, $"            entity.HasIndex(static e => new {{ e.TenantId, e.{f.Name} }});\n");
        }

        return $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using Eolent.Kernel.Data;
            using {{s.Ns}}.Application;
            using {{s.Ns}}.Domain;
            using Microsoft.EntityFrameworkCore;

            namespace {{s.Ns}}.Infrastructure;

            /// <summary>The table of the lines. The data layer adds what the manifest's <c>linesOf</c> says: the key to the {{s.Parent}}, the index of the place and the filter that shows a line only with its record.</summary>
            public sealed class {{s.Child}}Model : IModuleModel
            {
                /// <inheritdoc />
                public void Configure(ModelBuilder modelBuilder)
                {
                    ArgumentNullException.ThrowIfNull(modelBuilder);
                    modelBuilder.Entity<{{s.Child}}>(entity =>
                    {
                        entity.ToTable("{{s.ModuleKey}}_{{s.Line.Plural.ToLowerInvariant()}}");
                        entity.HasKey(static e => e.Id);
                        entity.Property(static e => e.Id).ValueGeneratedNever();
            {{props.ToString().TrimEnd('\n')}}
                    });
                }
            }

            /// <summary>Reads and adds lines through the application's context; the filters of the data layer decide which exist.</summary>
            public sealed class Ef{{s.Child}}Store : I{{s.Child}}Store
            {
                private readonly EolentDbContext _context;

                /// <summary>Creates the store; it lives as long as the request.</summary>
                public Ef{{s.Child}}Store(EolentDbContext context)
                {
                    ArgumentNullException.ThrowIfNull(context);
                    _context = context;
                }

                /// <inheritdoc />
                public async Task<IReadOnlyList<{{s.Child}}>> OfAsync(Guid {{s.ParentIdWire}}, CancellationToken cancellationToken)
                    => await _context.Set<{{s.Child}}>().Where(e => e.{{s.ParentId}} == {{s.ParentIdWire}}).OrderBy(static e => e.Position).ToListAsync(cancellationToken).ConfigureAwait(false);

                /// <inheritdoc />
                public async Task<{{s.Child}}Page> ListAsync(int limit, {{s.Child}}Position? after, IReadOnlyCollection<Guid>? records, bool descending, CancellationToken cancellationToken)
                {
                    var items = Of(records);
                    if (after is not null)
                    {
                        var (record, place, id) = (after.{{s.ParentId}}, after.Position, after.Id);
                        // The lines of one record stay in their order in both directions of the records.
                        items = descending
                            ? items.Where(e => e.{{s.ParentId}}.CompareTo(record) < 0 || (e.{{s.ParentId}} == record && (e.Position > place || (e.Position == place && e.Id.CompareTo(id) > 0))))
                            : items.Where(e => e.{{s.ParentId}}.CompareTo(record) > 0 || (e.{{s.ParentId}} == record && (e.Position > place || (e.Position == place && e.Id.CompareTo(id) > 0))));
                    }

                    var ordered = descending ? items.OrderByDescending(static e => e.{{s.ParentId}}) : items.OrderBy(static e => e.{{s.ParentId}});
                    var rows = await ordered.ThenBy(static e => e.Position).ThenBy(static e => e.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
                    return new {{s.Child}}Page(rows.Take(limit).ToList(), rows.Count > limit);
                }

                /// <inheritdoc />
                public Task<int> CountAsync(IReadOnlyCollection<Guid>? records, CancellationToken cancellationToken) => Of(records).CountAsync(cancellationToken);

                /// <inheritdoc />
                public void Add({{s.Child}} line)
                {
                    ArgumentNullException.ThrowIfNull(line);
                    _context.Set<{{s.Child}}>().Add(line);
                }

                /// <inheritdoc />
                public void Remove({{s.Child}} line)
                {
                    ArgumentNullException.ThrowIfNull(line);
                    _context.Set<{{s.Child}}>().Remove(line);
                }

                private IQueryable<{{s.Child}}> Of(IReadOnlyCollection<Guid>? records)
                {
                    var items = _context.Set<{{s.Child}}>().AsNoTracking();
                    if (records is null)
                    {
                        return items;
                    }

                    var wanted = records.ToList();
                    return items.Where(e => wanted.Contains(e.{{s.ParentId}}));
                }
            }

            """;
    }

    private static string Endpoints(LinesShape s)
    {
        var parent = s.Parent;
        var child = s.Child;
        var lineParams = Join(s.Line.Fields.Select(static f => $"{f.PropertyType} {f.Name}"), ", ");
        var lineShow = Join(s.Line.Fields.Select(static f => "line." + f.Name), ", ");
        if (s.Total is not null)
        {
            lineParams += ", decimal Amount";
            lineShow += ", line.Amount";
        }

        // The preview takes the body of a create with the record's id; a client may leave out anything, so every property of it is optional.
        var previewParams = Join(s.CreateParameters.Split(", ").Select(static p =>
        {
            var space = p.LastIndexOf(' ');
            var type = p[..space];
            return (type.EndsWith('?') ? type : type + "?") + p[space..];
        }).Append("Guid? Id").Append($"IReadOnlyList<{child}Input>? Lines"), ", ");
        var previewLine = s.Total is null
            ? $"/// <summary>What the server computes of one line: nothing yet.</summary>\npublic sealed record {child}Computed;\n\n/// <summary>What a save would compute.</summary>\npublic sealed record {parent}Preview(IReadOnlyList<{child}Computed> Lines);"
            : $"/// <summary>What the server computes of one line; null when it cannot yet.</summary>\npublic sealed record {child}Computed(decimal? Amount);\n\n/// <summary>What a save would compute, under the names that the read of a {parent} uses.</summary>\npublic sealed record {parent}Preview(decimal? {s.Total.Name}, IReadOnlyList<{child}Computed> Lines);";
        var previewAnswer = s.Total is null
            ? $"new {parent}Preview([.. Enumerable.Range(0, computed.Count).Select(static _ => new {child}Computed())])"
            : $"new {parent}Preview(computed.{s.Total.Name}, [.. computed.Amounts.Select(static a => new {child}Computed(a))])";
        return $$"""
            using System;
            using System.Collections.Generic;
            using System.Globalization;
            using System.Linq;
            using System.Text.Json;
            using System.Text.Json.Serialization;
            using System.Threading.Tasks;
            using Eolent.Kernel.AspNetCore;
            using Eolent.Kernel.Errors;
            using Eolent.Kernel.Lines;
            using Eolent.Kernel.Manifests;
            using {{s.Ns}}.Application;
            using {{s.Ns}}.Domain;
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Http;
            using Microsoft.AspNetCore.Routing;
            using Microsoft.Extensions.DependencyInjection;

            namespace {{s.Ns}}.Api;

            /// <summary>One line as the read of its {{parent}} shows it; the order of the array is the order of the lines.</summary>
            public sealed record {{child}}Response(Guid Id, {{lineParams}});

            /// <summary>One line as the list of the lines shows it, with the id of its {{parent}}.</summary>
            public sealed record {{child}}Item(Guid Id, Guid {{s.ParentId}}, {{lineParams}});

            /// <summary>The envelope of the list of the lines.</summary>
            public sealed record {{child}}ListResponse(IReadOnlyList<{{child}}Item> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

            /// <summary>The body of a preview: the body of a create, with the id of a {{parent}} that is saved. Every property may be left out.</summary>
            public sealed record {{parent}}PreviewBody({{previewParams}});

            {{previewLine}}

            /// <summary>The operations of the lines of a {{parent}}: the preview of what a save computes, and the list of the lines. The lines are written only through their {{parent}}.</summary>
            public static partial class {{parent}}Endpoints
            {
                private const string LineCursorPurpose = "{{s.ModuleKey}}-{{s.Line.Plural.ToLowerInvariant()}}";

                private static readonly ListQuerySpec LineSpec = new()
                {
                    Filterable = [new ListFilterSpec("{{s.ParentIdWire}}", ListFilterType.Uuid)],
                    Sortable = ["{{s.ParentIdWire}}"],
                    DefaultSort = new ListSort("{{s.ParentIdWire}}", Descending: false),
                };

                private static void MapLineOperations(IEndpointRouteBuilder endpoints)
                {
                    endpoints.MapPost("/api/v1/{{s.ParentRoute.Segment}}/actions/preview", (Func<HttpContext, {{s.Service}}, LineLimit, Task<IResult>>)PreviewAsync)
                        .RequirePermission("{{s.Module}}.{{s.ParentPlural}}.Read")
                        .EolentOperation(Module, "{{s.ModuleKey}}{{s.ParentPlural}}Preview", Tenancy.TenantScoped, "{{parent}}", "What a save of this {{parent}} would compute; nothing is saved.")
                        .Accepts<{{parent}}PreviewBody>("application/json")
                        .Produces<{{parent}}Preview>(StatusCodes.Status200OK);
                    endpoints.MapGet("/api/v1/{{s.Segment}}", (Func<HttpContext, {{s.Service}}, ListCursorCodec, Task<IResult>>)ListLinesAsync)
                        .RequirePermission("{{s.Module}}.{{s.ParentPlural}}.Read")
                        .EolentOperation(Module, "{{s.ModuleKey}}{{s.Line.Plural}}List", Tenancy.TenantScoped, "{{child}}", "The lines of the {{s.ParentPlural}} that the caller may read.")
                        .EolentList(LineSpec)
                        .Produces<{{child}}ListResponse>(StatusCodes.Status200OK);
                }

                // The answer of an operation that answers the record (spec/lines.md section 2): an action calls this too.
                internal static async Task<{{parent}}Response> DocumentAsync(HttpContext context, {{parent}} entity)
                    => Document(entity, await context.RequestServices.GetRequiredService<{{s.Service}}>().OfAsync(entity.Id, context.RequestAborted).ConfigureAwait(false));

                private static {{parent}}Response Document({{parent}} entity, IReadOnlyList<{{child}}> lines)
                    => Show(entity) with { Lines = [.. lines.OrderBy(static l => l.Position).Select(static line => new {{child}}Response(line.Id, {{lineShow}}))] };

                // Reads the body so that one answer names all that is wrong with the record and with its lines.
                private static async Task<({{parent}} Record, IReadOnlyList<{{child}}> Lines)> CreateWithLinesAsync(HttpContext context, {{s.Service}} service, LineLimit limit)
                {
                    var body = await context.Request.ReadJsonBodyAsync<JsonElement>(context.RequestAborted).ConfigureAwait(false);
                    var errors = new List<ValidationItem>();
                    var request = context.Request.ReadRecord<Create{{parent}}>(body, errors);
                    var sent = context.Request.ReadLines<{{child}}Input>(body, limit, nullIsNone: true, errors) ?? [];
                    return await service.CreateAsync(request, sent, errors, context.RequestAborted).ConfigureAwait(false);
                }

                // The body without the properties of the record that cannot be read as their type, each of them named: the reading of the change goes on with the rest.
                private static JsonElement Readable<T>(HttpRequest request, JsonElement body, List<ValidationItem> errors)
                    where T : class
                {
                    var found = new List<ValidationItem>();
                    _ = request.ReadRecord<T>(body, found);
                    errors.AddRange(found);
                    var wrong = found.Select(static item => item.BodyPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    return wrong.Count == 0 ? body : JsonSerializer.SerializeToElement(body.EnumerateObject().Where(p => !wrong.Contains("/" + p.Name)).ToDictionary(static p => p.Name, static p => p.Value));
                }

                // The amounts a save would store, from the same function, with nothing written. Unfinished input is not an error; what cannot be read is.
                private static async Task<IResult> PreviewAsync(HttpContext context, {{s.Service}} service, LineLimit limit)
                {
                    var body = await context.Request.ReadJsonBodyAsync<JsonElement>(context.RequestAborted).ConfigureAwait(false);
                    var errors = new List<ValidationItem>();
                    _ = context.Request.ReadRecord<Create{{parent}}>(body, errors);
                    var sent = context.Request.ReadLines<{{child}}Input>(body, limit, nullIsNone: true, errors) ?? [];
                    if (errors.Count > 0)
                    {
                        throw new EolentValidationException(errors);
                    }

                    Guid? id = null;
                    if (body.EnumerateObject().FirstOrDefault(static p => string.Equals(p.Name, "id", StringComparison.OrdinalIgnoreCase)).Value is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } named)
                    {
                        id = named.ValueKind == JsonValueKind.String && Guid.TryParse(named.GetString(), out var key) ? key : throw EolentException.NotFound();
                    }

                    var computed = await service.PreviewAsync(id, sent, context.RequestAborted).ConfigureAwait(false);
                    return Results.Ok({{previewAnswer}});
                }

                private static async Task<IResult> ListLinesAsync(HttpContext context, {{s.Service}} service, ListCursorCodec codec)
                {
                    var request = ListQueryParser.Parse(context.Request, LineSpec);
                    var records = request.Equal.TryGetValue("{{s.ParentIdWire}}", out var values) ? values.Cast<Guid>().ToList() : null;
                    var descending = request.Sort[0].Descending;
                    {{child}}Position? after = null;
                    if (request.Cursor is not null)
                    {
                        var position = codec.Decode(LineCursorPurpose, request, request.Cursor);
                        if (position is null || position.Count != 3 || !Guid.TryParse(position[0], out var record)
                            || !int.TryParse(position[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var place) || !Guid.TryParse(position[2], out var id))
                        {
                            throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
                        }

                        after = new {{child}}Position(record, place, id);
                    }

                    int? total = request.IncludeTotal ? await service.CountAsync(records, context.RequestAborted).ConfigureAwait(false) : null;
                    var page = await service.ListAsync(request.Limit, after, records, descending, context.RequestAborted).ConfigureAwait(false);
                    string? next = null;
                    if (page.HasMore)
                    {
                        var last = page.Items[^1];
                        next = codec.Encode(LineCursorPurpose, request, [last.{{s.ParentId}}.ToString(), last.Position.ToString(CultureInfo.InvariantCulture), last.Id.ToString()]);
                    }

                    return Results.Json(new {{child}}ListResponse([.. page.Items.Select(static line => new {{child}}Item(line.Id, line.{{s.ParentId}}, {{lineShow}}))], next, total));
                }
            }

            """;
    }

    private static string Tests(LinesShape s)
    {
        var parent = s.Parent;
        var child = s.Child;
        var segment = s.ParentRoute.Segment;
        var references = s.Client.Where(static f => f.Reference is not null).ToList();
        static string Local(EntityField f) => "referred" + f.Name;
        var referred = string.Concat(references.Select(static f => $"        var {Local(f)} = await AddFor{f.Name}Async(host);\n"));
        var adders = string.Concat(references.Select(static f => $$"""

                private static async Task<Guid> AddFor{{f.Name}}Async(@Module@ApiHost host)
                {
                    var id = Guid.CreateVersion7();
                    var now = DateTimeOffset.UtcNow;
                    await host.InTenantAsync(@Module@ApiHost.TenantA, context => context.Set<{{f.Reference}}>().Add(new {{f.Reference}} { Id = id, CreatedAt = now, UpdatedAt = now }));
                    return id;
                }

            """)).Replace("@Module@", s.Module, StringComparison.Ordinal);
        string Line(bool first) => "new Dictionary<string, object?> { " + Join(s.Client.Select(f => $"[\"{f.Wire}\"] = {(f.Reference is not null ? Local(f) : first ? f.Sample : f.OtherSample)}"), ", ") + " }";
        string Number(EntityField f, bool first) => f.Type == FieldType.Decimal ? (first ? f.Sample : f.OtherSample) : $"{(first ? f.Sample : f.OtherSample).TrimEnd('L')}m";
        var expected = s.Total is null ? string.Empty : $"({Number(s.Total.First, true)} * {Number(s.Total.Second, true)}) + ({Number(s.Total.First, false)} * {Number(s.Total.Second, false)})";
        var assertTotal = s.Total is null ? string.Empty : $"\n            Assert.Equal({expected}, saved.GetProperty(\"{s.Total.Wire}\").GetDecimal());\n            Assert.Equal({Number(s.Total.First, true)} * {Number(s.Total.Second, true)}, saved.GetProperty(\"lines\")[0].GetProperty(\"amount\").GetDecimal());";
        var field = s.Client[0].Wire;
        var unit = s.Total is null ? string.Empty : $$"""

                [Fact]
                public void The_amounts_and_their_sum_are_computed_and_one_that_is_not_finished_is_left_out()
                {
                    var computed = {{s.Totals}}.Of([new {{child}}Values(2m, 3m), new {{child}}Values(null, 3m), new {{child}}Values(decimal.MaxValue, 2m)]);
                    Assert.Equal([6m, null, null], computed.Amounts);
                    Assert.Equal(6m, computed.{{s.Total.Name}});
                }

            """;
        var usings = "using System;\nusing System.Collections.Generic;\nusing System.Linq;\nusing System.Net;\nusing System.Net.Http;\nusing System.Text.Json;\nusing System.Threading.Tasks;\n"
            + (s.Total is not null || references.Count > 0 ? $"using {s.Ns}.Domain;\n" : string.Empty);
        return $$"""
            {{usings}}
            namespace {{s.Ns}}.Tests;

            /// <summary>The lines of a {{parent}} over HTTP: saved with their record, computed by the server, previewed without a write.</summary>
            public sealed partial class {{parent}}ApiTests
            {{{unit}}{{adders}}
                private static async Task<(JsonElement Body, string ETag)> ReadRecordAsync(HttpClient client, Guid id)
                {
                    using var response = await client.GetAsync(new Uri($"/api/v1/{{segment}}/{id}", UriKind.Relative));
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    return (await {{s.Module}}ApiHost.ReadAsync(response), response.Headers.ETag!.ToString());
                }

                private static async Task<HttpResponseMessage> PatchAsync(HttpClient client, Guid id, object body)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Patch, new Uri($"/api/v1/{{segment}}/{id}", UriKind.Relative)) { Content = {{s.Module}}ApiHost.Json(body, "application/merge-patch+json") };
                    request.Headers.TryAddWithoutValidation("If-Match", "*");
                    return await client.SendAsync(request);
                }

                [Fact]
                public async Task The_lines_are_saved_in_their_order_with_their_record_and_listed()
                {
                    await using var host = new {{s.Module}}ApiHost();
                    var id = await CreateAsync(host, {{s.Module}}ApiHost.AdminA, {{s.Module}}ApiHost.TenantA);
            {{referred}}        using var client = host.Client({{s.Module}}ApiHost.AdminA, {{s.Module}}ApiHost.TenantA);
                    var before = await ReadRecordAsync(client, id);
                    Assert.Equal(0, before.Body.GetProperty("lines").GetArrayLength());
                    using (var patched = await PatchAsync(client, id, new { lines = new[] { {{Line(true)}}, {{Line(false)}} } }))
                    {
                        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
                        var saved = await {{s.Module}}ApiHost.ReadAsync(patched);
                        Assert.Equal(2, saved.GetProperty("lines").GetArrayLength());{{assertTotal}}
                    }

                    var after = await ReadRecordAsync(client, id);
                    Assert.Equal(2, after.Body.GetProperty("lines").GetArrayLength());
                    Assert.NotEqual(before.ETag, after.ETag);
                    using var records = await client.GetAsync(new Uri("/api/v1/{{s.ParentRoute.Segment}}", UriKind.Relative));
                    Assert.False((await {{s.Module}}ApiHost.ReadAsync(records)).GetProperty("items")[0].TryGetProperty("lines", out _));
                    using var list = await client.GetAsync(new Uri($"/api/v1/{{s.Segment}}?filter[{{s.ParentIdWire}}]={id}&limit=1", UriKind.Relative));
                    var page = await {{s.Module}}ApiHost.ReadAsync(list);
                    Assert.Equal(id, page.GetProperty("items")[0].GetProperty("{{s.ParentIdWire}}").GetGuid());
                    var cursor = Uri.EscapeDataString(page.GetProperty("nextCursor").GetString()!);
                    using var second = await client.GetAsync(new Uri($"/api/v1/{{s.Segment}}?filter[{{s.ParentIdWire}}]={id}&limit=1&cursor={cursor}", UriKind.Relative));
                    Assert.Equal(1, (await {{s.Module}}ApiHost.ReadAsync(second)).GetProperty("items").GetArrayLength());

                    using (var untouched = await PatchAsync(client, id, new Dictionary<string, object?>()))
                    {
                        Assert.Equal(2, (await {{s.Module}}ApiHost.ReadAsync(untouched)).GetProperty("lines").GetArrayLength());
                    }

                    using var emptied = await PatchAsync(client, id, new { lines = Array.Empty<object>() });
                    Assert.Equal(0, (await {{s.Module}}ApiHost.ReadAsync(emptied)).GetProperty("lines").GetArrayLength());
                }

                [Fact]
                public async Task Every_wrong_line_is_named_in_one_answer_and_nothing_is_saved()
                {
                    await using var host = new {{s.Module}}ApiHost();
                    var id = await CreateAsync(host, {{s.Module}}ApiHost.AdminA, {{s.Module}}ApiHost.TenantA);
                    using var client = host.Client({{s.Module}}ApiHost.AdminA, {{s.Module}}ApiHost.TenantA);
                    var first = new Dictionary<string, object?> { ["{{field}}"] = new { } };
                    var second = new Dictionary<string, object?> { ["id"] = "not-a-line" };
                    using var response = await PatchAsync(client, id, new { lines = new[] { first, second } });
                    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                    var pointers = (await {{s.Module}}ApiHost.ReadAsync(response)).GetProperty("errors").EnumerateArray().Select(static e => e.GetProperty("pointer").GetString()).ToList();
                    Assert.Contains("/lines/0/{{field}}", pointers);
                    Assert.Contains("/lines/1/id", pointers);
                    Assert.Equal(0, (await ReadRecordAsync(client, id)).Body.GetProperty("lines").GetArrayLength());
                }

                [Fact]
                public async Task A_preview_takes_unfinished_lines_and_saves_nothing()
                {
                    await using var host = new {{s.Module}}ApiHost();
                    var id = await CreateAsync(host, {{s.Module}}ApiHost.AdminA, {{s.Module}}ApiHost.TenantA);
                    using var client = host.Client({{s.Module}}ApiHost.AdminA, {{s.Module}}ApiHost.TenantA);
                    var before = await ReadRecordAsync(client, id);
                    var body = new Dictionary<string, object?> { ["id"] = id, ["lines"] = new[] { new Dictionary<string, object?>() } };
                    using var response = await client.PostAsync(new Uri("/api/v1/{{segment}}/actions/preview", UriKind.Relative), {{s.Module}}ApiHost.Json(body));
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    Assert.Equal(1, (await {{s.Module}}ApiHost.ReadAsync(response)).GetProperty("lines").GetArrayLength());
                    var after = await ReadRecordAsync(client, id);
                    Assert.Equal(before.ETag, after.ETag);
                    Assert.Equal(0, after.Body.GetProperty("lines").GetArrayLength());

                    using var other = host.Client({{s.Module}}ApiHost.AdminB, {{s.Module}}ApiHost.TenantB);
                    using var unseen = await other.PostAsync(new Uri("/api/v1/{{segment}}/actions/preview", UriKind.Relative), {{s.Module}}ApiHost.Json(body));
                    Assert.Equal(HttpStatusCode.NotFound, unseen.StatusCode);
                    using var lines = await other.GetAsync(new Uri("/api/v1/{{s.Segment}}", UriKind.Relative));
                    Assert.Equal(0, (await {{s.Module}}ApiHost.ReadAsync(lines)).GetProperty("items").GetArrayLength());
                }
            }

            """;
    }
}
