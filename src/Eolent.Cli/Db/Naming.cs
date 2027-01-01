using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Eolent.Cli.Db;

/// <summary>Readable names for tables and columns. Abbreviations are kept as they are and listed for the owner to confirm.</summary>
internal static partial class Naming
{
    private static readonly string[] TablePrefixes = ["tbl_", "tb_", "t_"];

    private static readonly string[] Abbreviations = ["qty", "qtd", "amt", "nr", "num", "dt", "desc", "addr", "cnt", "cd", "cod", "vl", "vlr", "val", "ref", "tel", "obs", "acc", "cust", "prod", "cat", "inv", "ord", "usr", "grp", "org", "ie", "uf"];

    [GeneratedRegex("[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[0-9]+|[^\\x00-\\x7F]+")]
    private static partial Regex Word();

    /// <summary>The words of a name in snake, kebab, camel or Pascal case, lower case.</summary>
    public static List<string> Words(string name) => [.. Word().Matches(name).Select(m => m.Value.ToLowerInvariant())];

    public static bool NeedsConfirmation(string name) => Words(name).Any(w => Abbreviations.Contains(w) || (w.Length > 1 && w.All(char.IsAsciiLetter) && !w.Any(c => "aeiouy".Contains(c, StringComparison.Ordinal)) && w != "id"));

    public static string Pascal(IEnumerable<string> words)
    {
        var text = new StringBuilder();
        foreach (var word in words)
        {
            text.Append(char.ToUpperInvariant(word[0])).Append(word, 1, word.Length - 1);
        }

        if (text.Length == 0 || !char.IsLetter(text[0]))
        {
            text.Insert(0, 'X');
        }

        return text.ToString();
    }

    public static string Camel(IEnumerable<string> words)
    {
        var pascal = Pascal(words);
        return char.ToLower(pascal[0], CultureInfo.InvariantCulture) + pascal[1..];
    }

    public static string Singular(string word)
    {
        if (word.EndsWith("ies", StringComparison.Ordinal) && word.Length > 4)
        {
            return word[..^3] + "y";
        }

        if (word.EndsWith("sses", StringComparison.Ordinal) || word.EndsWith("xes", StringComparison.Ordinal) || word.EndsWith("ches", StringComparison.Ordinal) || word.EndsWith("shes", StringComparison.Ordinal))
        {
            return word[..^2];
        }

        // "statuses" and "buses" are of a word in -us; "warehouses" and "causes" of one in -use.
        if (word.EndsWith("uses", StringComparison.Ordinal) && !word.EndsWith("ouses", StringComparison.Ordinal) && !word.EndsWith("auses", StringComparison.Ordinal))
        {
            return word[..^2];
        }

        return word.Length > 2 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal) && !word.EndsWith("us", StringComparison.Ordinal) && !word.EndsWith("is", StringComparison.Ordinal) ? word[..^1] : word;
    }

    public static string Plural(string name)
    {
        if (name.Length > 1 && name.EndsWith('y') && !"aeiou".Contains(name[^2], StringComparison.Ordinal))
        {
            return name[..^1] + "ies";
        }

        // Quiz: Quizzes, but Waltz: Waltzes.
        if (name.Length > 1 && name.EndsWith('z') && "aeiou".Contains(name[^2], StringComparison.Ordinal))
        {
            return name + "zes";
        }

        return name.EndsWith('s') || name.EndsWith('x') || name.EndsWith('z') || name.EndsWith("ch", StringComparison.Ordinal) || name.EndsWith("sh", StringComparison.Ordinal) ? name + "es" : name + "s";
    }

    /// <summary>The entity name of a table: without a common prefix, and singular.</summary>
    /// <param name="table">The table.</param>
    /// <param name="prefix">A prefix all tables share, or the Django app label, with its underscore.</param>
    /// <param name="singular">False for a name that is singular already (a Django model).</param>
    public static string Entity(string table, string? prefix, bool singular)
    {
        var name = table;
        foreach (var known in TablePrefixes.Append(prefix))
        {
            if (known is not null && name.Length > known.Length && name.StartsWith(known, StringComparison.OrdinalIgnoreCase))
            {
                name = name[known.Length..];
            }
        }

        var words = Words(name);
        if (singular && words.Count > 0)
        {
            words[^1] = Singular(words[^1]);
        }

        return Pascal(words);
    }

    /// <summary>A prefix such as <c>shop_</c> that every name starts with; null when there is none, or only one name.</summary>
    public static string? CommonPrefix(IReadOnlyList<string> names, int atLeast)
    {
        if (names.Count < atLeast)
        {
            return null;
        }

        var at = names[0].IndexOf('_', StringComparison.Ordinal);
        if (at <= 0)
        {
            return null;
        }

        var prefix = names[0][..(at + 1)];
        return names.All(n => n.Length > prefix.Length && n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ? prefix : null;
    }

    /// <summary>The property of a column in the API.</summary>
    /// <param name="column">The column.</param>
    /// <param name="prefix">A prefix every column of the table has.</param>
    /// <param name="reference">The column holds the key of another record: the property ends in <c>Id</c>.</param>
    public static string Property(string column, string? prefix, bool reference)
    {
        var words = Words(prefix is not null && column.Length > prefix.Length ? column[prefix.Length..] : column);
        if (reference)
        {
            // Django writes a field named pessoa_id as the column pessoa_id_id.
            while (words.Count > 1 && words[^1] == "id")
            {
                words.RemoveAt(words.Count - 1);
            }

            words.Add("id");
        }

        return words.Count == 0 ? "value" : Camel(words);
    }
}
