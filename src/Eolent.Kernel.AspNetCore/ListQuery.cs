using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.AspNetCore;

/// <summary>The type of a filterable property; values are parsed and checked before a module sees them.</summary>
public enum ListFilterType
{
    /// <summary>Compared as text.</summary>
    Text,

    /// <summary>A UUID.</summary>
    Uuid,

    /// <summary>An RFC 3339 timestamp.</summary>
    Timestamp,

    /// <summary><c>true</c> or <c>false</c>.</summary>
    Boolean,

    /// <summary>A whole number of 32 bits.</summary>
    WholeNumber,

    /// <summary>A whole number of 64 bits.</summary>
    LargeWholeNumber,

    /// <summary>A decimal number with a point.</summary>
    Number,

    /// <summary>A date, <c>yyyy-MM-dd</c>.</summary>
    Date,
}

/// <summary>A property a list operation can filter by (spec/api-conventions.md section 5).</summary>
/// <param name="Name">The property name as it appears inside <c>filter[...]</c>; a dotted path names a nested property.</param>
/// <param name="Type">How values are parsed.</param>
/// <param name="Range">Whether <c>[gte]</c>, <c>[gt]</c>, <c>[lte]</c> and <c>[lt]</c> are allowed.</param>
public sealed record ListFilterSpec(string Name, ListFilterType Type = ListFilterType.Text, bool Range = false);

/// <summary>What a list operation declares: the filterable and sortable properties, the default order, and whether <c>q</c> is accepted.</summary>
public sealed class ListQuerySpec
{
    /// <summary>The filterable properties (<c>x-eolent-filterable</c>).</summary>
    public IReadOnlyList<ListFilterSpec> Filterable { get; init; } = [];

    /// <summary>The sortable properties (<c>x-eolent-sortable</c>).</summary>
    public IReadOnlyList<string> Sortable { get; init; } = [];

    /// <summary>The sort used when the request names none: a property of <see cref="Sortable"/>.</summary>
    public required ListSort DefaultSort { get; init; }

    /// <summary>Whether <c>q</c> is accepted (<c>x-eolent-searchable</c>).</summary>
    public bool Searchable { get; init; }
}

/// <summary>One sort key.</summary>
/// <param name="Property">The property.</param>
/// <param name="Descending">True for a leading <c>-</c>.</param>
public sealed record ListSort(string Property, bool Descending);

/// <summary>A range bound of a filter.</summary>
/// <param name="Property">The property.</param>
/// <param name="Operator"><c>gte</c>, <c>gt</c>, <c>lte</c> or <c>lt</c>.</param>
/// <param name="Value">The parsed bound.</param>
public sealed record ListRange(string Property, string Operator, object Value);

/// <summary>A parsed and checked list request.</summary>
public sealed class ListRequest
{
    /// <summary>The page size, 1 to 200.</summary>
    public int Limit { get; init; } = ListQueryParser.DefaultLimit;

    /// <summary>The cursor of the previous page, still protected; decode it with <see cref="ListCursorCodec"/>.</summary>
    public string? Cursor { get; init; }

    /// <summary>The sort keys, never empty.</summary>
    public IReadOnlyList<ListSort> Sort { get; init; } = [];

    /// <summary>The equality filters: the property and the values it may have (any of).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<object>> Equal { get; init; } = new Dictionary<string, IReadOnlyList<object>>();

    /// <summary>The range filters.</summary>
    public IReadOnlyList<ListRange> Ranges { get; init; } = [];

    /// <summary>The free-text search, when the operation declares it.</summary>
    public string? Search { get; init; }

    /// <summary>Whether the response includes <c>totalCount</c>.</summary>
    public bool IncludeTotal { get; init; }

    /// <summary>The texts of an equality filter, or null when the request has none.</summary>
    public IReadOnlyCollection<string>? TextsOf(string name)
        => Equal.TryGetValue(name, out var values) ? [.. values.Cast<string>()] : null;

