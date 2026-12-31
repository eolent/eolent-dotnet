using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using LateApexEarlySpeed.Json.Schema;

namespace Eolent.Kernel.Load;

/// <summary>The mapping file of an application (spec/load.md section 3): JSON that may hold comments, valid against the hub's schema.</summary>
public sealed class LoadMapping
{
    private static readonly Lazy<JsonValidator> Validator = new(static () =>
    {
        using var stream = typeof(LoadMapping).Assembly.GetManifestResourceStream("Eolent.Kernel.Load.load-mapping.schema.json")!;
        using var reader = new StreamReader(stream);
        return new JsonValidator(reader.ReadToEnd());
    });

    /// <summary>The short name of the old system, the first part of every legacy identifier.</summary>
    public required string Source { get; init; }

    /// <summary>The IANA zone of old moments that carry none.</summary>
    public required string TimeZone { get; init; }

    internal IReadOnlyList<string> SecretColumns { get; init; } = [];

    internal IReadOnlyList<MappingEntry> Entities { get; init; } = [];

    internal MappingUsers? Users { get; init; }

    internal IReadOnlyList<MappingSeries> Series { get; init; } = [];

    // Parts that a run would have to act on and this version does not.

    internal JsonElement? Files { get; init; }

    internal IReadOnlyList<MappingHistory> History { get; init; } = [];

    internal IReadOnlyList<MappingMerge> Merge { get; init; } = [];

    internal IReadOnlyList<MappingCheck> Checks { get; init; } = [];

    // The SHA-256 of the text of the mapping.
    internal string Fingerprint { get; init; } = string.Empty;

    /// <summary>Reads a mapping and checks it against the schema.</summary>
    /// <exception cref="LoadRefusedException">The text is not a mapping.</exception>
    public static LoadMapping Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
            root = document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new LoadRefusedException([$"the mapping is not JSON (line {exception.LineNumber + 1})"]);
        }

        var result = Validator.Value.Validate(JsonSerializer.Serialize(root));
        if (!result.IsValid)
        {
            throw new LoadRefusedException([.. result.ValidationErrors.Select(static e => $"mapping {e.InstanceLocation}: {e.ErrorMessage}").Distinct(StringComparer.Ordinal)]);
        }

        T Read<T>(string name, T otherwise) => root.TryGetProperty(name, out var value) ? value.Deserialize<T>(JsonSerializerOptions.Web)! : otherwise;
        JsonElement? Part(string name) => root.TryGetProperty(name, out var value) ? value : null;
        return new LoadMapping
        {
            Source = root.GetProperty("source").GetString()!,
            TimeZone = root.GetProperty("timeZone").GetString()!,
            SecretColumns = Read<List<string>>("secretColumns", []),
            Entities = Read<List<MappingEntry>>("entities", []),
            Users = Read<MappingUsers?>("users", null),
            Files = Part("files"),
            History = Read<List<MappingHistory>>("history", []),
            Series = Read<List<MappingSeries>>("series", []),
            Merge = Read<List<MappingMerge>>("merge", []),
            Checks = Read<List<MappingCheck>>("checks", []),
            Fingerprint = LegacyIds.Sha256(json),
        };
    }
}

internal sealed class MappingEntry
{
    public string Target { get; init; } = string.Empty;

    public string From { get; init; } = string.Empty;

    public string? Alias { get; init; }

    public IReadOnlyList<string> Key { get; init; } = [];

    public IReadOnlyList<MappingJoin> Join { get; init; } = [];

    public string? Query { get; init; }

    public IReadOnlyList<MappingCondition> Where { get; init; } = [];

    public IReadOnlyDictionary<string, MappingRule> Fields { get; init; } = new Dictionary<string, MappingRule>(StringComparer.Ordinal);

    public IReadOnlyList<string> Later { get; init; } = [];

    // The name in legacy identifiers.
    public string Name => Alias ?? From;
}

internal sealed record MappingUsers(string From, string Key, string? SignInName, string Email, string? Active);

internal sealed record MappingMerge(string Entity, IReadOnlyList<MappingMergeBy> By);

internal sealed record MappingMergeBy(string Field, string? Compare);

internal sealed class MappingCheck
{
    public string Id { get; init; } = string.Empty;

    public string Kind { get; init; } = string.Empty;

    public string Table { get; init; } = string.Empty;

    public IReadOnlyList<string> Columns { get; init; } = [];

    public string? By { get; init; }

    public MappingCondition? Only { get; init; }

    public IReadOnlyDictionary<string, JsonElement>? Map { get; init; }

    public MappingCheckTarget Target { get; init; } = new(string.Empty, null, null);

    /// <summary>A total measured earlier. It is information: the report shows it and no check judges it (spec/load.md section 12.2).</summary>
    public string? Expected { get; init; }
}

internal sealed record MappingCheckTarget(string Entity, string? Field, string? By);

internal sealed record MappingSeries(string Shape, IReadOnlyList<MappingSeriesField> Fields);

internal sealed record MappingSeriesField(string Entity, string Field);

internal sealed record MappingJoin(string Table, string Column, [property: JsonPropertyName("equals")] string Of);

internal sealed class MappingCondition
{
    public string Column { get; init; } = string.Empty;

    [JsonPropertyName("equals")]
    public JsonElement? EqualTo { get; init; }

    public IReadOnlyList<JsonElement>? In { get; init; }

    public bool? Empty { get; init; }
}

internal sealed class MappingRule
{
    public string? Column { get; init; }

    public IReadOnlyList<string>? Columns { get; init; }

    public JsonElement? Value { get; init; }

    public IReadOnlyList<string>? Sum { get; init; }

    public IReadOnlyList<string>? Join { get; init; }

    public string? Separator { get; init; }

    public IReadOnlyList<string>? First { get; init; }

    public string? Ref { get; init; }

    public string? Table { get; init; }

    public string? User { get; init; }

    public IReadOnlyDictionary<string, JsonElement>? Map { get; init; }

    public JsonElement? Else { get; init; }

    public string? Transform { get; init; }

    public JsonElement? Default { get; init; }

    public bool? Round { get; init; }

    public bool KeepEmpty { get; init; }
}
