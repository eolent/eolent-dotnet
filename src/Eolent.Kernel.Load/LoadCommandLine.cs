using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Kernel.Load;

/// <summary>Where the commands of a load program write, and what they read from their surroundings.</summary>
public sealed class LoadTerminal
{
    /// <summary>Where the answer goes.</summary>
    public TextWriter Output { get; init; } = Console.Out;

    /// <summary>Where a question goes when the answer is JSON, so that <see cref="Output"/> holds the answer only.</summary>
    public TextWriter Questions { get; init; } = Console.Error;

    /// <summary>Where a confirmation is typed.</summary>
    public TextReader Input { get; init; } = Console.In;

    /// <summary>Whether a person can be asked. Without one, a change that needs a yes needs its option.</summary>
    public bool Interactive { get; init; } = !Console.IsInputRedirected && !Console.IsOutputRedirected;

    /// <summary>Reads an environment variable.</summary>
    public Func<string, string?> Variable { get; init; } = Environment.GetEnvironmentVariable;
}

/// <summary>
/// The commands of a load program: <c>plan</c>, <c>duplicates</c>, <c>run</c>, <c>check</c> and <c>close</c> (spec/load.md section 1). The load program of an application builds its services and hands its arguments to
/// <see cref="RunAsync"/>. Exit code 0 done, 1 refused, failed or a check that did not pass, 2 a wrong command line.
/// </summary>
public static class LoadCommandLine
{
    /// <summary>The environment variable that names the tenant, when <c>--tenant</c> does not.</summary>
    public const string TenantVariable = "EOLENT_LOAD_TENANT";

    private const string Usage = """
        plan | duplicates | run | check | close
          [--mapping load/mapping.json] [--tenant <id>] [--folder <folder with table.json files>] [--json] [--dry-run] [--verbose]
          run:   [--overwrite <Module.Entity>]... [--delete-gone] [--confirm-changes] [--reopen] [--history-retention-days <n>]
          plan:  [--history-retention-days <n>]
          close: [--confirm]
        The old database is named by EOLENT_LOAD_SOURCE, the load key by EOLENT_LOAD_KEY (run), the tenant by --tenant or EOLENT_LOAD_TENANT.
        """;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static readonly Dictionary<string, string[]> Options = new(StringComparer.Ordinal)
    {
        ["plan"] = ["history-retention-days"],
        ["duplicates"] = [],
        ["run"] = ["overwrite", "delete-gone", "confirm-changes", "reopen", "history-retention-days"],
        ["check"] = [],
        ["close"] = ["confirm"],
    };

    private sealed record Command(string Name, string Mapping, string? Tenant, string? Folder, bool AsJson, bool DryRun, List<string> Overwrite, HashSet<string> Flags, TimeSpan? HistoryRetention);

    /// <summary>Runs one command line and returns its exit code.</summary>
    public static async Task<int> RunAsync(IServiceProvider services, IReadOnlyList<string> args, LoadTerminal? terminal = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(args);
        terminal ??= new LoadTerminal();
        if (Parse(args, out var problem) is not { } command)
        {
            await terminal.Output.WriteLineAsync(problem + "\n" + Usage).ConfigureAwait(false);
            return 2;
        }

        try
        {
            var (ok, result, text) = await ExecuteAsync(services, command, terminal, cancellationToken).ConfigureAwait(false);
            await terminal.Output.WriteLineAsync(command.AsJson
                ? JsonSerializer.Serialize(new { command = command.Name, ok, dryRun = command.DryRun, result }, Json)
                : text.TrimEnd() + (!command.DryRun ? string.Empty
                    // A failed check takes a pass away, dry run or not.
                    : command.Name == "check" && !ok ? "\nDry run: no report was written, and a pass of an earlier check no longer counts."
                    : "\nDry run: nothing was changed.")).ConfigureAwait(false);
            return ok ? 0 : 1;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The messages of these are written by the tool or name a file; any other can repeat a value.
            var error = exception is LoadRefusedException or LoadFailedException or IOException or UnauthorizedAccessException
                ? exception.Message
                : "The command stopped: " + LoadStopped.Describe(exception);
            var trace = !command.Flags.Contains("verbose") ? null : exception is LoadFailedException failed ? failed.Trace ?? LoadStopped.Trace(failed.InnerException ?? failed) : LoadStopped.Trace(exception);
            await terminal.Output.WriteLineAsync(command.AsJson
                ? JsonSerializer.Serialize(new { command = command.Name, ok = false, dryRun = command.DryRun, error, trace }, Json)
                : "Error: " + error + (trace is null ? string.Empty : "\n" + trace)).ConfigureAwait(false);
            return 1;
        }
    }

