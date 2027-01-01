using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Eolent.Kernel.Load;

// The files of a load that a person completes in a spreadsheet (users.csv, merge.csv): RFC 4180.
internal static class LoadCsv
{
    // A value that a spreadsheet would run as a formula is held back by an apostrophe; so is one that already begins with apostrophes before such a value, or Unguard would take one of its own.
    public static string Guard(string value) => IsHeldBack(value) ? "'" + value : value;

    // The value that Guard held back.
    public static string Unguard(string value) => value.Length > 1 && value[0] == '\'' && IsHeldBack(value) ? value[1..] : value;

    public static string Line(IEnumerable<string> values)
        => string.Join(',', values.Select(static v => v.AsSpan().IndexOfAny(",\"\r\n") < 0 ? v : "\"" + v.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"")) + "\n";

    private static bool IsHeldBack(string value) => value.TrimStart('\'') is { Length: > 0 } rest && rest[0] is '=' or '+' or '-' or '@' or '\t' or '\r';

    // A spreadsheet may add a byte order mark and end lines with CR LF.
    public static List<string[]> Parse(string text)
    {
        var records = new List<string[]>();
        var values = new List<string>();
        var value = new StringBuilder();
        var quoted = false;
        for (var i = text.StartsWith('\uFEFF') ? 1 : 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"')
                {
                    value.Append(c);
                }
                else if (i + 1 < text.Length && text[i + 1] == '"')
                {
                    value.Append(text[++i]);
                }
                else
                {
                    quoted = false;
                }
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c is ',' or '\n')
            {
                values.Add(value.ToString());
                value.Clear();
                if (c == '\n')
                {
                    records.Add([.. values]);
                    values.Clear();
                }
            }
            else if (c != '\r')
            {
                value.Append(c);
            }
        }

        if (value.Length > 0 || values.Count > 0)
        {
            values.Add(value.ToString());
            records.Add([.. values]);
        }

        return [.. records.Where(static r => r is not [""])];
    }
}
