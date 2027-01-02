using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Eolent.Cli;

/// <summary>The types a generated field can have.</summary>
internal enum FieldType
{
    String,
    Int,
    Long,
    Decimal,
    Bool,
    Date,
    DateTime,
    Guid,
    /// <summary>A secret of the record: written, never read back (hub spec/settings.md section 2a).</summary>
    Secret,
    /// <summary>A JSON field: an object of a shape that is not fixed (spec/api-conventions.md section 4).</summary>
    Json,
}

/// <summary>One field of a generated entity, as <c>--field name:type[:option]...</c> describes it.</summary>
/// <param name="Name">The name in code (PascalCase).</param>
/// <param name="Type">The type.</param>
/// <param name="Required">Whether a value is required.</param>
/// <param name="Length">The longest text (a string field).</param>
/// <param name="Precision">The number of digits of a decimal.</param>
/// <param name="Scale">The number of digits after the decimal point.</param>
/// <param name="Reference">The entity of the same module whose id this guid field holds (<c>ref=Ticket</c>), or null: the screens then offer a picker of that entity instead of a text box.</param>
/// <param name="AddOn">The add-on's record whose id this guid field holds (<c>ref=Parties.Company</c>, see <see cref="AddOnReference"/>), or null.</param>
/// <param name="Values">The codes a string field takes (<c>values=Open|InProgress|Closed</c>), a fixed list the code relies on, or null for free text.</param>
/// <param name="Default">The value a new row takes when the create does not name one (<c>default=Open</c>): one of <paramref name="Values"/>, or null.</param>
/// <param name="Numbered">Whether the module gives the field its value from a series when the record is created (<c>--number</c>); it is a <see cref="Server"/> field.</param>
/// <param name="Server">
/// Whether only the module writes the field (<c>server</c>): it is left out of the create and change requests, their validators, the generated tests' sample bodies and the screens' forms,
/// and it is in the answer (a booking's status, a supplier's reference, the last error).
/// </param>
/// <param name="Long">
/// Whether it is long text (the type <c>text</c>): a string of its own limits, with a textarea on the form, that is no column of a list, never names a row and is no key.
/// </param>
/// <param name="Group">The title of the group of the field on the screens (<c>group=Billing address</c>), or null. Only the web definition reads it.</param>
/// <param name="Sortable">Whether the list was asked to sort by it (<c>sortable</c>, <c>--sortable</c>).</param>
/// <param name="Filterable">Whether the list was asked to filter by it (<c>filterable</c>, <c>--filterable</c>).</param>
/// <param name="PeopleNumber">Whether it is a number that people use (the shown key of an imported table): the screens write it without grouping.</param>
/// <param name="ReadOnly">The API answers the value and takes none (a column of an imported table that the module or the other application writes): the web definition says so, and the screens show it and leave it off their forms.</param>
internal sealed record EntityField(string Name, FieldType Type, bool Required, int Length, int Precision, int Scale, string? Reference = null, IReadOnlyList<string>? Values = null, string? Default = null, bool Server = false, bool Long = false, string? Group = null, bool Sortable = false, bool Filterable = false, bool ReadOnly = false, bool Numbered = false, bool PeopleNumber = false, string? AddOn = null)
{
    /// <summary>Whether a client writes the field: it is in the create and change requests.</summary>
    public bool Client => !Server;

    /// <summary>The name on the wire (camelCase).</summary>
    public string Wire => char.ToLowerInvariant(Name[0]) + Name[1..];

    /// <summary>The C# type without a question mark.</summary>
    public string Clr => Type switch
    {
        FieldType.String or FieldType.Secret => "string",
        FieldType.Json => "JsonField",
        FieldType.Int => "int",
        FieldType.Long => "long",
        FieldType.Decimal => "decimal",
        FieldType.Bool => "bool",
        FieldType.Date => "DateOnly",
        FieldType.DateTime => "DateTimeOffset",
        _ => "Guid",
    };

    /// <summary>Whether the type is a value type (so that "no value" needs a nullable type).</summary>
    public bool IsValue => !IsText && !IsJson;

    /// <summary>Whether the property of the entity is a text: a string, or the protected text of a secret.</summary>
    public bool IsText => Type is FieldType.String or FieldType.Secret;

    /// <summary>Whether the field is a secret of the record.</summary>
    public bool IsSecret => Type == FieldType.Secret;

