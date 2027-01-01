using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Lines;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Eolent.Kernel.AspNetCore;

/// <summary>
/// Reads the body of a create, an update or a preview of a record with lines (spec/lines.md section 3) so that one answer names all that is wrong: a value of the wrong type is an item
/// of its record or of its line, and the reading goes on with the rest.
/// </summary>
public static class RecordLineRequests
{
    private static readonly JsonSerializerOptions WebDefaults = new(JsonSerializerDefaults.Web);

    /// <summary>The record's own properties of the body. A property that cannot be read as its type is <c>Eolent.Validation.Invalid</c>, added to <paramref name="errors"/>, and left empty.</summary>
    /// <exception cref="EolentValidationException"><c>Eolent.Validation.Malformed</c> when the body is not an object.</exception>
    public static TRecord ReadRecord<TRecord>(this HttpRequest request, JsonElement body, ICollection<ValidationItem> errors)
        where TRecord : class
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(errors);
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }

        var options = Options(request);
        var rest = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in body.EnumerateObject())
        {
            if (!string.Equals(property.Name, "lines", StringComparison.OrdinalIgnoreCase))
            {
                rest[property.Name] = property.Value;
            }
        }

        // One property at a time finds every wrong one; what is left is read whole.
        foreach (var (name, value) in new Dictionary<string, JsonElement>(rest, StringComparer.OrdinalIgnoreCase))
        {
            if (Read<TRecord>(new Dictionary<string, JsonElement> { [name] = value }, options) is null)
            {
                errors.Add(ValidationItem.Invalid("/" + name));
                rest.Remove(name);
            }
        }

        return Read<TRecord>(rest, options) ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
    }

    /// <summary>
    /// The lines of the body, one entry for each element of the array, null for an element that cannot be read (its item is in <paramref name="errors"/>). Returns null when the body has no
    /// <c>lines</c>, and also when <c>lines</c> is not an array, which adds <c>Invalid</c> at <c>/lines</c>. A JSON <c>null</c> is refused the same way unless <paramref name="nullIsNone"/>
    /// (a create and a preview), so that a client that writes <c>null</c> by mistake removes nothing.
    /// </summary>
    /// <exception cref="EolentValidationException"><c>Eolent.Validation.OutOfRange</c> at <c>/lines</c> for more lines than the limit.</exception>
    public static IReadOnlyList<TLine?>? ReadLines<TLine>(this HttpRequest request, JsonElement body, LineLimit limit, bool nullIsNone, ICollection<ValidationItem> errors)
        where TLine : class
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(limit);
        ArgumentNullException.ThrowIfNull(errors);
        // The name is matched whatever its letter case, as ReadRecord leaves it out: lines that were sent are never dropped.
        JsonElement? found = body.ValueKind == JsonValueKind.Object
            ? body.EnumerateObject().Where(static p => string.Equals(p.Name, "lines", StringComparison.OrdinalIgnoreCase)).Select(static p => (JsonElement?)p.Value).LastOrDefault()
            : null;
        if (found is not { } lines || (nullIsNone && lines.ValueKind == JsonValueKind.Null))
        {
            return null;
        }

        if (lines.ValueKind != JsonValueKind.Array)
        {
            errors.Add(ValidationItem.Invalid("/lines"));
            return null;
        }

        limit.Check(lines.GetArrayLength());
        var options = Options(request);
        var read = new List<TLine?>(lines.GetArrayLength());
        foreach (var element in lines.EnumerateArray())
        {
            var index = read.Count;
            if (element.ValueKind != JsonValueKind.Object)
            {
                errors.Add(ValidationItem.Invalid(RecordLines.PointerOf(index)));
                read.Add(null);
                continue;
            }

            TLine? line = null;
            var wrong = false;
            foreach (var property in element.EnumerateObject())
            {
                if (Read<TLine>(new Dictionary<string, JsonElement> { [property.Name] = property.Value }, options) is null)
                {
                    errors.Add(ValidationItem.Invalid(RecordLines.PointerOf(index, property.Name)));
                    wrong = true;
                }
            }

            if (!wrong)
            {
                line = element.Deserialize<TLine>(options);
            }

            read.Add(line);
        }

        return read;
    }

    private static T? Read<T>(Dictionary<string, JsonElement> properties, JsonSerializerOptions options)
        where T : class
    {
        try
        {
            return JsonSerializer.SerializeToElement(properties).Deserialize<T>(options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonSerializerOptions Options(HttpRequest request)
        => request.HttpContext.RequestServices?.GetService<IOptions<JsonOptions>>()?.Value.SerializerOptions ?? WebDefaults;
}
