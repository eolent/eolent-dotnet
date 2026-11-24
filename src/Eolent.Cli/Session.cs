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

        if (!DryRun)
        {
            File.WriteAllText(path, updated);
        }

        _steps.Add(new ReportStep("edit", path, DryRun ? "planned" : "done", description));
        return true;
    }

    public Report ToReport(string command) => new(command, !Failed, DryRun, _steps, Error);
}
