using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;

namespace Eolent.Kernel.Lines;

/// <summary>How many lines one record may have (spec/lines.md section 9). The kernel registers the default; a host changes it with <c>AddEolentLineLimit</c>.</summary>
public sealed class LineLimit
{
    /// <summary>The limit of a deployment that sets none.</summary>
    public const int Default = 500;

    /// <summary>The highest limit an operator may set.</summary>
    public const int Highest = 2000;

    /// <summary>Creates the limit.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The limit is not 1 to <see cref="Highest"/>.</exception>
    public LineLimit(int maxPerRecord = Default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPerRecord, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxPerRecord, Highest);
        MaxPerRecord = maxPerRecord;
    }

    /// <summary>The most lines of one record.</summary>
    public int MaxPerRecord { get; }

    /// <summary>Refuses a request with more lines than the limit, before anything else is done with them.</summary>
    /// <exception cref="EolentValidationException"><c>Eolent.Validation.OutOfRange</c> at <c>/lines</c>.</exception>
    public void Check(int count)
    {
        if (count > MaxPerRecord)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.OutOfRange", "/lines", null, new Dictionary<string, object?> { ["max"] = MaxPerRecord })]);
        }
    }
}

/// <summary>A line of the request with the line of the record that it names; <see cref="Line"/> is null for a new line.</summary>
public sealed record SentLine<TLine, TInput>(int Index, TInput Input, TLine? Line)
    where TLine : class, IRecordLine
    where TInput : class;

/// <summary>What a request's set of lines does to the lines of a record.</summary>
public sealed record LineSet<TLine, TInput>(IReadOnlyList<SentLine<TLine, TInput>> Sent, IReadOnlyList<TLine> Removed)
    where TLine : class, IRecordLine
    where TInput : class;

/// <summary>
/// The rules of the set of lines that a create or an update carries (spec/lines.md section 3). Every violation is added to the list of the request, which names all of them in one answer.
/// </summary>
public static class RecordLines
{
    /// <summary>The JSON Pointer of a line of the request, or of a property of it (<c>/lines/3/quantity</c>).</summary>
    public static string PointerOf(int index, string? property = null)
        => string.Create(CultureInfo.InvariantCulture, $"/lines/{index}") + (property is null ? "" : "/" + property);

    /// <summary>
    /// Matches the lines of a request with the lines the record has (none for a create). A line with an id is that line, one without is new, and a line of the record that no line of the
    /// request names is removed. A null entry is a line that could not be read and already has its item. Adds <c>UnknownValue</c> for an id that is not a line of the record and <c>Duplicate</c> for each
    /// line of an id that two lines have. A line with such an error is not in the result.
    /// </summary>
    public static LineSet<TLine, TInput> Match<TLine, TInput>(IReadOnlyList<TLine> existing, IReadOnlyList<TInput?> sent, Func<TInput, string?> id, ICollection<ValidationItem> errors)
        where TLine : class, IRecordLine
        where TInput : class
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(sent);
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(errors);
        var own = existing.ToDictionary(static l => l.Id);
        var named = sent.Select(line => line is null ? null : id(line)).ToList();
        var repeated = named.OfType<string>().GroupBy(static v => v, StringComparer.OrdinalIgnoreCase).Where(static g => g.Count() > 1).Select(static g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matched = new List<SentLine<TLine, TInput>>(sent.Count);
        var kept = new HashSet<Guid>();
        for (var index = 0; index < sent.Count; index++)
        {
            if (sent[index] is not { } input)
            {
                continue;
            }

            if (named[index] is not { } text)
            {
                matched.Add(new(index, input, null));
            }
            else if (repeated.Contains(text))
            {
                errors.Add(new ValidationItem("Eolent.Validation.Duplicate", PointerOf(index, "id")));
            }
            else if (Guid.TryParse(text, out var key) && own.TryGetValue(key, out var line) && kept.Add(key))
            {
                matched.Add(new(index, input, line));
            }
            else
            {
                errors.Add(new ValidationItem("Eolent.Validation.UnknownValue", PointerOf(index, "id")));
            }
        }

        // A line whose id is in two lines of the request is neither kept nor removed: the request is refused.
        return new(matched, [.. existing.Where(l => !kept.Contains(l.Id))]);
    }

    /// <summary>
    /// A value that is unique among the lines of a record, judged on the set of the request, which is the set as it will be after the save: adds one item for each of the lines that would
    /// end with the same value. A line without the value (null) is not compared. Do not add a unique index for such a rule: a database judges every row as it is written, and would refuse a
    /// swap of two values that the rule allows. The version of the record keeps two requests from writing its lines at once.
    /// </summary>
    public static void Unique<TInput>(IReadOnlyList<TInput?> sent, Func<TInput, string?> value, string property, ICollection<ValidationItem> errors, string code = "Eolent.Validation.Duplicate")
        where TInput : class
    {
        ArgumentNullException.ThrowIfNull(sent);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(errors);
        foreach (var group in sent.Select((line, index) => (Value: line is null ? null : value(line), index)).Where(static l => l.Value is not null).GroupBy(static l => l.Value!, StringComparer.Ordinal).Where(static g => g.Count() > 1))
        {
            foreach (var (_, index) in group)
            {
                errors.Add(new ValidationItem(code, PointerOf(index, property)));
            }
        }
    }
}