    /// <summary>
    /// What a load program says when it cannot start, before any command runs: the message of an error about the program's settings and registrations; of any other, such as one of the database, only its type, the
    /// database's code and what to do. Where it was thrown only with <c>--verbose</c>, without any message.
    /// </summary>
    public static async Task<int> CouldNotStartAsync(Exception exception, IReadOnlyList<string> args, LoadTerminal? terminal = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(args);
        terminal ??= new LoadTerminal();
        var error = "The load program could not start: " + (LoadStopped.IsOfSetup(exception) ? exception.Message : LoadStopped.Describe(exception));
        var trace = args.Contains("--verbose") ? LoadStopped.Trace(exception) : null;
        await terminal.Output.WriteLineAsync(args.Contains("--json")
            ? JsonSerializer.Serialize(new { ok = false, error, trace }, Json)
            : "Error: " + error + (trace is null ? "\nWith --verbose the command also says where it happened." : "\n" + trace)).ConfigureAwait(false);
        return 1;
    }

    private static Command? Parse(IReadOnlyList<string> args, out string problem)
    {
        problem = "give one command";
        if (args.Count == 0 || !Options.TryGetValue(args[0], out var own))
        {
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        var overwrite = new List<string>();
        for (var i = 1; i < args.Count; i++)
        {
            var name = args[i].StartsWith("--", StringComparison.Ordinal) ? args[i][2..] : null;
            if (name is "mapping" or "tenant" or "folder" || (name is "overwrite" or "history-retention-days" && own.Contains(name)))
            {
                if (++i >= args.Count)
                {
                    problem = $"--{name} needs a value";
                    return null;
                }

                if (name == "overwrite")
                {
                    overwrite.Add(args[i]);
                }
                else
                {
                    values[name] = args[i];
                }
            }
            else if (name is "json" or "dry-run" or "verbose" || (name is not null && own.Contains(name)))
            {
                flags.Add(name);
            }
            else
            {
                problem = $"{args[0]} has no \"{args[i]}\"";
                return null;
            }
        }

        TimeSpan? retention = null;
        if (values.TryGetValue("history-retention-days", out var days))
        {
            if (!int.TryParse(days, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count < 1 || count > 36_500)
            {
                problem = "--history-retention-days needs a number of days";
                return null;
            }

            retention = TimeSpan.FromDays(count);
        }

        return new Command(
            args[0], Path.GetFullPath(values.GetValueOrDefault("mapping", Path.Combine("load", "mapping.json"))), values.GetValueOrDefault("tenant"), values.GetValueOrDefault("folder"),
            flags.Contains("json"), flags.Contains("dry-run"), overwrite, flags, retention);
    }

    private static async Task<(bool Ok, object Result, string Text)> ExecuteAsync(IServiceProvider services, Command command, LoadTerminal terminal, CancellationToken cancellationToken)
    {
        if (!File.Exists(command.Mapping))
        {
            throw new LoadRefusedException($"There is no mapping {command.Mapping}.");
        }

        var mapping = LoadMapping.Parse(await File.ReadAllTextAsync(command.Mapping, cancellationToken).ConfigureAwait(false));
        var folder = Path.GetDirectoryName(command.Mapping)!;
        var users = Path.Combine(folder, "users.csv");
        var merge = Path.Combine(folder, "merge.csv");
        var tenant = Tenant(services, command.Tenant ?? terminal.Variable(TenantVariable));
        ILoadSource Source() => command.Folder is { } files ? new FolderLoadSource(files)
            : terminal.Variable(PostgreSqlLoadSource.EnvironmentVariable) is { Length: > 0 } connection ? new PostgreSqlLoadSource(connection)
            : throw new LoadRefusedException($"{PostgreSqlLoadSource.EnvironmentVariable} holds no connection string, and no --folder is given.");

        switch (command.Name)
        {
            case "plan":
            case "run" when command.DryRun:
            {
                var key = terminal.Variable(LoadKey.EnvironmentVariable) is { Length: > 0 } text ? LoadKey.FromBase64(text) : null;
                var plan = await LoadRunner.PlanAsync(services, new LoadPlanRequest { Mapping = mapping, Source = Source(), TenantId = tenant, UsersFile = users, MergeFile = merge, Key = key, HistoryRetention = command.HistoryRetention, MappingFolder = folder }, cancellationToken).ConfigureAwait(false);
                return (plan.Problems.Count == 0, plan, Say(plan));
            }

            case "duplicates":
            {
                var found = await LoadRunner.DuplicatesAsync(services, new LoadDuplicatesRequest { Mapping = mapping, Source = Source(), TenantId = tenant, MergeFile = merge, DryRun = command.DryRun }, cancellationToken).ConfigureAwait(false);
                return (true, found, $"{found.Groups} groups in {merge}, {found.Unconfirmed} of them not confirmed. A group is merged when every row of it says yes under \"confirmed\" and one says yes under \"survivor\".");
            }

            case "run":
            {
                var result = await LoadRunner.RunAsync(
                    services,
                    new LoadRequest
                    {
                        Mapping = mapping,
                        Source = Source(),
                        TenantId = tenant,
                        Key = LoadKey.FromBase64(terminal.Variable(LoadKey.EnvironmentVariable)),
                        UsersFile = users,
                        MergeFile = merge,
                        Overwrite = command.Overwrite,
                        DeleteGone = command.Flags.Contains("delete-gone"),
                        Reopen = command.Flags.Contains("reopen"),
                        HistoryRetention = command.HistoryRetention,
                        MappingFolder = folder,
                        Confirm = (counts, token) => ConfirmAsync(
                            terminal, command.AsJson, command.Flags.Contains("confirm-changes"), $"The run would overwrite {counts.Overwritten} records that were changed in the application and delete {counts.Deleted}{counts.Cases()}.", token),
                    },
                    cancellationToken).ConfigureAwait(false);
                return (true, result, Say(result));
            }

            case "check":
            {
                var accepted = Path.Combine(folder, "accepted.json");
                var reports = Path.Combine(folder, "report");
                var report = await LoadRunner.CheckAsync(
                    services,
                    new LoadCheckRequest
                    {
                        Mapping = mapping,
                        Source = Source(),
                        TenantId = tenant,
                        Accepted = File.Exists(accepted) ? await File.ReadAllTextAsync(accepted, cancellationToken).ConfigureAwait(false) : null,
                        ReportFolder = command.DryRun ? null : reports,
                        Record = !command.DryRun,
                    },
                    cancellationToken).ConfigureAwait(false);
                var passed = report.Verdict == "passed";
                var lines = new List<string> { passed ? "PASSED: the old and the new data agree." : "NOT PASSED: the old and the new data do not agree yet.", report.HoldsIf };
                lines.AddRange(report.Sums.Where(static s => !s.Accepted && s.Difference != "0").Select(static s =>
                    $"  {s.Check}{(s.Group is null ? string.Empty : " " + s.Group)}: old {s.Source}, new {s.Target}, difference {s.Difference}{(s.Merged == "0" ? string.Empty : $" ({s.Merged} of it from merged rows)")}"));
                lines.Add($"  rejected rows not accepted: {report.Rejected.Count(static r => !r.Accepted)}; conflicts not accepted: {report.Conflicts.Count(static c => !c.Accepted)}");
                if (mapping.Checks.Count == 0)
                {
                    lines.Add("The mapping declares no checks of its own: no count and no sum was compared by it.");
                }
                else if (mapping.Entities.Select(static e => e.Target).Except(mapping.Checks.Select(static c => c.Target.Entity), StringComparer.Ordinal).ToList() is { Count: > 0 } uncompared)
                {
                    lines.Add($"No check of the mapping names {string.Join(", ", uncompared)}: no count and no sum of it was compared. Add one to \"checks\".");
                }

                if (!command.DryRun)
                {
                    lines.Add($"The report, which holds personal data: {Path.Combine(reports, "report.html")}");
                }

                // The whole report is in the files; the answer says the verdict and the numbers.
                return (passed, new { report.Verdict, report.HoldsIf, report.Sums, rejected = report.Rejected.Count, conflicts = report.Conflicts.Count, noChecks = mapping.Checks.Count == 0 }, string.Join('\n', lines));
            }

            default:
            {
                await LoadRunner.CloseAsync(
                    services,
                    new LoadCloseRequest
                    {
                        Mapping = mapping,
                        TenantId = tenant,
                        DryRun = command.DryRun,
                        Confirm = token => ConfirmAsync(terminal, command.AsJson, command.Flags.Contains("confirm"), "Closing sets the number series and refuses further runs.", token),
                    },
                    cancellationToken).ConfigureAwait(false);
                return (true, new { closed = !command.DryRun }, command.DryRun ? "The load can be closed." : "The load is closed.");
            }
        }
    }

    private static async Task<bool> ConfirmAsync(LoadTerminal terminal, bool asJson, bool given, string what, CancellationToken cancellationToken)
    {
        if (given)
        {
            return true;
        }

        var asked = asJson ? terminal.Questions : terminal.Output;
        if (!terminal.Interactive)
        {
            await asked.WriteLineAsync(what + " There is no terminal to ask at: pass the option that confirms it, and only with the consent of the owner of the data.").ConfigureAwait(false);
            return false;
        }

        await asked.WriteAsync(what + " Type yes to go on: ").ConfigureAwait(false);
        return (await terminal.Input.ReadLineAsync(cancellationToken).ConfigureAwait(false))?.Trim() == "yes";
    }

    private static Guid Tenant(IServiceProvider services, string? given)
    {
        if (given is not null)
        {
            return Guid.TryParse(given, out var id) ? id : throw new LoadRefusedException($"\"{given}\" is not the id of a tenant.");
        }

        using var scope = services.CreateScope();
        return scope.ServiceProvider.GetService<ITenancyMode>() is { Mode: TenancyMode.SingleTenant, BuiltInTenantId: { } builtIn }
            ? builtIn
            : throw new LoadRefusedException($"Name the tenant with --tenant or {TenantVariable}.");
    }

    // Counts, and a few rows of each kind: all of them are in the JSON.
    private static IEnumerable<string> Grouped(IEnumerable<(string What, string Row)> rows)
        => rows.GroupBy(static r => r.What, static r => r.Row).Select(static g =>
            string.Create(CultureInfo.InvariantCulture, $"  {g.Key}: {g.Count()} ({string.Join(", ", g.Take(3))}{(g.Count() > 3 ? ", ..." : string.Empty)})"));

    private static string Say(LoadPlanReport plan)
    {
        var lines = new List<string> { "Read, nothing written:" };
        lines.AddRange(plan.Entries.Select(static e => $"  {e.Entity} from {e.Table}: {e.Read} rows, {e.Rejected} would be rejected{(e.ForReferred == 0 ? string.Empty : $" ({e.ForReferred} only because a row they refer to is)")}, {e.Merged} merged, {e.LeftOut} left out"));
        Section("Files", plan.Files.Select(static f => $"  {f.Entity} from {f.From}: {f.Read} files, {f.Missing} missing, {f.Outside} outside the folder"));
        Section("History that would be carried", plan.History.Select(static h =>
            $"  {h.Entity} from {h.From}: {h.Read} rows, {h.Rejected} would be rejected, {h.Expired} too old; with values: {(h.Values.Count == 0 ? "none" : string.Join(", ", h.Values))}; only that they changed: {(h.Redacted.Count == 0 ? "none" : string.Join(", ", h.Redacted))}"));
        Section("Would be rejected", Grouped(plan.Rejected.Select(static r => ($"{r.Entity} {r.Field} {r.Code}", r.LegacyId ?? "a row without a key"))));
        Section("Values that only one record may hold, held more than once", plan.Repeated.GroupBy(static r => $"{r.Entity} {string.Join('+', r.Fields)} {r.Code}", StringComparer.Ordinal).Select(static g =>
            $"  {g.Key}: {g.Count()} values ({string.Join("; ", g.Take(3).Select(static r => string.Join(" = ", r.LegacyIds.Take(4)) + (r.LegacyIds.Count > 4 ? " = ..." : string.Empty) + (r.AlreadyThere ? ", held in the application already" : string.Empty)))}{(g.Count() > 3 ? "; ..." : string.Empty)})"));
        if (plan.Repeated.Any(static r => !r.AlreadyThere))
        {
            lines.Add("A run loads only the first of the old rows that share a value.");
        }

        if (plan.Repeated.Any(static r => r.AlreadyThere))
        {
            lines.Add("Where the application holds a value already, a run refuses every old row with it.");
        }

        if (plan.Repeated.Count > 0)
        {
            lines.Add("Refused rows are not loaded as they are: merge old rows that are one thing (a rule in \"merge\", then `duplicates`, then confirm the groups), or map the field so that the values differ.");
        }

        Section("Would be marked", plan.Marked.Select(static m => $"  {m.Entity} {m.Field} {m.Code}: {m.Count}"));
        Section("To look at", Grouped(plan.Listed.Select(static l => ($"{l.Entity} {l.Code}", l.LegacyId))));
        Section("Groups with rows that are not confirmed, which are not merged", plan.UnconfirmedGroups.Select(static g => $"  {g.Entity} {g.Group}: {g.Confirmed} confirmed, {g.Unconfirmed} not"));
        Section("Entities without \"import\": creating their records may call an outside service", plan.NoImport.Select(static e => "  " + e));
        Section("A run would be refused", plan.Problems.Select(static p => "  " + p));
        if (plan.SourceUserCanWrite)
        {
            lines.Add("The user of the old database can write it: give the load a user that only reads.");
        }

        if (plan.NoChecks)
        {
            lines.Add("The mapping declares no checks of its own.");
        }

        lines.Add("The rules of the modules, references the database enforces and unique values that neither the model nor a writer declares show only in a run: rehearse into a database that is thrown away.");
        return string.Join('\n', lines);

        void Section(string title, IEnumerable<string> content)
        {
            var list = content.ToList();
            if (list.Count > 0)
            {
                lines.Add(title + ":");
                lines.AddRange(list);
            }
        }
    }

    private static string Say(LoadResult result)
    {
        var lines = result.Entries.Select(static e =>
            $"{e.Entity} from {e.Table}: {e.Read} read, {e.Created} created, {e.Updated} updated, {e.Unchanged} unchanged, {e.Kept} kept, {e.Merged} merged, {e.Rejected} rejected, {e.LeftOut} left out, {e.Deleted} deleted here, {e.Erased} erased").ToList();
        lines.AddRange(result.History.Select(static h =>
            $"History of {h.Entity} from {h.From}: {h.Read} read, {h.Written} written, {h.Unchanged} unchanged, {h.NotLoaded} of rows not loaded, {h.Deleted} deleted here, {h.Erased} erased, {h.Expired} expired, {h.Rejected} rejected"));
        lines.AddRange(result.Files.Select(static f =>
            $"Files of {f.Entity} from {f.From}: {f.Read} read, {f.Added} added, {f.Unchanged} unchanged, {f.NoFile} without a path, {f.NotLoaded} of rows not loaded, {f.Deleted} deleted here, {f.Erased} erased, {f.Missing} missing, {f.Refused} refused, {f.Rejected} rejected"));
        lines.AddRange(result.Entries.Where(static e => e.GoneAbsent + e.GoneLeftOut > 0).Select(static e =>
            $"{e.Entity} from {e.Table}, old records gone: {e.GoneAbsent} whose old row is no longer there, {e.GoneLeftOut} whose old row is left out"));
        lines.AddRange(result.UnconfirmedGroups.Select(static g => $"Not merged, not every row is confirmed: {g.Entity} {g.Group} ({g.Unconfirmed} of {g.Confirmed + g.Unconfirmed})"));
        lines.Add($"Rejected rows: {result.Rejected.Count}; marked: {result.Marked.Count}; listed: {result.Listed.Count}. Run check for the report.");
        return string.Join('\n', lines);
    }
}
