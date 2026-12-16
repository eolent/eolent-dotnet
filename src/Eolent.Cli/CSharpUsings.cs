using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Eolent.Cli;

/// <summary>
/// The order of the usings that <c>dotnet format</c> asks for with the rules of the templates' <c>.editorconfig</c> (<c>dotnet_sort_system_directives_first = true</c>,
/// <c>dotnet_separate_import_directive_groups = false</c>): <c>System</c> and its namespaces first, then the others by name. Every C# file the command line writes or edits goes through
/// <see cref="Sort"/>, so a module whose prefix sorts after <c>Microsoft</c> (<c>OctoClient</c>) gets its own usings after the framework's.
/// </summary>
internal static partial class CSharpUsings
{
    [GeneratedRegex(@"^using (?<name>[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*);[ \t]*\r?$", RegexOptions.CultureInvariant)]
    private static partial Regex Plain();

    /// <summary>
    /// Sorts the first block of plain usings of the file (lines <c>using A.B;</c> one after the other, before anything else but blank lines and comments). A block with another kind of line in it (an alias,
    /// <c>using static</c>, a directive) is left as it is, and so is a file whose usings are already in order.
    /// </summary>
    public static string Sort(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        var lines = code.Split('\n');
        var start = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r').Trim();
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            start = line.StartsWith("using ", StringComparison.Ordinal) ? i : -1;
            break;
        }

        if (start < 0)
        {
            return code;
        }

        var end = start;
        while (end < lines.Length && Plain().IsMatch(lines[end]))
        {
            end++;
        }

        // The block ends at a line that is not a plain using: only a blank line or the namespace may follow it, anything else (an alias, a static using, #if) means the block is not ours to reorder.
        if (end < lines.Length && lines[end].TrimEnd('\r').Trim() is { Length: > 0 } next && next.StartsWith("using ", StringComparison.Ordinal))
        {
            return code;
        }

        var block = lines[start..end];
        var sorted = block.Distinct(StringComparer.Ordinal).OrderBy(static l => Plain().Match(l).Groups["name"].Value, Comparer.Instance).ToArray();
        if (sorted.SequenceEqual(block, StringComparer.Ordinal))
        {
            return code;
        }

        return string.Join('\n', lines[..start].Concat(sorted).Concat(lines[end..]));
    }

    /// <summary>System first, then segment by segment, ignoring the case first and then by it (as Roslyn orders them).</summary>
    private sealed class Comparer : IComparer<string>
    {
        public static readonly Comparer Instance = new();

        public int Compare(string? x, string? y)
        {
            ArgumentNullException.ThrowIfNull(x);
            ArgumentNullException.ThrowIfNull(y);
            var systemX = x == "System" || x.StartsWith("System.", StringComparison.Ordinal);
            var systemY = y == "System" || y.StartsWith("System.", StringComparison.Ordinal);
            if (systemX != systemY)
            {
                return systemX ? -1 : 1;
            }

            var a = x.Split('.');
            var b = y.Split('.');
            for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
            {
                var order = string.Compare(a[i], b[i], StringComparison.OrdinalIgnoreCase);
                if (order == 0)
                {
                    order = string.CompareOrdinal(a[i], b[i]);
                }

                if (order != 0)
                {
                    return order;
                }
            }

            return a.Length.CompareTo(b.Length);
        }
    }
}
