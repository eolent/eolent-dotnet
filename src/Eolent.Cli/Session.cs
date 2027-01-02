using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Eolent.Cli;

/// <summary>What one command run does: it records the steps, and with <c>--dry-run</c> it plans them instead of doing them.</summary>
internal sealed class Session(IProcessRunner runner, string workingDirectory, bool dryRun)
{
    private readonly List<ReportStep> _steps = [];

    public string WorkingDirectory { get; } = workingDirectory;

    public bool DryRun { get; } = dryRun;

    public string? Error { get; private set; }

    public bool Failed => Error is not null;

    public IReadOnlyList<ReportStep> Steps => _steps;

    public void Fail(string message) => Error ??= message;

    public void Hint(string hint) => Error = Error is null ? null : Error + " " + hint;

    public void Skip(string action, string target, string detail) => _steps.Add(new ReportStep(action, target, "skipped", detail));

    /// <summary>Records a step that another tool reported (the steps of <c>eolent-web</c>).</summary>
    public void Record(ReportStep step) => _steps.Add(step);

    /// <summary>Takes back the steps after the first <paramref name="count"/>: of a transaction that was rolled back and is tried again.</summary>
    public void Forget(int count) => _steps.RemoveRange(count, _steps.Count - count);

    /// <summary>Runs a program for its answer and records nothing: the caller decides what the answer means (a version check, a tool's JSON report).</summary>
    public Task<(int ExitCode, string Output)> CaptureAsync(string folder, string file, params string[] arguments) => runner.RunAsync(file, arguments, folder);

    /// <summary>Runs a command line (or plans it).</summary>
    public async Task<bool> RunAsync(string folder, string file, params string[] arguments)
    {
        var line = file + " " + string.Join(' ', arguments.Select(static a => a.Contains(' ', StringComparison.Ordinal) ? "\"" + a + "\"" : a));
        if (DryRun)
        {
            _steps.Add(new ReportStep("run", line, "planned"));
            return true;
        }

        var (exit, output) = await runner.RunAsync(file, arguments, folder).ConfigureAwait(false);
        if (exit == 0)
        {
            _steps.Add(new ReportStep("run", line, "done"));
            return true;
        }

        _steps.Add(new ReportStep("run", line, "failed", output));
        Fail($"`{line}` failed (exit code {exit}).");
        return false;
    }

    /// <summary>
    /// Runs a command line with extra environment variables. A non-zero exit whose output contains <paramref name="expected"/> counts as done: the manifest test of a module fails by design when it has rewritten
    /// <c>module.json</c>, and that is what the caller asked for.
    /// </summary>
    public Task<bool> RunExpectingAsync(string folder, string file, IReadOnlyDictionary<string, string> environment, string expected, params string[] arguments)
        => RunWithEnvironmentAsync(folder, file, environment, expected, arguments);

    /// <summary>Runs a command line with extra environment variables (or plans it); only a zero exit is done.</summary>
    public Task<bool> RunWithEnvironmentAsync(string folder, string file, IReadOnlyDictionary<string, string> environment, params string[] arguments)
        => RunWithEnvironmentAsync(folder, file, environment, null, arguments);

    private async Task<bool> RunWithEnvironmentAsync(string folder, string file, IReadOnlyDictionary<string, string> environment, string? expected, string[] arguments)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var line = string.Join(' ', environment.Select(static e => e.Key + "=" + e.Value)) + " " + file + " " + string.Join(' ', arguments.Select(static a => a.Contains(' ', StringComparison.Ordinal) ? "\"" + a + "\"" : a));
        if (DryRun)
        {
            _steps.Add(new ReportStep("run", line, "planned"));
            return true;
        }

        var (exit, output) = await runner.RunAsync(file, arguments, folder, environment).ConfigureAwait(false);
        if (exit == 0 || (expected is not null && output.Contains(expected, StringComparison.Ordinal)))
        {
            _steps.Add(new ReportStep("run", line, "done"));
            return true;
        }

        _steps.Add(new ReportStep("run", line, "failed", output));
        Fail($"`{line}` failed (exit code {exit}).");
        return false;
    }

    /// <summary>The outcome of writing a new file.</summary>
    public enum FileOutcome
    {
        /// <summary>The file was written (or would be, in a dry run).</summary>
        Created,

        /// <summary>The file exists with the same text.</summary>
        Same,

        /// <summary>The file exists with other text; nothing was written.</summary>
        Differs,
    }

    /// <summary>Whether a file exists with other text than <paramref name="text"/>.</summary>
    public static bool Differs(string path, string text) => File.Exists(path) && File.ReadAllText(path) != Normalize(path, text);

    /// <summary>
    /// The text as the command line writes it: a C# file has its usings in the order <c>dotnet format</c> asks for (<see cref="CSharpUsings"/>), so that everything the command line writes or edits passes
    /// <c>dotnet format --verify-no-changes</c> whatever the application's prefix is.
    /// </summary>
    public static string Normalize(string path, string text)
        => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ? CSharpUsings.Sort(text) : text;

    /// <summary>Writes a file that does not exist yet; one that exists is never overwritten.</summary>
    public FileOutcome WriteFile(string path, string text)
    {
        text = Normalize(path, text);
        if (File.Exists(path))
        {
            if (File.ReadAllText(path) == text)
            {
                Skip("create", path, "already so");
                return FileOutcome.Same;
            }

            _steps.Add(new ReportStep("create", path, "failed", "the file exists with another text"));
            return FileOutcome.Differs;
        }

        if (!DryRun)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        _steps.Add(new ReportStep("create", path, DryRun ? "planned" : "done"));
        return FileOutcome.Created;
    }

    /// <summary>Writes a file over one that this run has just written (the template's), or plans to (in a dry run it does not exist yet).</summary>
    public void ReplaceFile(string path, string text, string description)
    {
        text = Normalize(path, text);
        if (!DryRun)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        _steps.Add(new ReportStep("replace", path, DryRun ? "planned" : "done", description));
    }

    /// <summary>Changes a file with a function from the old text to the new; no change means the step was already done.</summary>
    public bool Edit(string path, string description, Func<string, string> change)
    {
        var text = File.ReadAllText(path);
        string updated;
        try
        {
            updated = change(text);
        }
        catch (InvalidOperationException exception)
        {
            _steps.Add(new ReportStep("edit", path, "failed", exception.Message));
            Fail($"{path}: {exception.Message}");
            return false;
        }

        if (updated == text)
        {
            Skip("edit", path, description + ": already so");
            return true;
        }

        updated = Normalize(path, updated);

        if (!DryRun)
        {
            File.WriteAllText(path, updated);
        }

        _steps.Add(new ReportStep("edit", path, DryRun ? "planned" : "done", description));
        return true;
    }

    /// <summary>Whether a step has written or changed a file (or would, in a dry run).</summary>
    public bool ChangedFiles => _steps.Exists(static s => s.Action is "create" or "edit" or "replace" && s.Status is "done" or "planned");

    public List<string> Next { get; } = [];

    /// <summary>What a command could not fill in.</summary>
    public List<string> Gaps { get; } = [];

    /// <summary>A step that the command did itself (or plans to).</summary>
    public void Record(string action, string target, string detail) => _steps.Add(new ReportStep(action, target, DryRun ? "planned" : "done", detail));

    public Report ToReport(string command) => new(command, !Failed, DryRun, _steps, Error, Next.Count == 0 ? null : Next)
    {
        Data = Gaps.Count == 0 ? null : Gaps.Select(static (gap, i) => (gap, i)).ToDictionary(static g => "gap" + (g.i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), static g => g.gap),
    };
}