    /// <summary>The values and bounds of a filter of a number, a date, an instant or a yes-or-no property, or null when the request has none.</summary>
    public ValueFilter<T>? ValuesOf<T>(string name)
        where T : struct
    {
        IReadOnlyCollection<T>? any = Equal.TryGetValue(name, out var values) ? [.. values.Cast<T>()] : null;
        var ranges = Ranges.Where(r => r.Property == name).ToList();
        T? Bound(string op) => ranges.LastOrDefault(r => r.Operator == op) is { } range ? (T)range.Value : null;
        return any is null && ranges.Count == 0 ? null : new ValueFilter<T>(any, Bound("gte"), Bound("gt"), Bound("lte"), Bound("lt"));
    }

    /// <summary>What a cursor is bound to: the order, the filters and the search. A cursor issued for one of these is not accepted under another.</summary>
    public string CursorScope
        => string.Join('|', [
            string.Join(',', Sort.Select(static s => (s.Descending ? "-" : string.Empty) + s.Property)),
            string.Join('&', Equal.OrderBy(static p => p.Key, StringComparer.Ordinal).Select(static p => p.Key + "=" + string.Join(',', p.Value.Select(static v => Convert.ToString(v, CultureInfo.InvariantCulture))))),
            string.Join('&', Ranges.OrderBy(static r => r.Property, StringComparer.Ordinal).ThenBy(static r => r.Operator, StringComparer.Ordinal).Select(static r => r.Property + "[" + r.Operator + "]=" + Convert.ToString(r.Value, CultureInfo.InvariantCulture))),
            Search ?? string.Empty,
        ]);
}

/// <summary>Parses <c>limit</c>, <c>cursor</c>, <c>sort</c>, <c>includeTotal</c>, <c>q</c> and <c>filter[...]</c> (spec/api-conventions.md section 5).</summary>
public static class ListQueryParser
{
    /// <summary>The page size when the request names none.</summary>
    public const int DefaultLimit = 50;

    /// <summary>The largest page size.</summary>
    public const int MaxLimit = 200;

    private const int MaxSortKeys = 4;
    private const int MaxFilterValues = 100;
    private const int MaxValueLength = 200;
    // A cursor holds a position of up to 500 characters of text; written as JSON, encrypted and in base64 that is under this.
    private const int MaxCursorLength = 6000;
    private static readonly string[] RangeOperators = ["gte", "gt", "lte", "lt"];

    /// <summary>Parses the query string of <paramref name="request"/> against <paramref name="spec"/>.</summary>
    /// <exception cref="EolentValidationException"><c>400 Eolent.Validation</c> with an item for each parameter that is not valid: a property that is not declared, a value of the wrong type, a limit out of range.</exception>
    public static ListRequest Parse(HttpRequest request, ListQuerySpec spec)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(spec);
        var problems = new List<ValidationItem>();
        var query = request.Query;

