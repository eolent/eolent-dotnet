using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Eolent.Cli.Db;

/// <summary>A command that cannot go on; the message is for the person and holds nothing of the connection.</summary>
internal sealed class ImportException : System.Exception
{
    public ImportException()
    {
    }

    public ImportException(string message)
        : base(message)
    {
    }

    public ImportException(string message, System.Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// <c>import/&lt;module&gt;.import.json</c>. A person edits it; a repeated import keeps what they changed. Where a value is <c>null</c> in an object that asks a question, the owner has not answered it.
/// </summary>
internal sealed class ImportReport
{
    public const int CurrentFormat = 1;

    public int FormatVersion { get; set; } = CurrentFormat;

    public string Module { get; set; } = "";

    public string Database { get; set; } = "";

    public string ServerVersion { get; set; } = "";

    public string Schema { get; set; } = "";

    public bool Django { get; set; }

    public List<ReportQuestion> Compatibility { get; set; } = [];

    public List<ReportEntity> Entities { get; set; } = [];

    /// <summary>What the screens call the entities and fields: proposals that the owner corrects here.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReportLabels? Labels { get; set; }

    public List<ReportTable> Tables { get; set; } = [];

    public ReportSpace Space { get; set; } = new();

    public List<string> Grants { get; set; } = [];

    public List<string> Risks { get; set; } = [];

    public List<string> Problems { get; set; } = [];

    public ReportTable? Table(string name) => Tables.Find(t => t.Table == name);

    /// <summary>The entities whose tables are all imported: the ones something is made for.</summary>
    public IEnumerable<ReportEntity> Usable() => Entities.Where(e => e.AllTables().All(t => Table(t)?.Decision == "import"));

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, NewLine = "\n" };

    public string ToJson() => JsonSerializer.Serialize(this, Options) + "\n";

    public static ImportReport Parse(string json, string file)
    {
        ImportReport? report;
        try
        {
            report = JsonSerializer.Deserialize<ImportReport>(json, Options);
        }
        catch (JsonException exception)
        {
            throw new ImportException($"{file} is not a valid report (line {exception.LineNumber + 1}): correct it or move it away", exception);
        }

        return report is { FormatVersion: CurrentFormat } ? report : throw new ImportException($"{file} has another format version than this tool writes");
    }
}

internal sealed class ReportQuestion
{
    public string Id { get; set; } = "";

    public string Question { get; set; } = "";

    /// <summary><c>safe</c>, <c>breaks</c> or null.</summary>
    public string? Answer { get; set; }

    /// <summary>Why the tool gave the answer itself (known of the framework of the other application); null for an answer of the owner.</summary>
    public string? Why { get; set; }
}

internal sealed class ReportEntity
{
    public string Name { get; set; } = "";

    public string Plural { get; set; } = "";

    /// <summary>The table that holds the identifier: the entity's own table, or the top of a record over several tables.</summary>
    public string Root { get; set; } = "";

    /// <summary>The tables every record has a row in, from the root down.</summary>
    public List<string> RequiredParts { get; set; } = [];

    public List<ReportPart> OptionalParts { get; set; } = [];

    /// <summary>A read-only entity over the root alone: writing is never switched on for it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RootOnly { get; set; }

    public ReportWriting Writing { get; set; } = new();

    public bool Delete { get; set; }

    public string? DisplayField { get; set; }

    /// <summary>The owner's columns of the list after the one that names the record: property names and <c>createdAt</c>, in their order; absent, they are chosen.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Columns { get; set; }

    /// <summary>The owner's texts that <c>q</c> searches besides what names the record: property names; absent, the texts of the list that are a code or a number by their name or unique alone; never one with a list of values.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? SearchBy { get; set; }

    /// <summary>The properties the list can be sorted by besides the order of the key (<c>id</c>), and <c>createdAt</c> and <c>updatedAt</c>: the owner's to change.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? SortBy { get; set; }

    /// <summary>The properties the list can be filtered by besides <c>id</c>: the owner's to change.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? FilterBy { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; set; }

