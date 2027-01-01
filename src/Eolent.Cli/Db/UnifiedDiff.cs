using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Eolent.Cli.Db;

/// <summary>The difference of two texts in the unified form that <c>git apply</c> reads.</summary>
internal static class UnifiedDiff
{
    private const int Context = 3;

    /// <summary>The difference from <paramref name="before"/> to <paramref name="after"/>; empty when the lines are the same.</summary>
    public static string Of(string path, string before, string after)
    {
        var (a, b) = (Split(before), Split(after));
        // The longest common subsequence, from the end.
        var common = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
        {
            for (var j = b.Length - 1; j >= 0; j--)
            {
                common[i, j] = a[i] == b[j] ? common[i + 1, j + 1] + 1 : Math.Max(common[i + 1, j], common[i, j + 1]);
            }
        }

        // Every line with its mark and the number of lines of each side before it.
        var lines = new List<(char Mark, string Text, int Old, int New)>();
        for (int i = 0, j = 0; i < a.Length || j < b.Length;)
        {
            if (i < a.Length && j < b.Length && a[i] == b[j])
            {
                lines.Add((' ', a[i], i++, j++));
            }
            else if (i < a.Length && (j == b.Length || common[i + 1, j] >= common[i, j + 1]))
            {
                lines.Add(('-', a[i], i++, j));
            }
            else
            {
                lines.Add(('+', b[j], i, j++));
            }
        }

        var changed = Enumerable.Range(0, lines.Count).Where(i => lines[i].Mark != ' ').ToList();
        if (changed.Count == 0)
        {
            return "";
        }

        var text = new StringBuilder($"--- a/{path}\n+++ b/{path}\n");
        for (var next = 0; next < changed.Count;)
        {
            var first = changed[next];
            var last = first;
            while (++next < changed.Count && changed[next] - last <= (2 * Context) + 1)
            {
                last = changed[next];
            }

            var hunk = lines[Math.Max(0, first - Context)..Math.Min(lines.Count, last + Context + 1)];
            var old = hunk.Count(static l => l.Mark != '+');
            var now = hunk.Count(static l => l.Mark != '-');
            text.Append(CultureInfo.InvariantCulture, $"@@ -{hunk[0].Old + (old == 0 ? 0 : 1)},{old} +{hunk[0].New + (now == 0 ? 0 : 1)},{now} @@\n");
            foreach (var line in hunk)
            {
                text.Append(line.Mark).Append(line.Text).Append('\n');
            }
        }

        return text.ToString();
    }

    private static string[] Split(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        return lines[^1].Length == 0 ? lines[..^1] : lines;
    }
}