        var limit = DefaultLimit;
        if (query.TryGetValue("limit", out var limitValues))
        {
            var limitText = limitValues.ToString();
            if (!int.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture, out limit))
            {
                // A number too large for an int is out of range as well; text is not a valid value.
                problems.Add(limitText.Length > 0 && limitText.All(char.IsAsciiDigit) ? new ValidationItem("Eolent.Validation.OutOfRange", null, "limit") : ValidationItem.InvalidParameter("limit"));
                limit = DefaultLimit;
            }
            else if (limit is < 1 or > MaxLimit)
            {
                problems.Add(new ValidationItem("Eolent.Validation.OutOfRange", null, "limit"));
                limit = DefaultLimit;
            }
        }

        var includeTotal = false;
        if (query.TryGetValue("includeTotal", out var totalText) && !bool.TryParse(totalText.ToString(), out includeTotal))
        {
            problems.Add(ValidationItem.InvalidParameter("includeTotal"));
        }

        var cursor = query.TryGetValue("cursor", out var cursorText) && cursorText.ToString() is { Length: > 0 } c ? c : null;
        if (cursor is { Length: > MaxCursorLength })
        {
            problems.Add(ValidationItem.InvalidParameter("cursor"));
            cursor = null;
        }

        string? search = null;
        if (query.TryGetValue("q", out var searchText))
        {
            if (spec.Searchable && searchText.ToString().Length is > 0 and <= MaxValueLength)
            {
                search = searchText.ToString();
            }
            else
            {
                problems.Add(ValidationItem.InvalidParameter("q"));
            }
        }

        var sort = ParseSort(query, spec, problems);
        var equal = new Dictionary<string, IReadOnlyList<object>>(StringComparer.Ordinal);
        var ranges = new List<ListRange>();
        foreach (var (key, values) in query)
        {
            if (!key.StartsWith("filter[", StringComparison.Ordinal))
            {
                continue;
            }

            ParseFilter(key, values.ToString(), spec, equal, ranges, problems);
        }

        if (problems.Count > 0)
        {
            throw new EolentValidationException(problems);
        }

        return new ListRequest { Limit = limit, Cursor = cursor, Sort = sort, Equal = equal, Ranges = ranges, Search = search, IncludeTotal = includeTotal };
    }

    private static List<ListSort> ParseSort(IQueryCollection query, ListQuerySpec spec, List<ValidationItem> problems)
    {
        if (!query.TryGetValue("sort", out var text) || text.ToString().Length == 0)
        {
            return [spec.DefaultSort];
        }

        var sort = new List<ListSort>();
        foreach (var part in text.ToString().Split(','))
        {
            var descending = part.StartsWith('-');
            var name = descending ? part[1..] : part;
            if (!spec.Sortable.Contains(name, StringComparer.Ordinal))
            {
                // A property the operation does not declare as sortable: refused, never ignored (spec/api-conventions.md section 5).
                problems.Add(new ValidationItem("Eolent.Validation.UnknownValue", null, "sort"));
                return [spec.DefaultSort];
            }

            if (sort.Any(s => s.Property == name) || sort.Count >= MaxSortKeys)
            {
                problems.Add(ValidationItem.InvalidParameter("sort"));
                return [spec.DefaultSort];
            }

            sort.Add(new ListSort(name, descending));
        }

        return sort;
    }

    private static void ParseFilter(string key, string value, ListQuerySpec spec, Dictionary<string, IReadOnlyList<object>> equal, List<ListRange> ranges, List<ValidationItem> problems)
    {
        // filter[name] or filter[name][op]
        var close = key.IndexOf(']', StringComparison.Ordinal);
        var name = close > 7 ? key[7..close] : string.Empty;
        var rest = close > 0 ? key[(close + 1)..] : "?";
        var op = rest.Length == 0 ? null : rest.StartsWith('[') && rest.EndsWith(']') ? rest[1..^1] : "?";
        var filter = spec.Filterable.FirstOrDefault(f => f.Name == name);
        // A timestamp is filtered by range only: an instant is never equal to a typed value in a useful way, and a filter must never be accepted and then do nothing.
        var unsupported = filter is null || (op is not null && (!filter.Range || !RangeOperators.Contains(op, StringComparer.Ordinal))) || (op is null && filter.Type == ListFilterType.Timestamp);
        if (filter is null || unsupported)
        {
            // A filter on a property or with an operator the operation does not declare: refused, never ignored.
            problems.Add(new ValidationItem("Eolent.Validation.UnknownValue", null, key));
            return;
        }

        if (op is null && equal.ContainsKey(name))
        {
            problems.Add(ValidationItem.InvalidParameter(key));
            return;
        }

        var values = op is null ? value.Split(',') : [value];
        if (values.Length > MaxFilterValues || values.Any(static v => v.Length is 0 or > MaxValueLength) || values.Select(v => Parse(filter.Type, v)).ToList() is not { } parsed || parsed.Any(static v => v is null))
        {
            problems.Add(ValidationItem.InvalidParameter(key));
            return;
        }

        if (op is null)
        {
            equal[name] = parsed!;
        }
        else
        {
            ranges.Add(new ListRange(name, op, parsed[0]!));
        }
    }

    private static object? Parse(ListFilterType type, string value) => type switch
    {
        ListFilterType.Uuid => Guid.TryParse(value, out var id) ? id : null,
        ListFilterType.Timestamp => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) ? at : null,
        ListFilterType.Boolean => bool.TryParse(value, out var yes) ? yes : null,
        ListFilterType.WholeNumber => int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole) ? whole : null,
        ListFilterType.LargeWholeNumber => long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var large) ? large : null,
        ListFilterType.Number => decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ? number : null,
        ListFilterType.Date => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null,
        _ => value,
    };
}

