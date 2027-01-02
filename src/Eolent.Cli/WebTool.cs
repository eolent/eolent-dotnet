using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Eolent.Cli;

/// <summary>
/// <c>@eolent/web</c>, the web project tooling every Eolent command line shares (eolent-react), run through <c>npx</c>
/// (docs/plans/web-delegation.md). It writes the web project, regenerates its typed client and writes an entity's screens
/// from the entity's definition. <c>EOLENT_WEB_PACKAGE</c> names a packed tarball (or another version) to run instead,
/// for a release that is not on npm yet and for CI.
/// </summary>
internal static partial class WebTool
{
    /// <summary>The oldest Node.js the web tooling runs on, as on the Kotlin command line.</summary>
    internal const int NodeMajor = 22;

    /// <summary>The minor version of <see cref="NodeMajor"/>.</summary>
    internal const int NodeMinor = 18;

    /// <summary>The environment the tool reads (<c>EOLENT_WEB_PACKAGE</c>); tests replace it.</summary>
    internal static Func<string, string?> Environment { get; set; } = System.Environment.GetEnvironmentVariable;

    [GeneratedRegex("<EolentVersion>\\s*(?<version>[^<\\s]+)\\s*</EolentVersion>", RegexOptions.CultureInvariant)]
    private static partial Regex EolentVersionElement();

