using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Eolent.Identity.Contracts;
using Eolent.Kernel.Errors;

namespace Eolent.Identity.Application;

/// <summary>
/// The matching, the order and the paging of <see cref="IPrincipalLookup.SearchAsync"/> (hub <c>spec/permissions.md</c> section 2, "Picking a person"). They are computed here, over the id and name of every active user of the
/// tenant, and not by the database: PostgreSQL and SQL Server collate text differently (and SQL Server's binary collations compare UTF-16 code units, not code points), while the contract is one order, ordinal by Unicode
/// code point, on every implementation. A tenant's people are few enough for that (the page is cut after the sort), and nothing here writes a name to a log.
/// </summary>
public static class PrincipalSearch
{
    private const char Named = 'N';
    private const char Unnamed = 'U';

    /// <summary>Compares text ordinally by Unicode code point, which is the order of the UTF-8 bytes (<see cref="string.CompareOrdinal(string, string)"/> compares UTF-16 code units, which differs for characters above U+FFFF).</summary>
    public static IComparer<string> CodePointOrder { get; } = new CodePointComparer();

    /// <summary>The page that follows <paramref name="cursor"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is not 1 to <see cref="IPrincipalLookup.MaxItems"/>.</exception>
    /// <exception cref="EolentValidationException">The cursor is not one this search issued.</exception>
    public static PrincipalSearchPage Page(IReadOnlyList<PersonName> people, string? query, string? cursor, int limit)
    {
        ArgumentNullException.ThrowIfNull(people);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, IPrincipalLookup.MaxItems);
        var after = cursor is null ? null : Decode(cursor);
        var wanted = string.IsNullOrEmpty(query) ? null : query;

        // The masked name: a name that contains "@" (it may be an address) counts as no name, so it is never matched and sorts with the unnamed users.
        var rows = new List<Row>(people.Count);
        foreach (var person in people)
        {
            var name = Mask(person.DisplayName);
            if (wanted is null || (name is not null && name.Contains(wanted, StringComparison.OrdinalIgnoreCase)))
            {
                rows.Add(new Row(person.Id.ToString("D", CultureInfo.InvariantCulture), name));
            }
        }

        rows.Sort(static (a, b) => Compare(a, b));
        var total = rows.Count;
        var start = after is null ? 0 : rows.FindIndex(r => Compare(r, after) > 0);
        var page = start < 0 ? [] : rows.Skip(start).Take(limit).ToList();
        var more = start >= 0 && start + page.Count < total;
        return new PrincipalSearchPage([.. page.Select(static r => new PrincipalSummary(Guid.Parse(r.Id), r.Name))], more ? Encode(page[^1]) : null, total);
    }

    private static string? Mask(string? name) => string.IsNullOrEmpty(name) || name.Contains('@', StringComparison.Ordinal) ? null : name;

    // Named users first by name, then unnamed ones; by id inside a group. The id is the lowercase "D" text of the guid, compared the same way as a name.
    private static int Compare(Row a, Row b)
    {
        if (a.Name is null != b.Name is null)
        {
            return a.Name is null ? 1 : -1;
        }

        var byName = a.Name is null ? 0 : CodePointOrder.Compare(a.Name, b.Name!);
        return byName != 0 ? byName : CodePointOrder.Compare(a.Id, b.Id);
    }

    // "N" + id + "|" + name, or "U" + id: the position of the last row of the page. The caller wraps it (the endpoint signs and encrypts it); it is not trusted beyond being well formed.
    private static string Encode(Row last) => last.Name is null ? Unnamed + last.Id : Named + last.Id + "|" + last.Name;

    private static Row Decode(string cursor)
    {
        if (cursor.Length > 37 && cursor[0] == Named && cursor[37] == '|' && IsId(cursor.AsSpan(1, 36)) && Mask(cursor[38..]) is { } name)
        {
            return new Row(cursor[1..37], name);
        }

        if (cursor.Length == 37 && cursor[0] == Unnamed && IsId(cursor.AsSpan(1, 36)))
        {
            return new Row(cursor[1..], null);
        }

        throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
    }

    private static bool IsId(ReadOnlySpan<char> text) => Guid.TryParseExact(text, "D", out var id) && id.ToString("D", CultureInfo.InvariantCulture).AsSpan().SequenceEqual(text);

    private sealed record Row(string Id, string? Name);

    private sealed class CodePointComparer : IComparer<string>
    {
        public int Compare(string? x, string? y)
        {
            ArgumentNullException.ThrowIfNull(x);
            ArgumentNullException.ThrowIfNull(y);
            var length = Math.Min(x.Length, y.Length);
            for (var i = 0; i < length; i++)
            {
                var (a, b) = (x[i], y[i]);
                if (a != b)
                {
                    // Move the surrogates (U+D800..U+DFFF, the code units of characters above U+FFFF) above U+E000..U+FFFF, so that the order of code units is the order of code points.
                    return Shift(a).CompareTo(Shift(b));
                }
            }

            return x.Length.CompareTo(y.Length);
        }

        private static int Shift(char c) => c >= '' ? c - 0x800 : c >= '\uD800' ? c + 0x2000 : c;
    }
}