/// <summary>
/// Protects the cursors of list operations: opaque, signed and encrypted (ASP.NET Core data protection), valid for a limited time (spec/api-conventions.md section 5: cursors are opaque and
/// expire), and bound to the sort, filters and search of the request so a cursor cannot be replayed under another order or another filter. The position inside is a list of strings the module chose.
/// </summary>
public sealed class ListCursorCodec
{
    /// <summary>How long a cursor can be used.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    // A position may hold a text the list is sorted by; written as UTF-8 and not as \uXXXX it stays short. The payload is encrypted, never put into a page.
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly IDataProtectionProvider _provider;

    /// <summary>Creates the codec.</summary>
    public ListCursorCodec(IDataProtectionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
    }

    /// <summary>The cursor for the position after the last item of a page. <paramref name="purpose"/> names the operation; the cursor is bound to the order, filters and search of <paramref name="request"/>.</summary>
    public string Encode(string purpose, ListRequest request, IReadOnlyList<string> position)
    {
        ArgumentException.ThrowIfNullOrEmpty(purpose);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(position);
        var json = JsonSerializer.Serialize(new Payload(Digest(request), position), Json);
        return Protector(purpose).Protect(json, Lifetime);
    }

    /// <summary>The position in <paramref name="cursor"/>, issued for the same operation, order, filters and search as <paramref name="request"/>.</summary>
    /// <exception cref="EolentValidationException"><c>400 Eolent.Validation</c> for the parameter <c>cursor</c>: it was not issued for this operation and order, was changed, or has expired.</exception>
    public IReadOnlyList<string> Decode(string purpose, ListRequest request, string cursor)
    {
        ArgumentException.ThrowIfNullOrEmpty(purpose);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(cursor);
        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(Protector(purpose).Unprotect(cursor));
            if (payload is { Position: not null } && payload.Scope == Digest(request))
            {
                return payload.Position;
            }
        }
        catch (CryptographicException)
        {
            // Not a cursor of ours, changed, or expired: all the same answer.
        }
        catch (JsonException)
        {
            // A protected payload that is not the cursor format cannot come from Encode.
        }

        throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
    }

    // The scope goes into the cursor as its digest: a cursor stays short however many values the filters have.
    private static string Digest(ListRequest request) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(request.CursorScope)));

    private ITimeLimitedDataProtector Protector(string purpose) => _provider.CreateProtector("Eolent.ListCursor", purpose).ToTimeLimitedDataProtector();

    private sealed record Payload(string Scope, IReadOnlyList<string>? Position);
}

/// <summary>Registers the list query services.</summary>
public static class ListQueryServiceCollectionExtensions
{
    /// <summary>Adds <see cref="ListCursorCodec"/> and ASP.NET Core data protection. A deployment with several instances must share the data protection keys, or a cursor from one instance is refused by another.</summary>
    public static IServiceCollection AddEolentListQueries(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddDataProtection();
        services.AddSingleton<ListCursorCodec>();
        return services;
    }
}