    [GeneratedRegex("^v(?<major>\\d+)\\.(?<minor>\\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex NodeVersion();

    private static bool Windows => OperatingSystem.IsWindows();

    /// <summary>The version of this command line (the one it was released as).</summary>
    internal static string CliVersion
        => typeof(WebTool).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    /// <summary>
    /// The Eolent version of the application in <paramref name="root"/>: <c>EolentVersion</c> of its
    /// <c>Directory.Packages.props</c>, which the kit packages of its web project and <c>@eolent/web</c> carry too. This
    /// command line's own version when there is no such file (a folder that is not an application yet); an empty text when
    /// the file exists but names no version, which <see cref="ProblemAsync"/> reports instead of guessing one.
    /// </summary>
    internal static string ApplicationVersion(string root)
    {
        var props = Path.Combine(root, "Directory.Packages.props");
        if (!File.Exists(props))
        {
            return CliVersion;
        }

        var match = EolentVersionElement().Match(File.ReadAllText(props));
        return match.Success ? match.Groups["version"].Value : string.Empty;
    }

    /// <summary>What <c>npx</c> runs: <c>EOLENT_WEB_PACKAGE</c> when it is set, else <c>@eolent/web@version</c>.</summary>
    internal static string PackageSpec(string version)
        => Environment("EOLENT_WEB_PACKAGE") is { Length: > 0 } package ? package : "@eolent/web@" + version;

    private static readonly string[] Prereleases = ["alpha", "beta", "rc"];

    /// <summary>The first Eolent release that published <c>@eolent/web</c>.</summary>
    internal const string FirstWebVersion = "0.2.0-alpha.5";

    /// <summary>The first @eolent/web that writes a web project behind a proxy (<c>add --auth proxy</c>).</summary>
    internal const string FirstProxyWebVersion = "0.2.0-alpha.7";

    /// <summary>The first @eolent/web whose screens know <c>softDelete</c>; an older one reads the definition and silently writes the screens of a delete that is for good.</summary>
    internal const string FirstSoftDeleteWebVersion = "0.2.0-alpha.18";

    /// <summary>The first @eolent/web with <c>soft-delete</c>, which brings written screens to the soft delete.</summary>
    internal const string FirstSoftDeleteScreensRelease = "0.2.0-alpha.21";

    /// <summary>The first @eolent/web whose list chooses rows (<c>bulk</c> of the definition); an older one ignores it, and its screens are those without it.</summary>
    internal const string FirstBulkWebVersion = "0.2.0-alpha.21";

    /// <summary>Whether @eolent/web of <paramref name="version"/> (or the package of <c>EOLENT_WEB_PACKAGE</c>) writes screens that choose rows.</summary>
    internal static bool ShowsBulk(string version)
        => Environment("EOLENT_WEB_PACKAGE") is { Length: > 0 } || !IsOlder(version, FirstBulkWebVersion);

    /// <summary>The first @eolent/web whose screens show and edit the lines of a record (<c>lines</c> of the definition); an older one ignores them.</summary>
    internal const string FirstLinesWebVersion = "0.2.0-alpha.21";

    /// <summary>Why the screens of a record with lines cannot be written with @eolent/web of <paramref name="version"/> (no <c>EOLENT_WEB_PACKAGE</c>); null when they can.</summary>
    internal static string? LinesProblem(string version)
        => Environment("EOLENT_WEB_PACKAGE") is not { Length: > 0 } && IsOlder(version, FirstLinesWebVersion)
            ? $"--ui of lines writes the record's screens with its lines, and the screens of this application's @eolent/web ({version}) would leave them out: they need {FirstLinesWebVersion} or later. Raise EolentVersion in Directory.Packages.props, or leave out --ui"
            : null;

    /// <summary>The first @eolent/web with <c>import</c>, which puts Import from Excel into written screens.</summary>
    internal const string FirstImportScreensRelease = "0.2.0-alpha.21";

    /// <summary>Whether @eolent/web of <paramref name="version"/> (or the package of <c>EOLENT_WEB_PACKAGE</c>) has <c>import</c>.</summary>
    internal static bool CanAddImportButton(string version)
        => Environment("EOLENT_WEB_PACKAGE") is { Length: > 0 } || !IsOlder(version, FirstImportScreensRelease);

    /// <summary>The first @eolent/web that keeps a long text out of the list and shows it in a textarea.</summary>
    internal const string FirstLongTextWebVersion = "0.2.0-alpha.21";

    /// <summary>Why the screens of the long text <paramref name="field"/> cannot be written with @eolent/web of <paramref name="version"/> (no <c>EOLENT_WEB_PACKAGE</c>); null when they can.</summary>
    internal static string? LongTextProblem(string field, string version)
        => Environment("EOLENT_WEB_PACKAGE") is not { Length: > 0 } && IsOlder(version, FirstLongTextWebVersion)
            ? $"{field} is a long text, and the screens of this application's @eolent/web ({version}) would give the list a column of it: they need {FirstLongTextWebVersion} or later. Raise EolentVersion in Directory.Packages.props, or leave out --ui"
            : null;

    /// <summary>The first @eolent/web that knows the field type <c>json</c>; an older one refuses the definition.</summary>
    internal const string FirstJsonWebVersion = "0.2.0-alpha.21";

    /// <summary>Why the screens of the JSON field <paramref name="field"/> cannot be written with @eolent/web of <paramref name="version"/> (no <c>EOLENT_WEB_PACKAGE</c>); null when they can.</summary>
    internal static string? JsonProblem(string field, string version)
        => CannotShowJson(version)
            ? $"{field} is a JSON field, and the screens of this application's @eolent/web ({version}) cannot show it: they need {FirstJsonWebVersion} or later. Raise EolentVersion in Directory.Packages.props, or leave out --ui"
            : null;

    /// <summary>What the report of a definition with a JSON field says to an application whose @eolent/web cannot read it; null when it can.</summary>
    internal static string? JsonNote(string entity, string version)
        => CannotShowJson(version)
            ? $"the definition of {entity} has a field of the type json, which this application's @eolent/web ({version}) does not know: it writes no screens of {entity} (and leaves its section off other records) until you raise EolentVersion in Directory.Packages.props to {FirstJsonWebVersion} or later"
            : null;

    private static bool CannotShowJson(string version) => Environment("EOLENT_WEB_PACKAGE") is not { Length: > 0 } && IsOlder(version, FirstJsonWebVersion);

    /// <summary>The first @eolent/web that keeps a read-only field out of the forms.</summary>
    internal const string FirstReadOnlyWebVersion = "0.2.0-alpha.21";

    /// <summary>Why the screens of a numbered entity cannot be written with @eolent/web of <paramref name="version"/> (no <c>EOLENT_WEB_PACKAGE</c>); null when they can.</summary>
    internal static string? NumberProblem(string version)
        => Environment("EOLENT_WEB_PACKAGE") is not { Length: > 0 } && IsOlder(version, FirstReadOnlyWebVersion)
            ? $"--number makes a read-only field, and the screens of this application's @eolent/web ({version}) would put it into the create form: they need {FirstReadOnlyWebVersion} or later. Raise EolentVersion in Directory.Packages.props, or leave out --ui"
            : null;

    /// <summary>The first @eolent/web that shows the groups of a definition.</summary>
    internal const string FirstFieldGroupsWebVersion = "0.2.0-alpha.21";

    /// <summary>The first @eolent/web that reads <c>"history": true</c> of a definition; an older one refuses a definition with a property it does not know.</summary>
    internal const string FirstHistoryWebVersion = "0.2.0-alpha.21";

    /// <summary>Why the definition of the screens of <paramref name="version"/> cannot say that an entity has a history (no <c>EOLENT_WEB_PACKAGE</c>); null when it can.</summary>
    internal static string? HistoryProblem(string version)
        => Environment("EOLENT_WEB_PACKAGE") is not { Length: > 0 } && IsOlder(version, FirstHistoryWebVersion)
            ? $"the definition for the web project does not say \"history\": true, because this application's @eolent/web ({version}) cannot show a history: the screens need {FirstHistoryWebVersion} or later. After you raise EolentVersion in Directory.Packages.props, run eolent history add again"
            : null;

    /// <summary>Why the screens with groups of fields cannot be written with @eolent/web of <paramref name="version"/> (no <c>EOLENT_WEB_PACKAGE</c>); null when they can.</summary>
    internal static string? GroupsProblem(string version)
        => Environment("EOLENT_WEB_PACKAGE") is not { Length: > 0 } && IsOlder(version, FirstFieldGroupsWebVersion)
            ? $"group= puts fields into sections of the form, which the screens of this application's @eolent/web ({version}) do not do: they need {FirstFieldGroupsWebVersion} or later. Raise EolentVersion in Directory.Packages.props, or leave out group= or --ui"
            : null;

    /// <summary>
    /// Why the screens of a soft-deleted entity cannot be written with @eolent/web of <paramref name="version"/>: one older than <see cref="FirstSoftDeleteWebVersion"/>, with no <c>EOLENT_WEB_PACKAGE</c>; null when it can.
    /// </summary>
    internal static string? SoftDeleteProblem(string version)
        => Environment("EOLENT_WEB_PACKAGE") is not { Length: > 0 } && IsOlder(version, FirstSoftDeleteWebVersion)
            ? $"this entity is soft-deleted, and the screens of this application's @eolent/web ({version}) would say that a removed record is gone for good: they need {FirstSoftDeleteWebVersion} or later. Raise EolentVersion in Directory.Packages.props, or give --hard-delete, or leave out --ui"
            : null;

    /// <summary>Whether @eolent/web of <paramref name="version"/> (or the package of <c>EOLENT_WEB_PACKAGE</c>) has <c>soft-delete</c>.</summary>
    internal static bool CanConvertScreens(string version)
        => Environment("EOLENT_WEB_PACKAGE") is { Length: > 0 } || !IsOlder(version, FirstSoftDeleteScreensRelease);

    /// <summary>
    /// What stops a web command before anything is written: an application older than <see cref="FirstWebVersion"/> (no <c>@eolent/web</c> of its version exists) unless
    /// <c>EOLENT_WEB_PACKAGE</c> names a package, then a missing or old Node.js. Null when it can run.
    /// </summary>
    internal static async Task<string?> ProblemAsync(Session session, string folder, string version)
    {
        if (VersionProblem(version) is { } versionProblem)
        {
            return versionProblem;
        }

        return await NodeProblemAsync(session, folder).ConfigureAwait(false);
    }

    /// <summary>The version part of <see cref="ProblemAsync"/>: a version that cannot be read, or one older than <see cref="FirstWebVersion"/> with no <c>EOLENT_WEB_PACKAGE</c>; null when it can run.</summary>
    internal static string? VersionProblem(string version)
    {
        if (version.Length == 0)
        {
            return "the web commands run @eolent/web of the application's Eolent version, and Directory.Packages.props names none (no EolentVersion with a value): set EolentVersion there";
        }

        if (Environment("EOLENT_WEB_PACKAGE") is not { Length: > 0 } && IsOlderThanFirstWebVersion(version))
        {
            return $"the web commands run @eolent/web of the application's Eolent version, and {version} is older than {FirstWebVersion}, the first release that has it: raise EolentVersion in Directory.Packages.props to {FirstWebVersion} or later, or set EOLENT_WEB_PACKAGE to an @eolent/web package";
        }

        return null;
    }

    /// <summary>Whether <paramref name="version"/> (SemVer, a prerelease <c>-alpha.N</c> or none) comes before <see cref="FirstWebVersion"/>; a version that cannot be read is not judged.</summary>
    internal static bool IsOlderThanFirstWebVersion(string version) => IsOlder(version, FirstWebVersion);

    /// <summary>
    /// Why the web project cannot be written behind a proxy with @eolent/web of <paramref name="version"/>: an @eolent/web older than <see cref="FirstProxyWebVersion"/>, with no <c>EOLENT_WEB_PACKAGE</c>; null when it can.
    /// Asked before anything is written, so a command never stops half-way at the web step.
    /// </summary>
    internal static string? ProxyProblem(string version)
        => Environment("EOLENT_WEB_PACKAGE") is not { Length: > 0 } && IsOlder(version, FirstProxyWebVersion)
            ? $"--auth proxy needs @eolent/web {FirstProxyWebVersion} or later, and the application's Eolent version is {version}: raise EolentVersion in Directory.Packages.props (with eolent new, --eolentVersion), or set EOLENT_WEB_PACKAGE to an @eolent/web package that has it"
            : null;

    /// <summary>Whether <paramref name="version"/> comes before <paramref name="threshold"/> (SemVer, a prerelease <c>-alpha.N</c>, <c>-beta.N</c>, <c>-rc.N</c> or none); a version that cannot be read is not judged.</summary>
    internal static bool IsOlder(string version, string threshold)
    {
        static (int[] Core, int Pre)? Parse(string text)
        {
            var parts = text.Split('-', 2);
            var core = parts[0].Split('.');
            if (core.Length != 3 || !core.All(static c => int.TryParse(c, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)))
            {
                return null;
            }

            var numbers = core.Select(static c => int.Parse(c, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            if (parts.Length == 1)
            {
                return (numbers, int.MaxValue);
            }

            // A prerelease is -alpha.N, -beta.N or -rc.N (ADR 0004): alpha before beta before rc before the release.
            var pre = parts[1].Split('.');
            var rank = pre.Length == 2 ? Array.IndexOf(Prereleases, pre[0]) : -1;
            return rank >= 0 && int.TryParse(pre[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n < 1_000_000
                ? (numbers, (rank * 1_000_000) + n)
                : null;
        }

        if (Parse(version) is not { } given || Parse(threshold) is not { } first)
        {
            return false;
        }

        for (var i = 0; i < 3; i++)
        {
            if (given.Core[i] != first.Core[i])
            {
                return given.Core[i] < first.Core[i];
            }
        }

        return given.Pre < first.Pre;
    }

    /// <summary>Null when Node.js is there and new enough, else what to do about it (the message of the Kotlin command line).</summary>
    internal static async Task<string?> NodeProblemAsync(Session session, string folder)
    {
        ArgumentNullException.ThrowIfNull(session);
        var (exit, output) = await session.CaptureAsync(folder, Windows ? "node.exe" : "node", "--version").ConfigureAwait(false);
        var version = NodeVersion().Match(output.Trim());
        if (exit != 0 || !version.Success)
        {
            return $"the web project needs Node.js {NodeMajor}.{NodeMinor} or newer, and node was not found: install it (nodejs.org) and run again";
        }

        var major = int.Parse(version.Groups["major"].Value, System.Globalization.CultureInfo.InvariantCulture);
        var minor = int.Parse(version.Groups["minor"].Value, System.Globalization.CultureInfo.InvariantCulture);
        return major > NodeMajor || (major == NodeMajor && minor >= NodeMinor)
            ? null
            : $"the web project needs Node.js {NodeMajor}.{NodeMinor} or newer; node is {output.Trim()}";
    }

    /// <summary>
    /// Runs <c>eolent-web &lt;command&gt;</c> with <c>--json</c> in <paramref name="folder"/>: a <c>run</c> step for it, then
    /// the steps it reports; its error fails the session. In a dry run the step is planned and nothing runs.
    /// </summary>
    internal static async Task<bool> RunAsync(Session session, string folder, string version, string command, params string[] arguments)
    {
        ArgumentNullException.ThrowIfNull(session);
        var package = PackageSpec(version);
        var target = $"eolent-web {command} ({package})";
        if (session.DryRun)
        {
            session.Record(new ReportStep("run", target, "planned"));
            return true;
        }

        string[] line = ["--yes", "--package", package, "eolent-web", command, .. arguments, "--json"];
        var (exit, output) = await session.CaptureAsync(folder, Windows ? "npx.cmd" : "npx", line).ConfigureAwait(false);
        var report = Report(output);
        // A report that says ok from a process that then failed is a failure too: the exit code decides as much as the report.
        string? error = report switch
        {
            null => $"eolent-web {command} did not answer (exit code {exit}): {Tail(output)}",
            { Ok: false } => report.Error ?? $"eolent-web {command} failed",
            // 3: done, and some files were left for a hand merge; their steps say which.
            _ when exit is not (0 or 3) => $"eolent-web {command} reported success but exited with code {exit}: {Tail(output)}",
            _ => null,
        };
        session.Record(new ReportStep("run", target, error is null ? "done" : "failed", error));
        foreach (var step in report?.Steps ?? [])
        {
            session.Record(step);
        }

        // Of the tool's next steps only the words it could not translate are passed on, and only after a run that succeeded: the others this command says itself.
        foreach (var next in (error is null ? report?.Next ?? [] : []).Where(static next => next.Contains("toTranslate", StringComparison.Ordinal)))
        {
            session.Next.Add(next);
        }

        if (error is not null)
        {
            session.Fail(error);
        }

        return error is null;
    }

    private sealed record ToolReport(bool Ok, string? Error, IReadOnlyList<ReportStep> Steps, IReadOnlyList<string> Next);

    // The JSON report is the first value on stdout; the runner gives stdout and then stderr as one text, so the value is read from its first brace and whatever follows it is ignored.
    private static ToolReport? Report(string output)
    {
        var start = output.IndexOf('{', StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(output[start..]), new JsonReaderOptions { AllowTrailingCommas = false });
        if (!JsonDocument.TryParseValue(ref reader, out var document))
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ok", out var ok) || ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return null;
            }

            var steps = root.TryGetProperty("steps", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(static s => new ReportStep(
                    Text(s, "action") ?? "run",
                    Text(s, "target") ?? string.Empty,
                    Text(s, "status") ?? "done",
                    Text(s, "detail"))).ToList()
                : [];
            var next = root.TryGetProperty("next", out var lines) && lines.ValueKind == JsonValueKind.Array
                ? lines.EnumerateArray().Where(static l => l.ValueKind == JsonValueKind.String).Select(static l => l.GetString()!).ToList()
                : [];
            return new ToolReport(ok.GetBoolean(), Text(root, "error"), steps, next);
        }
    }

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Tail(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length == 0 ? "no output" : trimmed.Length <= 600 ? trimmed : trimmed[^600..];
    }
}
