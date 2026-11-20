using System;
using System.Collections.Generic;
using System.Linq;

namespace Eolent.Kernel.Versioning;

/// <summary>
/// A version range as written in a manifest dependency, for example <c>&gt;=1.0.0 &lt;2.0.0</c>.
/// Comparators separated by spaces must all hold; alternatives are separated by <c>||</c>.
/// A comparator is <c>&gt;=</c>, <c>&gt;</c>, <c>&lt;=</c>, <c>&lt;</c> or <c>=</c> (or nothing) followed by a version.
/// Matching uses plain SemVer precedence: <c>0.1.0-alpha.0</c> is below <c>&gt;=0.1.0</c>, so a range that
/// should accept pre-releases names one, as in <c>&gt;=0.1.0-alpha.0 &lt;1.0.0</c>.
/// </summary>
internal sealed class VersionRange
{
    private readonly (Operator Op, SemanticVersion Version)[][] _alternatives;

    private VersionRange(string text, (Operator, SemanticVersion)[][] alternatives)
    {
        Text = text;
        _alternatives = alternatives;
    }

    private enum Operator
    {
        Equal,
        Greater,
        GreaterOrEqual,
        Less,
        LessOrEqual,
    }

    public string Text { get; }

    /// <summary>True when some comparator names a pre-release version, so the range can match pre-releases.</summary>
    public bool HasPreReleaseBound => _alternatives.Any(static alternative => alternative.Any(static comparator => comparator.Version.IsPreRelease));

    public static bool TryParse(string? text, out VersionRange? range)
    {
        range = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var alternatives = new List<(Operator, SemanticVersion)[]>();
        foreach (var alternative in text.Split("||", StringSplitOptions.None))
        {
            var comparators = new List<(Operator, SemanticVersion)>();
            foreach (var token in alternative.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!TryParseComparator(token, out var comparator))
                {
                    return false;
                }

                comparators.Add(comparator);
            }

            if (comparators.Count == 0)
            {
                return false;
            }

            alternatives.Add([.. comparators]);
        }

        range = new VersionRange(text, [.. alternatives]);
        return true;
    }

    public static VersionRange Parse(string text)
    {
        return TryParse(text, out var range)
            ? range!
            : throw new FormatException($"\"{text}\" is not a version range.");
    }

    public bool IsSatisfiedBy(SemanticVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        foreach (var alternative in _alternatives)
        {
            var all = true;
            foreach (var (op, bound) in alternative)
            {
                var comparison = version.CompareTo(bound);
                var holds = op switch
                {
                    Operator.Greater => comparison > 0,
                    Operator.GreaterOrEqual => comparison >= 0,
                    Operator.Less => comparison < 0,
                    Operator.LessOrEqual => comparison <= 0,
                    _ => comparison == 0,
                };
                if (!holds)
                {
                    all = false;
                    break;
                }
            }

            if (all)
            {
                return true;
            }
        }

        return false;
    }

    public override string ToString() => Text;

    private static bool TryParseComparator(string token, out (Operator, SemanticVersion) comparator)
    {
        comparator = default;
        var op = Operator.Equal;
        var rest = token;
        foreach (var (prefix, candidate) in new[]
        {
            (">=", Operator.GreaterOrEqual),
            ("<=", Operator.LessOrEqual),
            (">", Operator.Greater),
            ("<", Operator.Less),
            ("=", Operator.Equal),
        })
        {
            if (token.StartsWith(prefix, StringComparison.Ordinal))
            {
                op = candidate;
                rest = token[prefix.Length..];
                break;
            }
        }

        if (!SemanticVersion.TryParse(rest, out var version))
        {
            return false;
        }

        comparator = (op, version!);
        return true;
    }
}