    /// <summary>Whether the field is a JSON field: no list carries it, nothing sorts or filters by it, and it never names a row.</summary>
    public bool IsJson => Type == FieldType.Json;

    /// <summary>The type of the property of the entity and of the response: required text and value types are not nullable.</summary>
    public string PropertyType => Required ? Clr : Clr + "?";

    /// <summary>The type of the parameter of the create record: a value that is required is still nullable, so that a missing one is told apart from zero; a text with a default is nullable, so that a missing one takes the default.</summary>
    public string CreateType => (IsText && Default is null) || IsJson ? PropertyType : Clr + "?";

    /// <summary>The type of the property of the change: every one is nullable (an absent property leaves the field alone).</summary>
    public string ChangeType => Clr + "?";

    /// <summary>A literal of a valid value, for the generated tests.</summary>
    public string Sample => Type switch
    {
        FieldType.String when Values is not null => "\"" + Values[0] + "\"",
        FieldType.String => Text("Sample"),
        FieldType.Secret => "\"sample-secret-1\"",
        FieldType.Json => "JsonField.Parse(\"{\\\"size\\\":1}\")",
        FieldType.Int => "1",
        FieldType.Long => "1L",
        FieldType.Decimal => DecimalSample(first: true),
        FieldType.Bool => "true",
        FieldType.Date => "new DateOnly(2026, 1, 31)",
        FieldType.DateTime => "new DateTimeOffset(2026, 1, 31, 12, 0, 0, TimeSpan.Zero)",
        _ => "Guid.Parse(\"11111111-1111-4111-8111-111111111111\")",
    };

    /// <summary>A literal of another valid value.</summary>
    public string OtherSample => Type switch
    {
        FieldType.String when Values is not null => "\"" + Values[^1] + "\"",
        FieldType.String => Text("Other"),
        FieldType.Secret => "\"sample-secret-2\"",
        FieldType.Json => "JsonField.Parse(\"{\\\"size\\\":2}\")",
        FieldType.Int => "2",
        FieldType.Long => "2L",
        FieldType.Decimal => DecimalSample(first: false),
        FieldType.Bool => "false",
        FieldType.Date => "new DateOnly(2026, 2, 28)",
        FieldType.DateTime => "new DateTimeOffset(2026, 2, 28, 12, 0, 0, TimeSpan.Zero)",
        _ => "Guid.Parse(\"22222222-2222-4222-8222-222222222222\")",
    };

    /// <summary>A string literal of the text, cut to the length of the field, so that the length rule of the validators accepts it.</summary>
    private string Text(string text) => "\"" + (Length > 0 && Length < text.Length ? text[..Length] : text) + "\"";

    /// <summary>A decimal literal that fits the column: 1.5m or 2.5m where it has an integer digit and a decimal one, a whole number where the scale is 0, below one where all digits are decimals.</summary>
    private string DecimalSample(bool first)
    {
        if (Scale == 0)
        {
            return first ? "1m" : "2m";
        }

        if (Precision == Scale)
        {
            return first ? "0.5m" : "0.4m";
        }

        return first ? "1.5m" : "2.5m";
    }
}

/// <summary>A starting row of a lookup entity (<c>--row Urgent=Very urgent</c>): its code and its name.</summary>
internal sealed record LookupRow(string Code, string Name);

/// <summary>
/// The entity <c>eolent entity add</c> generates: its names and its fields. A lookup (<c>--lookup</c>, plan SQ2: a list a tenant manages, such as priorities) has the fields name, code and sortOrder,
/// a list that sorts by sortOrder, and starting rows the module adds to every tenant.
/// </summary>
/// <remarks>
/// A key (<c>--key</c>, with <c>--key-within</c> for a child) is the natural key of a row: the key the other side of a mirror names it by. The table gets a unique index on (tenant, [parent,] key) and the store
/// <c>FindByKeyAsync</c> and <c>RemoveAsync</c>; an entity with a key and without the native create and update is a mirror that a sync writes through the store.
/// </remarks>
internal sealed partial record EntityDefinition(string Name, string Plural, IReadOnlyList<EntityField> Fields, bool Delete = false, string DeletePermission = "Delete", bool Create = true, bool Update = true, bool Lookup = false, IReadOnlyList<LookupRow>? Rows = null, string? Key = null, string? KeyWithin = null, string? Owned = null, bool SoftDelete = false)
{
    /// <summary>The column the owned rule adds: the owner for <c>person</c> (the data layer fills it), the department for <c>department</c> (the client may name it).</summary>
    public static EntityField OwnerField(string rule) => rule == "person"
        ? new EntityField("OwnerUserId", FieldType.Guid, false, 0, 0, 0, Server: true)
        : new EntityField("DepartmentId", FieldType.Guid, false, 0, 0, 0);

