using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Eolent.Kernel.Localization;

/// <summary>Reads the structure of an ICU MessageFormat message: its argument names and whether its braces are balanced (spec/localization.md section 3). Mirrors <c>scripts/localization-checks.mjs</c> in the hub.</summary>
internal static partial class MessageSyntax
{
    [GeneratedRegex(@"\G\s*([A-Za-z_][A-Za-z0-9_]*)\s*", RegexOptions.CultureInvariant)]
    private static partial Regex ArgumentName();

    [GeneratedRegex(@"\G\s*([a-z]+)\s*", RegexOptions.CultureInvariant)]
    private static partial Regex ArgumentType();

    [GeneratedRegex(@"\G\s*(offset:\s*\d+|[^\s{}]+)\s*", RegexOptions.CultureInvariant)]
    private static partial Regex OptionKey();

    /// <summary>Whether the braces are balanced, honouring ICU quoting: <c>'{'</c> is literal and <c>''</c> is an apostrophe.</summary>
    public static bool BracesBalanced(string message)
    {
        var depth = 0;
        var quoted = false;
        for (var i = 0; i < message.Length; i++)
        {
            var c = message[i];
            if (c == '\'')
            {
                if (i + 1 < message.Length && message[i + 1] == '\'')
                {
                    i++;
                }
                else if (quoted)
                {
                    quoted = false;
                }
                else if (i + 1 < message.Length && message[i + 1] is '{' or '}')
                {
                    quoted = true;
                }
            }
            else if (!quoted && c == '{')
            {
                depth++;
            }
            else if (!quoted && c == '}')
            {
                depth--;
                if (depth < 0)
                {
                    return false;
                }
            }
        }

        return depth == 0 && !quoted;
    }

    /// <summary>The argument names the message uses, or null when it cannot be parsed. Handles simple, formatted, plural, select and selectordinal arguments with nested messages.</summary>
    public static IReadOnlySet<string>? Arguments(string message)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var position = 0;
        return ParseMessage(message, names, ref position, inside: false) ? names : null;
    }

    private static bool ParseMessage(string message, HashSet<string> names, ref int i, bool inside)
    {
        while (i < message.Length)
        {
            var c = message[i];
            if (c == '\'')
            {
                if (i + 1 < message.Length && message[i + 1] == '\'')
                {
                    i += 2;
                }
                else if (i + 1 < message.Length && message[i + 1] is '{' or '}')
                {
                    var end = message.IndexOf('\'', i + 1);
                    if (end == -1)
                    {
                        return false;
                    }

                    i = end + 1;
                }
                else
                {
                    i++;
                }
            }
            else if (c == '{')
            {
                i++;
                if (!ParseArgument(message, names, ref i))
                {
                    return false;
                }
            }
            else if (c == '}')
            {
                return inside;
            }
            else
            {
                i++;
            }
        }

        return !inside;
    }

    private static bool ParseArgument(string message, HashSet<string> names, ref int i)
    {
        var name = ArgumentName().Match(message, i);
        if (!name.Success)
        {
            return false;
        }

        names.Add(name.Groups[1].Value);
        i += name.Length;
        if (i < message.Length && message[i] == '}')
        {
            i++;
            return true;
        }

        if (i >= message.Length || message[i] != ',')
        {
            return false;
        }

        i++;
        var type = ArgumentType().Match(message, i);
        if (!type.Success)
        {
            return false;
        }

        i += type.Length;
        if (i < message.Length && message[i] == '}')
        {
            i++;
            return true;
        }

        if (i >= message.Length || message[i] != ',')
        {
            return false;
        }

        i++;
        if (type.Groups[1].Value is "plural" or "select" or "selectordinal")
        {
            return ParseOptions(message, names, ref i);
        }

        // The style of number, date or time: skip to the closing brace.
        var close = message.IndexOf('}', i);
        if (close == -1)
        {
            return false;
        }

        i = close + 1;
        return true;
    }

    private static bool ParseOptions(string message, HashSet<string> names, ref int i)
    {
        while (true)
        {
            var option = OptionKey().Match(message, i);
            if (!option.Success)
            {
                while (i < message.Length && char.IsWhiteSpace(message[i]))
                {
                    i++;
                }

                if (i < message.Length && message[i] == '}')
                {
                    i++;
                    return true;
                }

                return false;
            }

            i += option.Length;
            if (i >= message.Length || message[i] != '{')
            {
                return false;
            }

            i++;
            if (!ParseMessage(message, names, ref i, inside: true))
            {
                return false;
            }

            i++; // the closing brace of the option
            while (i < message.Length && char.IsWhiteSpace(message[i]))
            {
                i++;
            }

            if (i < message.Length && message[i] == '}')
            {
                i++;
                return true;
            }
        }
    }
}
