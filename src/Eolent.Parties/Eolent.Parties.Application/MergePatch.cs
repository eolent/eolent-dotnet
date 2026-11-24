using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Eolent.Kernel.Errors;

namespace Eolent.Parties.Application;

/// <summary>
/// A JSON Merge Patch of text properties (RFC 7396): a property that is absent is left alone, <c>null</c> clears it, text sets it. A value of another type is a validation error naming the property.
/// </summary>
public sealed class MergePatch
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.Ordinal);
    private readonly List<ValidationItem> _problems = [];

    private MergePatch()
    {
    }

    /// <summary>The problems found while reading the patch.</summary>
    public IReadOnlyList<ValidationItem> Problems => _problems;

    /// <summary>Reads the properties in <paramref name="names"/> from a JSON object; <paramref name="booleans"/> are read as <c>true</c> or <c>false</c> (kept as text).</summary>
    public static MergePatch Read(JsonElement body, IReadOnlyCollection<string> names, IReadOnlyCollection<string>? booleans = null)
    {
        ArgumentNullException.ThrowIfNull(names);
        var patch = new MergePatch();
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }

        foreach (var name in names)
        {
            if (!body.TryGetProperty(name, out var value))
            {
                continue;
            }

            var isBoolean = booleans is not null && booleans.Contains(name);
            switch (value.ValueKind)
            {
                case JsonValueKind.Null when !isBoolean:
                    patch._values[name] = null;
                    break;
                case JsonValueKind.String when !isBoolean:
                    patch._values[name] = value.GetString();
                    break;
                case JsonValueKind.True or JsonValueKind.False when isBoolean:
                    patch._values[name] = value.GetBoolean() ? "true" : "false";
                    break;
                default:
                    patch._problems.Add(ValidationItem.Invalid(name));
                    break;
            }
        }

        return patch;
    }

    /// <summary>Whether the patch names the property.</summary>
    public bool Has(string name) => _values.ContainsKey(name);

    /// <summary>The new value of a property that the patch names (null clears it).</summary>
    public string? Get(string name) => _values.GetValueOrDefault(name);

    /// <summary>Applies the property to <paramref name="current"/> when the patch names it.</summary>
    public string? Apply(string name, string? current) => _values.TryGetValue(name, out var value) ? value : current;

    /// <summary>Throws when a value had the wrong type.</summary>
    public void ThrowIfInvalid()
    {
        if (_problems.Count > 0)
        {
            throw new EolentValidationException(_problems);
        }
    }
}