    public IEnumerable<string> AllTables()
    {
        yield return Root;
        foreach (var part in RequiredParts)
        {
            yield return part;
        }

        foreach (var part in OptionalParts)
        {
            yield return part.Table;
        }
    }
}

internal sealed class ReportLabels
{
    /// <summary><c>en</c> or <c>other</c>: the language of the names, which says whether a plural is proposed. The owner's to change.</summary>
    public string Language { get; set; } = ImportLabels.English;

    /// <summary>By the entity's name: what one record and several of them are called.</summary>
    public SortedDictionary<string, ReportEntityLabel> Entities { get; set; } = new(System.StringComparer.Ordinal);

    /// <summary>By <c>table.column</c>: what the field is called.</summary>
    public SortedDictionary<string, string> Fields { get; set; } = new(System.StringComparer.Ordinal);

    /// <summary>Eolent's own note of what the names file or the database said, as proposed last; null where nothing did.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReportGiven? Given { get; set; }
}

/// <summary>The proposals that did not come from the words of the names, by the keys of <see cref="ReportLabels"/>.</summary>
internal sealed class ReportGiven
{
    public SortedDictionary<string, ReportEntityLabel> Entities { get; set; } = new(System.StringComparer.Ordinal);

    public SortedDictionary<string, string> Fields { get; set; } = new(System.StringComparer.Ordinal);
}

internal sealed class ReportEntityLabel
{
    public string One { get; set; } = "";

    public string Many { get; set; } = "";
}

internal sealed class ReportPart
{
    public string Table { get; set; } = "";

    /// <summary>The property of the root whose value chooses the part.</summary>
    public string? ChosenBy { get; set; }

    public string? Value { get; set; }
}

internal sealed class ReportWriting
{
    public bool Enabled { get; set; }

    /// <summary><c>yes</c>, <c>no</c>, <c>unknown</c> or null.</summary>
    public string? OtherApplicationKeepsOtherDataUpToDate { get; set; }

    /// <summary><c>yes</c>, <c>no</c> or null.</summary>
    public string? OtherApplicationStoppedWriting { get; set; }
}

internal sealed class ReportTable
{
    public string Table { get; set; } = "";

    /// <summary><c>import</c> or <c>skip</c>.</summary>
    public string Decision { get; set; } = "import";