    /// <summary>The sample department of the generated tests: the one the test host puts the administrator in.</summary>
    public const string TestDepartment = "11111111-1111-4111-8111-111111111111";

    /// <summary>The route the entity's own endpoints have, or null for a new entity.</summary>
    public ApiRoute? Existing { get; init; }

    /// <summary>Where the list and the record are in the API.</summary>
    public ApiRoute Route => Existing ?? new ApiRoute(ApiRoute.SegmentOf(Plural), ApiRoute.IdParamOf(Name));

    /// <summary>The fields a client writes (all but the <see cref="EntityField.Server"/> ones), in their order.</summary>
    public IReadOnlyList<EntityField> ClientFields => [.. Fields.Where(static f => f.Client)];

    /// <summary>The key field, or null.</summary>
    public EntityField? KeyField => Key is null ? null : Fields.First(f => f.Name == Key);

    /// <summary>The parent field the key is unique within, or null.</summary>
    public EntityField? KeyWithinField => KeyWithin is null ? null : Fields.First(f => f.Name == KeyWithin);

    /// <summary>Whether the entity is a mirror: it has a key and neither the native create nor the native update, so a sync writes it through the store.</summary>
    public bool Mirror => Key is not null && !Create && !Update;

    /// <summary>
    /// Checks <c>--key</c>, <c>--key-within</c> and the server fields against the fields; the names are the command line's (any case of the first letter). Returns the problem for a command line that cannot
    /// work, or null, with the key names as the fields have them.
    /// </summary>
    public static (string? Key, string? KeyWithin, string? Problem) CheckKey(IReadOnlyList<EntityField> fields, string? key, string? keyWithin, bool lookup)
    {
        ArgumentNullException.ThrowIfNull(fields);
        if (fields.FirstOrDefault(static f => f.Server && f.IsSecret) is { } serverSecret)
        {
            return (null, null, $"{serverSecret.Name} is a secret, which a client writes and nobody reads: it cannot be server as well");
        }

        if (fields.FirstOrDefault(static f => f.Server && f.AddOn is not null) is { } serverAddOn)
        {
            return (null, null, $"{serverAddOn.Name} is ref={serverAddOn.AddOn} and server: the screens show no server field; leave out ref= (a plain guid the module fills) or server");
        }

        if (fields.FirstOrDefault(static f => f.Server && f.Reference is not null) is { } serverReference)
        {
            return (null, null, $"{serverReference.Name} is ref={serverReference.Reference} and server: a reference is checked where a client writes it, and a server field is never written by a client; leave out ref= (a plain guid the module fills) or server");
        }

        if (fields.All(static f => f.Server))
        {
            return (null, null, "every field is server, so no create or change could set anything: give at least one field a client writes");
        }

        if (keyWithin is not null && key is null)
        {
            return (null, null, "--key-within names the parent field the key is unique within: give --key too");
        }

        if (key is null)
        {
            return (null, null, null);
        }

        if (lookup)
        {
            return (null, null, "a lookup's key is its code (unique in the tenant already): leave out --key");
        }

        var keyField = Find(fields, key);
        if (keyField is null)
        {
            return (null, null, $"--key {key} names no field of the entity; give the field with --field too");
        }

        if (keyField.Type is not (FieldType.String or FieldType.Int or FieldType.Long or FieldType.Guid) || keyField.Long || !keyField.Required || keyField.Values is not null || keyField.Server)
        {
            return (null, null, $"the key {keyField.Name} must be a required string, int, long or guid field without values= that a client or the sync writes (not server): it names the row on the other side");
        }

        if (keyWithin is null)
        {
            return (keyField.Name, null, null);
        }

        var parent = Find(fields, keyWithin);
        if (parent is null || parent == keyField)
        {
            return (null, null, $"--key-within {keyWithin} names no other field of the entity; give the parent's id field (a required guid, usually ref=<Parent>) with --field too");
        }

        if (parent.Type != FieldType.Guid || !parent.Required || parent.Server)
        {
            return (null, null, $"the parent field {parent.Name} of --key-within must be a required guid field (usually ref=<Parent>) that is not server");
        }

        return (keyField.Name, parent.Name, null);
    }

