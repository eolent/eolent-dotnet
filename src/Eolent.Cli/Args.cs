using System;
using System.Collections.Generic;

namespace Eolent.Cli;

/// <summary>The words of a command line: the positional words and the <c>--name value</c> options. An option without a value (or followed by another option) is a flag with the value <c>true</c>.</summary>
public sealed class Args
{
    private readonly Dictionary<string, string> _options = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _positional = [];
    private readonly Dictionary<string, List<string>> _all = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Parses the words.</summary>
    public Args(IReadOnlyList<string> words)
    {
        ArgumentNullException.ThrowIfNull(words);
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            if (!word.StartsWith("--", StringComparison.Ordinal))
            {
                _positional.Add(word);
                continue;
            }

            var name = word[2..];
            var eq = name.IndexOf('=', StringComparison.Ordinal);
            if (eq >= 0)
            {
                Set(name[..eq], name[(eq + 1)..]);
            }
            else if (i + 1 < words.Count && !words[i + 1].StartsWith("--", StringComparison.Ordinal) && name is not ("json" or "dry-run" or "help" or "here" or "lookup" or "attachments" or "bulk" or "import" or "no-import" or "no-wait" or "no-create" or "queue" or "include-large" or "confirm-migrations" or "generate" or "apply" or "rollback" or "window" or "for-load"))
            {
                Set(name, words[++i]);
            }
            else
            {
                Set(name, "true");
            }
        }
    }

    private void Set(string name, string value)
    {
        _options[name] = value;
        if (!_all.TryGetValue(name, out var values))
        {
            _all[name] = values = [];
        }

        values.Add(value);
    }

    /// <summary>Every value an option was given, in order (an option that repeats, such as <c>--field</c>).</summary>
    public IReadOnlyList<string> GetAll(string name) => _all.TryGetValue(name, out var values) ? values : [];

    /// <summary>The words that are not options, in order.</summary>
    public IReadOnlyList<string> Positional => _positional;

    /// <summary>The value of an option, or null.</summary>
    public string? Get(string name) => _options.GetValueOrDefault(name);

    /// <summary>Whether a flag is set (<c>--json</c>, or <c>--json true</c>).</summary>
    public bool Flag(string name) => _options.TryGetValue(name, out var value) && !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>The names of the options that were given and are not in <paramref name="known"/>.</summary>
    public IReadOnlyList<string> Unknown(IReadOnlyCollection<string> known)
    {
        ArgumentNullException.ThrowIfNull(known);
        var set = new HashSet<string>(known, StringComparer.OrdinalIgnoreCase);
        var unknown = new List<string>();
        foreach (var name in _options.Keys)
        {
            if (!set.Contains(name))
            {
                unknown.Add(name);
            }
        }

        return unknown;
    }
}
