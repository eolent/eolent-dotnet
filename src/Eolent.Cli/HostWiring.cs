using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Eolent.Cli;

/// <summary>
/// The edits that put a module into a host made from the <c>eolent-app</c> template: a project reference, a using, the module registration and the endpoint mapping. Each edit is idempotent and refuses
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

    /// <summary>True for a host that issues its own tokens and serves no access endpoint yet, in <c>Program.cs</c> or in another file of the host's project: a second mapping of the path would answer no request.</summary>
    public static bool NeedsAccessEndpoint(string program)
    {
        if (!File.Exists(program))
        {
            return false;
        }

        var folder = Path.GetDirectoryName(program)!;
        var sources = Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
            .Where(f => Path.GetRelativePath(folder, f).Split(Path.DirectorySeparatorChar)[0] is not ("bin" or "obj"))
            .Select(File.ReadAllText)
            .ToList();
        bool Has(string call) => sources.Any(s => s.Contains(call, StringComparison.Ordinal));
        return Has("AddEolentOwnTokens") && !Has("MapEolentAccess") && !Has("MapEolentIdentity");
    }

    /// <summary>The module name of a manifest that lists the access endpoint; null for one that does not, or cannot be read.</summary>
    public static string? AccessKey(string manifest)
    {
        if (!File.Exists(manifest))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifest));
            var listed = document.RootElement.TryGetProperty("operations", out var operations)
                && operations.EnumerateArray().Any(static o => o.TryGetProperty("path", out var path) && path.GetString() == "/api/v1/me/access");
            return listed && document.RootElement.TryGetProperty("name", out var name) ? name.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Adds <c>app.MapEolentAccess("key");</c> beside the other mappings.</summary>
    public static string AddAccessEndpoint(string code, string key) =>
        InsertStatement(AddUsing(code, "Eolent.Kernel.AspNetCore"), $"app.MapEolentAccess(\"{key}\");", OperationsAnchor, "app.MapEolent");

    /// <summary>Maps the access endpoint in the module's manifest test too: it is an operation of the manifest.</summary>
    public static string AddAccessEndpointToTest(string code, string module, string key)
    {
        ArgumentNullException.ThrowIfNull(code);
        // A second run of a command that asks for this changes nothing.
        if (code.Contains($".MapEolentAccess(\"{key}\");", StringComparison.Ordinal))
        {
            return code;
        }

        var lines = code.Split('\n').ToList();
        var newline = code.Contains("\r\n", StringComparison.Ordinal) ? "\r" : string.Empty;
        for (var at = lines.Count - 1; at >= 0; at--)
        {
            var line = lines[at].Trim();
            var suffix = $".MapEolent{module}();";
            if (line.EndsWith(suffix, StringComparison.Ordinal))
            {
                lines.Insert(at + 1, Indent(lines[at]) + line[..^suffix.Length] + $".MapEolentAccess(\"{key}\");" + newline);
            }
        }

        return AddUsing(string.Join('\n', lines), "Eolent.Kernel.AspNetCore");
    }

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

    /// <summary>Adds <c>&lt;PackageReference Include="..." /&gt;</c> after the project's last Eolent package (central package management gives the version).</summary>
    public static string AddPackageReference(string csproj, string package) => AddAfterLastEolent(csproj, "PackageReference", package, string.Empty, "the project");

    /// <summary>Adds an Eolent package at the Eolent version to central package management, after the other Eolent packages.</summary>
    public static string AddPackageVersion(string xml, string package) => AddAfterLastEolent(xml, "PackageVersion", package, " Version=\"$(EolentVersion)\"", "Directory.Packages.props");

    private static string AddAfterLastEolent(string xml, string element, string package, string attributes, string where)
    {
        ArgumentNullException.ThrowIfNull(xml);
        if (xml.Contains($"<{element} Include=\"{package}\"", StringComparison.Ordinal))
        {
            return xml;
        }

        var line = $"<{element} Include=\"{package}\"{attributes} />";
        var lines = xml.Split('\n').ToList();
        var index = lines.FindLastIndex(l => l.Contains($"<{element} Include=\"Eolent.", StringComparison.Ordinal));
        if (index < 0)
        {
            throw new InvalidOperationException($"{where} names no Eolent package; add {line} by hand.");
        }

        lines.Insert(index + 1, Indent(lines[index]) + line + (lines[index].EndsWith('\r') ? "\r" : string.Empty));
        return string.Join('\n', lines);
    }

    /// <summary>Puts the files module into a host of the template. It maps nothing: the operations are those of the modules whose records have files.</summary>
    public static string AddFiles(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        return AddUsing(InsertStatement(code, "modules.AddModule(new FilesModule(builder.Configuration));", ModulesAnchor, "modules.AddModule("), "Eolent.Files.Api");
    }

    /// <summary>The line of the template's Dockerfile that installs what the host's image needs.</summary>
    public const string AlpinePackages = "RUN apk add --no-cache krb5-libs";

    /// <summary>Puts the Kafka module into a host of the template.</summary>
    public static string AddKafka(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        return AddUsing(InsertStatement(code, "modules.AddModule(new KafkaModule(builder.Configuration));", ModulesAnchor, "modules.AddModule("), "Eolent.Kafka");
    }

    /// <summary>Installs the SASL library of the Kafka client in the image, after <see cref="AlpinePackages"/>.</summary>
    public static string AddKafkaImagePackage(string dockerfile)
    {
        ArgumentNullException.ThrowIfNull(dockerfile);
        const string Line = "RUN apk add --no-cache libsasl";
        if (dockerfile.Contains(Line, StringComparison.Ordinal))
        {
            return dockerfile;
        }

        var lines = dockerfile.Split('\n').ToList();
        var after = lines.FindIndex(static l => l.TrimStart().StartsWith(AlpinePackages, StringComparison.Ordinal));
        var newline = dockerfile.Contains("\r\n", StringComparison.Ordinal) ? "\r" : string.Empty;
        lines.Insert(after + 1, "# The native library of the Kafka client (Eolent.Kafka) loads the Cyrus SASL library." + newline);
        lines.Insert(after + 2, Line + newline);
        return string.Join('\n', lines);
    }

    /// <summary>
    /// Puts the jobs module into a host of the template: <c>modules.AddModule(new JobsModule());</c>, <c>builder.Services.AddEolentJobs();</c> after the outbox, <c>app.MapEolentJobs();</c> and the usings.
    /// </summary>
    public static string AddJobs(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (code.Contains("AddEolentJobs", StringComparison.Ordinal))
        {
            return code;
        }

        var lines = code.Split('\n').ToList();
        var outbox = lines.FindIndex(static l => l.TrimStart().StartsWith("builder.Services.AddEolentOutbox(", StringComparison.Ordinal));
        if (outbox < 0)
        {
            throw new InvalidOperationException("no builder.Services.AddEolentOutbox(...) line found; add builder.Services.AddEolentJobs(); after the outbox by hand, with modules.AddModule(new JobsModule()); and app.MapEolentJobs();.");
        }

        var newline = code.Contains("\r\n", StringComparison.Ordinal) ? "\r" : string.Empty;
        lines.Insert(outbox + 1, "// The scheduler of the modules' jobs (spec/jobs.md): one runner per host instance, the runs in the database, their operations under /api/v1/jobs and /api/v1/job-runs." + newline);
        lines.Insert(outbox + 2, "builder.Services.AddEolentJobs();" + newline);
        code = string.Join('\n', lines);
        code = InsertStatement(code, "modules.AddModule(new JobsModule());", ModulesAnchor, "modules.AddModule(");
        code = InsertStatement(code, "app.MapEolentJobs();", OperationsAnchor, "app.MapEolent");
        code = AddUsing(code, "Eolent.Jobs.Api");
        return AddUsing(code, "Eolent.Kernel.Jobs");
    }

    /// <summary>Adds a row to the table of <c>THIRD-PARTY.md</c> (package, licence, what it is for) after its last row; a package that is listed is left alone.</summary>
    public static string AddLicenceRow(string text, string package, string licence, string purpose)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Contains("| " + package + " |", StringComparison.Ordinal))
        {
            return text;
        }

        var lines = text.Split('\n').ToList();
        var last = lines.FindLastIndex(static l => l.TrimStart().StartsWith('|'));
        if (last < 0)
        {
            throw new InvalidOperationException($"THIRD-PARTY.md has no table; add {package} ({licence}) by hand.");
        }

        lines.Insert(last + 1, $"| {package} | {licence} | {purpose} |");
        return string.Join('\n', lines);
    }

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