    private static EntityField? Find(IReadOnlyList<EntityField> fields, string name)
        => fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Marks the fields named by <c>--server &lt;field&gt;</c> as server fields; the problem names one that is not a field.</summary>
    public static (IReadOnlyList<EntityField> Fields, string? Problem) MarkServer(IReadOnlyList<EntityField> fields, IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(names);
        if (names.FirstOrDefault(n => Find(fields, n) is null) is { } unknown)
        {
            return ([], $"--server {unknown} names no field of the entity; give the field with --field too (or mark it with the field option server: --field {unknown}:string:server)");
        }

        return ([.. fields.Select(f => names.Any(n => string.Equals(n, f.Name, StringComparison.OrdinalIgnoreCase)) ? f with { Server = true } : f)], null);
    }

    /// <summary>Marks the fields <c>--sortable</c> and <c>--filterable</c> name; returns the problem for a field that cannot be one, or null.</summary>
    public static (IReadOnlyList<EntityField> Fields, string? Problem) MarkQueried(IReadOnlyList<EntityField> fields, IReadOnlyList<string> sortable, IReadOnlyList<string> filterable)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(sortable);
        ArgumentNullException.ThrowIfNull(filterable);
        foreach (var (option, names) in new[] { ("sortable", sortable), ("filterable", filterable) })
        {
            if (names.FirstOrDefault(n => Find(fields, n) is null) is { } unknown)
            {
                return ([], $"--{option} {unknown} names no field of the entity; give the field with --field too (or mark it with the field option {option}: --field {unknown}:date:{option})");
            }
        }

