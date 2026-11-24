using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Eolent.Cli;

/// <summary>
/// The edits that put a module into a host made from the <c>eolent-saas</c> template: a project reference, a using, the module registration and the endpoint mapping. Each edit is idempotent and refuses
/// (names what to add by hand) when the host does not look like the template.
/// </summary>
internal static class HostWiring
{
    private const string ModulesAnchor = "// Your modules go here";
    private const string OperationsAnchor = "// Your modules' operations go here";

    /// <summary>Adds the project reference after the last one, or in a new item group.</summary>
    public static string AddProjectReference(string csproj, string include)
    {
        ArgumentNullException.ThrowIfNull(csproj);
        var reference = $"<ProjectReference Include=\"{include}\" />";
        if (csproj.Contains(reference, StringComparison.Ordinal))
        {
            return csproj;
        }

        var matches = Regex.Matches(csproj, @"^([ \t]*)<ProjectReference [^>]*/>[ \t]*\r?$", RegexOptions.Multiline);
        if (matches.Count > 0)
        {
            var last = matches[^1];
            return csproj.Insert(last.Index + last.Length, "\n" + last.Groups[1].Value + reference);
        }

        var close = csproj.LastIndexOf("</Project>", StringComparison.Ordinal);
        if (close < 0)
        {
            throw new InvalidOperationException("this is not an MSBuild project file; add " + reference + " by hand.");
        }

        return csproj.Insert(close, $"  <ItemGroup>\n    {reference}\n  </ItemGroup>\n\n");
    }

    /// <summary>Adds <c>using Namespace;</c> in the sorted place among the leading usings (System first).</summary>
    public static string AddUsing(string code, string ns)
    {
        ArgumentNullException.ThrowIfNull(code);
        var line = $"using {ns};";
        var lines = code.Split('\n').ToList();
        if (lines.Any(l => l.TrimEnd('\r') == line))
        {
            return code;
        }

        var last = -1;
        var at = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            var current = lines[i].TrimEnd('\r');
            if (!current.StartsWith("using ", StringComparison.Ordinal) || current.StartsWith("using (", StringComparison.Ordinal) || current.Contains('=', StringComparison.Ordinal))
            {
                if (last >= 0)
                {
                    break;
                }

                continue;
            }

            last = i;
            if (at < 0 && Compare(current, line) > 0)
            {
                at = i;
            }
        }

        var newline = code.Contains("\r\n", StringComparison.Ordinal) ? "\r" : string.Empty;
        lines.Insert(at >= 0 ? at : last + 1, line + newline);
        return string.Join('\n', lines);
    }

    private static int Compare(string a, string b)
    {
        static (int, string) Key(string x) => (x.StartsWith("using System", StringComparison.Ordinal) ? 0 : 1, x);
        var (ka, sa) = Key(a);
        var (kb, sb) = Key(b);
        return ka != kb ? ka.CompareTo(kb) : string.CompareOrdinal(sa, sb);
    }

    /// <summary>Adds <c>modules.AddModule(new XModule());</c> before the template's anchor comment, or after the last registration.</summary>
    public static string AddModuleRegistration(string code, string module) =>
        InsertStatement(code, $"modules.AddModule(new {module}Module());", ModulesAnchor, "modules.AddModule(");

    /// <summary>Adds <c>app.MapEolentX();</c> before the template's anchor comment, or after the last mapping.</summary>
    public static string AddEndpointMapping(string code, string module) =>
        InsertStatement(code, $"app.MapEolent{module}();", OperationsAnchor, "app.MapEolent");

    private static string InsertStatement(string code, string statement, string anchor, string siblingStart)
    {
        ArgumentNullException.ThrowIfNull(code);
        var lines = code.Split('\n').ToList();
        if (lines.Any(l => l.Trim() == statement))
        {
            return code;
        }

        var newline = code.Contains("\r\n", StringComparison.Ordinal) ? "\r" : string.Empty;
        var anchorAt = lines.FindIndex(l => l.TrimStart().StartsWith(anchor, StringComparison.Ordinal));
        if (anchorAt >= 0)
        {
            lines.Insert(anchorAt, Indent(lines[anchorAt]) + statement + newline);
            return string.Join('\n', lines);
        }

        var siblingAt = lines.FindLastIndex(l => l.TrimStart().StartsWith(siblingStart, StringComparison.Ordinal));
        if (siblingAt >= 0)
        {
            lines.Insert(siblingAt + 1, Indent(lines[siblingAt]) + statement + newline);
            return string.Join('\n', lines);
        }

        throw new InvalidOperationException($"no place found for the line; add `{statement}` by hand (the template has the comment \"{anchor}\" for it).");
    }

    private static string Indent(string line) => new(line.TakeWhile(char.IsWhiteSpace).Where(static c => c is ' ' or '\t').ToArray());

    /// <summary>Finds the host project: the one named <c>*.Host</c> under <c>src</c>. Returns null when there is none or more than one.</summary>
    public static string? FindHostProject(string root, out string? problem)
    {
        problem = null;
        var src = Path.Combine(root, "src");
        if (!Directory.Exists(src))
        {
            return null;
        }

        var hosts = Directory.GetFiles(src, "*.Host.csproj", SearchOption.AllDirectories).ToList();
        if (hosts.Count > 1)
        {
            problem = "more than one host project (" + string.Join(", ", hosts.Select(Path.GetFileName)) + "); name one with --host.";
            return null;
        }

        return hosts.Count == 1 ? hosts[0] : null;
    }

    /// <summary>The solution folder: the nearest folder at or above <paramref name="start"/> with a solution file.</summary>
    public static string? FindRoot(string start)
    {
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        {
            if (directory.EnumerateFiles().Any(static f => f.Extension is ".slnx" or ".sln"))
            {
                return directory.FullName;
            }
        }

        return null;
    }

    /// <summary>The names the generated module has, for a prefix and a name.</summary>
    public static IReadOnlyList<string> ModuleProjectParts(string prefix, string module) => [prefix + "." + module, prefix + "." + module + ".Api"];
}