    public string? Reason { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Comment { get; set; }

    public long Rows { get; set; }

    public bool RowsExact { get; set; }

    public long Bytes { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReportKey? Key { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReportAdoption? Adoption { get; set; }

    /// <summary>For a root: its rows that have no row in any part, so no entity but the one over the root shows them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RowsWithoutPart { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Triggers { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Checks { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<List<string>>? Unique { get; set; }

    /// <summary>The columns that lead an index.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Indexed { get; set; }

    public List<ReportColumn> Columns { get; set; } = [];
}

internal sealed class ReportKey
{
    public string Column { get; set; } = "";

    public string Type { get; set; } = "";

    public string DatabaseType { get; set; } = "";

    public bool Generated { get; set; }

    /// <summary>The database gives the key by a default (a sequence, a function), not as an identity column.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FromDefault { get; set; }

    /// <summary>Whether people use the key as a number; asked where the key is a whole number and no field names a record.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReportShownKey? Shown { get; set; }
}

internal sealed class ReportShownKey
{
    /// <summary><c>yes</c>, <c>no</c> or null: without an answer the key stays on the server.</summary>
    public string? Answer { get; set; }

    /// <summary>The name of the read-only property that shows the key after yes.</summary>
    public string Property { get; set; } = "number";
}

internal sealed class ReportAdoption
{
    /// <summary><c>add</c> (the script adds the column), <c>key</c> (the primary key is a UUID), <c>present</c> (the table has it already) or <c>none</c> (a part: it shares the root's key).</summary>
    public string Identifier { get; set; } = "add";

    /// <summary><c>xmin</c>, <c>add</c> (a column <c>eolent_version</c>), <c>reuse:&lt;column&gt;</c> or <c>absent</c> (the owner declines: no <c>ETag</c>).</summary>
    public string Version { get; set; } = "xmin";
}

internal sealed class ReportColumn
{
    public string Column { get; set; } = "";

    public string DatabaseType { get; set; } = "";

    public bool Nullable { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Default { get; set; }

    /// <summary><c>field</c>, <c>readOnly</c>, <c>reference</c>, <c>key</c>, <c>version</c>, <c>secret</c> or <c>skip</c>.</summary>
    public string Use { get; set; } = "field";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Property { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Type { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Length { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Precision { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Scale { get; set; }

    /// <summary>A time without a zone: read in the zone the deployment configures (UTC by default).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Zone { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReportReference? References { get; set; }

    /// <summary>A reference that no foreign key holds: proposed from the name, or written by the owner. It holds only when the owner answers <c>yes</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReportDeclaredReference? DeclaredReference { get; set; }

    /// <summary>The name has an abbreviation the owner should confirm.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ConfirmName { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ReportCode>? Codes { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReportTimestamp? Timestamp { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReportRequired? Required { get; set; }
}

internal sealed class ReportReference
{
    public string Table { get; set; } = "";

    /// <summary>Set when another module imported the table: the manifest then declares a dependency on it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Module { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Entity { get; set; }

    /// <summary>True when a foreign key that the database enforces holds it; without that the generated property is optional.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Enforced { get; set; }
}

internal sealed class ReportDeclaredReference
{
    /// <summary>The table whose primary key the column holds.</summary>
    public string Table { get; set; } = "";

    /// <summary><c>yes</c>, <c>no</c> or null.</summary>
    public string? Answer { get; set; }

    /// <summary>The rows whose value names no row of the table, when they were counted.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RowsWithoutTarget { get; set; }
}

internal sealed class ReportCode
{
    public string Value { get; set; } = "";

    /// <summary>The name the API shows and accepts; null until the owner gives one (a value without a name is shown as stored).</summary>
    public string? Name { get; set; }
}

internal sealed class ReportTimestamp
{
    /// <summary><c>createdAt</c> or <c>updatedAt</c>.</summary>
    public string As { get; set; } = "";

    public bool? Confirmed { get; set; }
}

/// <summary>Where the value of a column comes from when Eolent creates a row: required without a database default, so writing needs an answer.</summary>
internal sealed class ReportRequired
{
    /// <summary><c>request</c>, <c>fixed</c> (with <see cref="Value"/>), <c>timeOfCreate</c>, <c>timeOfChange</c> or null.</summary>
    public string? Answer { get; set; }

    public string? Value { get; set; }

    /// <summary>False for a column with a default that the other application may still set on every save.</summary>
    public bool Needed { get; set; } = true;
}

internal sealed class ReportSpace
{
    public string Note { get; set; } = "";

    public long ExtraBytes { get; set; }

    public List<ReportSpaceTable> Tables { get; set; } = [];
}

internal sealed class ReportSpaceTable
{
    public string Table { get; set; } = "";

    public long Rows { get; set; }

    public long Bytes { get; set; }

    public long ExtraBytes { get; set; }
}

/// <summary>A description the owner (or an agent) writes: names of entities and fields, the meaning of codes, and which tables are parts chosen by a value.</summary>
internal sealed class ImportDescription
{
    public Dictionary<string, TableDescription> Tables { get; set; } = [];
}

internal sealed class TableDescription
{
    public string? Entity { get; set; }

    public string? Plural { get; set; }

    /// <summary>What the screens call one record, in any language: "Itens de venda".</summary>
    public string? Label { get; set; }

    public string? PluralLabel { get; set; }

    public PartDescription? PartOf { get; set; }

    public Dictionary<string, ColumnDescription> Columns { get; set; } = [];
}

internal sealed class PartDescription
{
    public string? ChosenBy { get; set; }

    public string? Value { get; set; }
}

internal sealed class ColumnDescription
{
    public string? Property { get; set; }

    public string? Label { get; set; }

    public Dictionary<string, string> Codes { get; set; } = [];
}