        var marked = fields.Select(f => f with
        {
            Sortable = f.Sortable || sortable.Any(n => string.Equals(n, f.Name, StringComparison.OrdinalIgnoreCase)),
            Filterable = f.Filterable || filterable.Any(n => string.Equals(n, f.Name, StringComparison.OrdinalIgnoreCase)),
        }).ToList();
        var problem = marked.Select(static f => f.Sortable ? SortProblem(f) : null).FirstOrDefault(static p => p is not null)
            ?? marked.Select(static f => f.Filterable ? FilterProblem(f) : null).FirstOrDefault(static p => p is not null);
        return problem is null ? (marked, null) : ([], problem);
    }

    /// <summary>
    /// Whether a list is sorted by the field without being asked (the field that names a row), which is not whether it can be sorted by at all: the field is required, so every row has a value of it, and a value is short enough to be a position in a cursor. A field that may be empty is sorted by only when
    /// <c>sortable</c> asks for it; its empty values come last.
    /// </summary>
    public static bool CanSort(EntityField field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return field.Required && SortProblem(field) is null;
    }

    private static string? SortProblem(EntityField f)
        => f.IsSecret || f.IsJson || f.Long ? $"\"{f.Name}\" cannot be sortable: a list is not sorted by a secret, a JSON field or long text"
        : f.Type is FieldType.Bool or FieldType.Guid ? $"\"{f.Name}\" cannot be sortable: a yes-or-no or an id gives no order a person can use"
        : f.Type == FieldType.String && f.Length > MaxSortLength ? $"\"{f.Name}\" cannot be sortable: a text of more than {MaxSortLength} characters does not fit into a cursor"
        : null;

    private static string? FilterProblem(EntityField f)
        => f.IsSecret || f.IsJson || f.Long ? $"\"{f.Name}\" cannot be filterable: a list is not filtered by a secret, a JSON field or long text"
        : f.Name is "SearchText" or "SortBy" or "Ascending" or "Deleted" ? $"\"{f.Name}\" cannot be filterable: the list has a parameter of that name; choose another name"
        : f.Type == FieldType.String && f.Length > MaxSortLength ? $"\"{f.Name}\" cannot be filterable: a text of more than {MaxSortLength} characters does not fit into an index"
        : null;

    private const int MaxSortLength = 500;

    /// <summary>
    /// A required server field of an entity with the native create needs <c>default=</c>: the create takes no value for it from the request, so without one the new row
    /// would have none. A mirror (no native create) is written by its sync, which sets every field.
    /// </summary>
    public static string? CheckServerDefaults(IReadOnlyList<EntityField> fields, bool create)
    {
        ArgumentNullException.ThrowIfNull(fields);
        return create && fields.FirstOrDefault(static f => f.Server && f.Required && f.Default is null) is { } field
            ? $"the server field {field.Name} is required but the native create takes no value for it: give it values and a default (--field {char.ToLowerInvariant(field.Name[0])}{field.Name[1..]}:string:server:values=A|B:default=A), make it optional, or leave out the native create (--no-create) when a sync writes the rows"
            : null;
    }

    /// <summary>The fields of a lookup, in this order on both stacks: name first, so that it names a row.</summary>
    public static IReadOnlyList<EntityField> LookupFields { get; } =
    [
        new("Name", FieldType.String, true, 100, 0, 0),
        new("Code", FieldType.String, true, 50, 0, 0),
        new("SortOrder", FieldType.Int, true, 0, 0, 0),
    ];

    /// <summary>Reads the <c>--row Code[=Name]</c> texts of a lookup; the problem is the message for a command line that is wrong, or null.</summary>
    public static (IReadOnlyList<LookupRow> Rows, string? Problem) ParseRows(IReadOnlyList<string> texts)
    {
        ArgumentNullException.ThrowIfNull(texts);
        var rows = new List<LookupRow>();
        foreach (var text in texts)
        {
            var eq = text.IndexOf('=', StringComparison.Ordinal);
            var code = eq < 0 ? text : text[..eq];
            var name = eq < 0 ? Words(code) : text[(eq + 1)..].Trim();
            if (!IsCode(code) || code.Length > 50)
            {
                return ([], $"the row \"{text}\" is not Code or Code=Name: the code is one word starting with a capital letter, at most 50 characters (for example --row Low or --row 'Urgent=Very urgent')");
            }

            if (name.Length is 0 or > 100)
            {
                return ([], $"the name of the row {code} is empty or longer than 100 characters");
            }

            if (rows.Any(r => string.Equals(r.Code, code, StringComparison.Ordinal)))
            {
                return ([], $"the row {code} is given twice");
            }

            rows.Add(new LookupRow(code, name));
        }

        return (rows, null);
    }

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "Id", "TenantId", "CreatedAt", "UpdatedAt", "Version", "Cleared", "LegacyId" };

    private static readonly string[] SecretSuffixes = ["Password", "Secret", "Token", "ApiKey", "PrivateKey"];

    /// <summary>The secrets of the entity, in the order of its fields.</summary>
    public IReadOnlyList<EntityField> Secrets => [.. Fields.Where(static f => f.IsSecret)];

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9]*$")]
    private static partial Regex Identifier();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9]*( [A-Za-z0-9]+)*$")]
    private static partial Regex GroupTitle();

    /// <summary>The name of a group in the web definition: its title's words in camelCase (<c>Billing address</c> gives <c>billingAddress</c>).</summary>
    public static string GroupName(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        var words = title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return char.ToLowerInvariant(words[0][0]) + words[0][1..] + string.Concat(words.Skip(1).Select(static w => char.ToUpperInvariant(w[0]) + w[1..]));
    }

    /// <summary>
    /// The text field that names a row in lookups, searches and tests, or null when the entity has none: of the text fields a client writes, the first required one, else the first; a field of fixed
    /// values (a status) only when there is no other, as <c>@eolent/web</c> chooses it. A server field, a secret and long text never name a row.
    /// </summary>
    public EntityField? Display => DisplayOf(Fields);

    /// <summary>The field numbered from a series (<c>--number</c>), or null.</summary>
    public EntityField? NumberField => Fields.FirstOrDefault(static f => f.Numbered);

    /// <summary>The number property of each numbered entity this one refers to, by the entity's name: the generated tests set it on the rows they add.</summary>
    public IReadOnlyDictionary<string, string> ReferredNumbers { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The number property of an entity of the module that is there, when it is numbered from a series; else null.</summary>
    public static string? NumberPropertyOf(string moduleFolder, string ns, string entity)
    {
        var file = Path.Combine(moduleFolder, ns + ".Domain", entity + ".cs");
        var match = File.Exists(file) ? NumberKeyProperty().Match(File.ReadAllText(file)) : System.Text.RegularExpressions.Match.Empty;
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>
    /// What a row that a test adds straight through the data layer sets for its number: a value of its own, so that the row waits for no series (which only a create of the module makes). Empty without a number.
    /// </summary>
    public static string NumberAssignment(string? property) => property is null ? string.Empty : property + " = Guid.CreateVersion7().ToString(\"N\"), ";

    [System.Text.RegularExpressions.GeneratedRegex(@"public string\? NumberSequenceKey => (\w+)\.Length == 0")]
    private static partial System.Text.RegularExpressions.Regex NumberKeyProperty();

    /// <summary>The longest number of a series.</summary>
    public const int NumberLength = 32;

    /// <summary>The field of <c>--number name</c>: a text the module writes, or what is wrong with the name.</summary>
    public static (EntityField? Field, string? Problem) NumberFieldOf(string name)
    {
        var (fields, problem) = ParseFields([name + ":string:" + NumberLength.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        if (problem is not null)
        {
            return (null, problem);
        }

        return name.Contains(':', StringComparison.Ordinal)
            ? (null, "--number takes the name of the field only, such as --number Number")
            : (fields[0] with { Required = true, Server = true, Numbered = true }, null);
    }

    /// <summary>The display field of a list of fields (see <see cref="Display"/>).</summary>
    public static EntityField? DisplayOf(IReadOnlyList<EntityField> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        // A number from a series is what people call the record.
        if (fields.FirstOrDefault(static f => f.Numbered) is { } number)
        {
            return number;
        }

        var strings = fields.Where(static f => f.Type == FieldType.String && f.Client && !f.Long).ToList();
        var free = strings.Where(static f => f.Values is null).ToList();
        var text = free.Count > 0 ? free : strings;
        return text.FirstOrDefault(static f => f.Required) ?? text.FirstOrDefault();
    }

    /// <summary>
    /// What names a row of an entity without a <see cref="Display"/> field, as its definition and the references to it say it: the wire name of its key, else <c>id</c> (a short id, the last eight
    /// hexadecimal digits of the id). Null for an entity with a text field.
    /// </summary>
    public string? NameWithoutText => Display is not null ? null : NameKey?.Wire ?? "id";

    /// <summary>The key when it can name a row of an entity without a text field: a number. A guid key (often a reference) says nothing to a person, so such a row is named by its short id.</summary>
    public EntityField? NameKey => KeyField is { Type: FieldType.Int or FieldType.Long } key ? key : null;

    /// <summary>Reads the <c>--field</c> texts; the problem is the message for a command line that is wrong, or null.</summary>
    public static (IReadOnlyList<EntityField> Fields, string? Problem) ParseFields(IReadOnlyList<string> texts)
    {
        ArgumentNullException.ThrowIfNull(texts);
        if (texts.Count == 0)
        {
            return ([new EntityField("Name", FieldType.String, true, 100, 0, 0)], null);
        }

        var fields = new List<EntityField>();
        foreach (var text in texts)
        {
            var (field, problem) = ParseField(text);
            if (field is null)
            {
                return ([], problem);
            }

            if (fields.Any(f => string.Equals(f.Name, field.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return ([], $"the field \"{field.Name}\" is given twice");
            }

            fields.Add(field);
        }

        // A secret shows as <name>IsSet in the API, so no other field may have that name.
        if (fields.FirstOrDefault(s => s.IsSecret && fields.Any(f => string.Equals(f.Name, s.Name + "IsSet", StringComparison.OrdinalIgnoreCase))) is { } shown)
        {
            return ([], $"the secret \"{shown.Name}\" shows as {shown.Name}IsSet, which is also a field; choose another name");
        }

        return (fields, null);
    }

    internal static (EntityField? Field, string? Problem) ParseField(string text)
    {
        var parts = text.Split(':');
        if (parts.Length < 2 || !Identifier().IsMatch(parts[0]))
        {
            return (null, $"the field \"{text}\" is not name:type[:option]... (name: letters and digits)");
        }

        var name = char.ToUpperInvariant(parts[0][0]) + parts[0][1..];
        if (Reserved.Contains(name))
        {
            return (null, $"\"{name}\" is a field of every entity or of a change; choose another name");
        }

        FieldType? type = parts[1].ToUpperInvariant() switch
        {
            "STRING" or "TEXT" => FieldType.String,
            "INT" => FieldType.Int,
            "LONG" => FieldType.Long,
            "DECIMAL" => FieldType.Decimal,
            "BOOL" => FieldType.Bool,
            "DATE" => FieldType.Date,
            "DATETIME" => FieldType.DateTime,
            "GUID" => FieldType.Guid,
            "SECRET" => FieldType.Secret,
            "JSON" => FieldType.Json,
            _ => null,
        };
        if (type is null)
        {
            return (null, $"the type \"{parts[1]}\" of \"{name}\" is not one of string, text, int, long, decimal, bool, date, datetime, guid, secret, json");
        }

        if (type == FieldType.Secret)
        {
            if (!SecretSuffixes.Any(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
            {
                return (null, $"the secret \"{name}\" must have a name that ends in {string.Join(", ", SecretSuffixes)}, so that the audit log redacts it");
            }

            if (parts.Skip(2).Any(static o => !o.Equals("required", StringComparison.OrdinalIgnoreCase)))
            {
                return (null, $"a secret takes no option but required; \"{name}\" has \"{string.Join(':', parts.Skip(2))}\"");
            }
        }

        var required = false;
        int? length = null;
        (int, int)? precision = null;
        string? reference = null;
        string? addOn = null;
        IReadOnlyList<string>? values = null;
        string? defaultValue = null;
        var server = false;
        var sortable = false;
        var filterable = false;
        string? group = null;
        var isLong = parts[1].Equals("text", StringComparison.OrdinalIgnoreCase);
        var limit = isLong ? MaxTextLength : MaxLength;
        foreach (var option in parts.Skip(2))
        {
            if (option.Equals("required", StringComparison.OrdinalIgnoreCase) && !required)
            {
                required = true;
            }
            else if (option.Equals("server", StringComparison.OrdinalIgnoreCase) && !server)
            {
                server = true;
            }
            else if (option.Equals("sortable", StringComparison.OrdinalIgnoreCase) && !sortable)
            {
                sortable = true;
            }
            else if (option.Equals("filterable", StringComparison.OrdinalIgnoreCase) && !filterable)
            {
                filterable = true;
            }
            else if (length is null && type == FieldType.Json && LooksLikeLength(option))
            {
                if (!TryLength(option, JsonMaxLength, out var characters))
                {
                    return (null, $"the length of \"{name}\" must be a whole number from 1 to {JsonMaxLength} (\"{option}\"), the longest JSON field");
                }

                length = characters;
            }
            else if (length is null && type == FieldType.String && LooksLikeLength(option) && !TryLength(option, limit, out _))
            {
                return (null, isLong
                    ? $"the length of \"{name}\" must be a whole number from 1 to {MaxTextLength} (\"{option}\"), the longest long text"
                    : $"the length of \"{name}\" must be a whole number from 1 to {MaxLength} (\"{option}\"); for a longer text give the type text ({name}:text, up to {MaxTextLength} characters)");
            }
            else if (length is null && TryLength(option, limit, out var parsed))
            {
                if (type != FieldType.String)
                {
                    return (null, $"a length is for a string field; \"{name}\" is {parts[1]}");
                }

                length = parsed;
            }
            else if (precision is null && option.StartsWith("precision=", StringComparison.OrdinalIgnoreCase))
            {
                var numbers = option["precision=".Length..].Split(',');
                if (type != FieldType.Decimal || numbers.Length != 2 || !int.TryParse(numbers[0], NumberStyles.None, CultureInfo.InvariantCulture, out var p) || !int.TryParse(numbers[1], NumberStyles.None, CultureInfo.InvariantCulture, out var s) || p is < 1 or > 38 || s > p)
                {
                    return (null, $"precision=P,S is for a decimal field (1 <= P <= 38, S <= P); \"{name}\" has \"{option}\"");
                }

                precision = (p, s);
            }
            else if (reference is null && addOn is null && option.StartsWith("ref=", StringComparison.OrdinalIgnoreCase))
            {
                var target = option["ref=".Length..];
                if (target.Contains('.', StringComparison.Ordinal))
                {
                    if (type != FieldType.Guid || !AddOnReference.Known.ContainsKey(target))
                    {
                        return (null, $"ref=Module.Entity is for a guid field and names an add-on's record, one of {string.Join(", ", AddOnReference.Known.Keys.Order(StringComparer.Ordinal))}; \"{name}\" has \"{option}\"");
                    }

                    addOn = target;
                    continue;
                }

                if (type != FieldType.Guid || !Identifier().IsMatch(target) || !char.IsAsciiLetterUpper(target[0]))
                {
                    return (null, $"ref=Entity is for a guid field and names an entity of the module (one word starting with a capital letter); \"{name}\" has \"{option}\"");
                }

                reference = target;
            }
            else if (values is null && option.StartsWith("values=", StringComparison.OrdinalIgnoreCase))
            {
                var codes = option["values=".Length..].Split('|');
                if (type != FieldType.String || isLong || codes.Any(static c => !IsCode(c)))
                {
                    return (null, $"values=A|B|C is for a string field and lists codes (each one word starting with a capital letter, such as Open|InProgress|Closed); \"{name}\" has \"{option}\"");
                }

                if (codes.Distinct(StringComparer.Ordinal).Count() != codes.Length)
                {
                    return (null, $"a value of \"{name}\" is given twice (\"{option}\")");
                }

                values = codes;
            }
            else if (group is null && option.StartsWith("group=", StringComparison.OrdinalIgnoreCase))
            {
                group = option["group=".Length..];
                if (!GroupTitle().IsMatch(group))
                {
                    return (null, $"group=Title is the title of a group of the form: letters, digits and single spaces, starting with a letter (\"group=Billing address\", quoted in a shell); \"{name}\" has \"{option}\"");
                }
            }
            else if (defaultValue is null && option.StartsWith("default=", StringComparison.OrdinalIgnoreCase))
            {
                defaultValue = option["default=".Length..];
            }
            else
            {
                return (null, $"the option \"{option}\" of \"{name}\" is not required, server, sortable, filterable, a length, precision=P,S, ref=Entity, values=A|B|C, default=A or group=Title (each once)");
            }
        }

        var field = new EntityField(name, type.Value, required, length ?? (type == FieldType.Json ? JsonDefaultLength : isLong ? DefaultTextLength : 100), precision?.Item1 ?? 18, precision?.Item2 ?? 4, reference, values, defaultValue, server, isLong, group, sortable, filterable, AddOn: addOn);
        if ((sortable ? SortProblem(field) : null) is { } unsortable)
        {
            return (null, unsortable);
        }

        if ((filterable ? FilterProblem(field) : null) is { } unfilterable)
        {
            return (null, unfilterable);
        }

        if (server && group is not null)
        {
            return (null, $"\"{name}\" is a server field, which no screen shows: it takes no group");
        }

        if (defaultValue is not null && (values is null || !values.Contains(defaultValue, StringComparer.Ordinal)))
        {
            return (null, $"default={defaultValue} of \"{name}\" is not one of its values; a default needs values=A|B|C and names one of them");
        }

        if (values?.FirstOrDefault(v => v.Length > field.Length) is { } tooLong)
        {
            return (null, $"the value {tooLong} of \"{name}\" is longer than the field ({field.Length.ToString(CultureInfo.InvariantCulture)} characters); give a longer length or a shorter code");
        }

        return (field, null);
    }

    /// <summary>The words of a PascalCase code, as a name: the first as it is, the others in lower case (<c>VeryUrgent</c> gives "Very urgent", <c>InProgress</c> "In progress").</summary>
    public static string Words(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        var words = new System.Text.StringBuilder();
        for (var i = 0; i < code.Length; i++)
        {
            if (i > 0 && char.IsAsciiLetterUpper(code[i]) && !char.IsAsciiLetterUpper(code[i - 1]))
            {
                words.Append(' ').Append(char.ToLowerInvariant(code[i]));
            }
            else
            {
                words.Append(code[i]);
            }
        }

        return words.ToString();
    }

    internal static bool IsCode(string text) => text.Length > 0 && char.IsAsciiLetterUpper(text[0]) && text.All(char.IsAsciiLetterOrDigit);

    private const int MaxLength = 4000;

    // The limits of JsonField, which the tool does not reference.
    private const int JsonDefaultLength = 20_000;

    private const int JsonMaxLength = 40_000;

    private const int DefaultTextLength = 20_000;

    // The longest a value can be, so that a response with one such field stays within the 256 KB an Idempotency-Key keeps even when the JSON escapes every character in six bytes.
    private const int MaxTextLength = 40_000;

    private static bool LooksLikeLength(string option)
        => option.StartsWith("len=", StringComparison.OrdinalIgnoreCase) || (option.Length > 0 && option.All(char.IsAsciiDigit));

    private static bool TryLength(string option, int limit, out int length)
    {
        var text = option.StartsWith("len=", StringComparison.OrdinalIgnoreCase) ? option[4..] : option;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out length) && length is >= 1 && length <= limit;
    }
}
