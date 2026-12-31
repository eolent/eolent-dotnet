using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Cli.Db;
using Npgsql;

namespace Eolent.Cli;

/// <summary>
/// <c>eolent db adopt</c>: shows the adoption or rollback script of a module and, with <c>--apply</c> and the name of the database typed, runs it. It runs only statements that it can make again from the database as
/// it is now and the report, so a script that was edited, or a database that changed since the import, is refused.
/// </summary>
public sealed partial class CliApp
{
    private const int TransactionAttempts = 240;

    private static readonly JsonSerializerOptions AppliedJson = new(JsonSerializerDefaults.Web) { WriteIndented = true, NewLine = "\n" };

    /// <summary>One run of a script, as <c>import/&lt;Module&gt;.applied.json</c> keeps it.</summary>
    private sealed record AppliedScript(string Script, DateTimeOffset At, string Server, string Database, string Hash, string Outcome, string CliVersion);

    private sealed record AdoptionTarget(DbSchema Schema, List<ScriptStep> Steps);

    private async Task<string?> DbAdoptAsync(Session session, Args args)
    {
        var problem = Check(args, ["module", "apply", "rollback", "window", "connection", "database", "driver"], 2);
        if (problem is not null)
        {
            return problem;
        }

        var module = args.Get("module");
        if (module is null || !PascalName().IsMatch(module))
        {
            return "give --module, starting with a capital letter (letters and digits only)";
        }

        if (args.Flag("rollback") && args.Flag("window"))
        {
            return "--rollback and --window are two scripts: run one at a time";
        }

        var variable = args.Get("connection") ?? DefaultConnectionVariable;
        if (!VariableName().IsMatch(variable))
        {
            return "--connection is the name of an environment variable that holds the connection string, never the connection string itself (it would stay in the shell history)";
        }

        var script = args.Flag("rollback") ? "rollback" : args.Flag("window") ? "adopt-window" : "adopt";
        var folder = Path.Combine(session.WorkingDirectory, "import");
        var reportFile = Path.Combine(folder, module + ".import.json");
        if (!File.Exists(reportFile))
        {
            session.Fail($"there is no {reportFile}: run eolent db import --module {module} first");
            return null;
        }

        var environment = hosting ?? new Hosting.HostingEnvironment();
        var connectionString = environment.Variable(variable);
        try
        {
            var reportText = await File.ReadAllTextAsync(reportFile).ConfigureAwait(false);
            var report = ImportReport.Parse(reportText, reportFile);
            var kind = report.Database == "sqlserver" ? DbKind.SqlServer : DbKind.PostgreSql;
            if (script == "adopt-window" && kind == DbKind.PostgreSql)
            {
                session.Fail("on PostgreSQL no step needs a maintenance window: there is no such script");
                return null;
            }

            var file = Path.Combine(folder, $"{module}.{script}.{report.Database}.sql");
            if (!File.Exists(file))
            {
                session.Fail($"there is no {file}: run eolent db import --module {module} again");
                return null;
            }

            var open = report.Compatibility.Where(q => q.Answer != "safe").ToList();
            if (script != "rollback" && open.Count > 0)
            {
                session.Fail($"the other application is not known to stand what the script adds (compatibility in {reportFile}):\n  " + string.Join("\n  ", open.Select(q => $"{q.Id} [{q.Answer ?? "no answer"}] {q.Question}")));
                return null;
            }

            // What can be told without the database is told first: the connection string is asked for only when there is something to run.
            var written = AdoptionScripts.Parse(await File.ReadAllTextAsync(file).ConfigureAwait(false));
            if (written.Count == 0)
            {
                session.Skip("run", file, "it has no statement: there is nothing to do");
                return null;
            }

            DbProviderFactory? driver = null;
            if (kind == DbKind.SqlServer)
            {
                var host = args.Get("driver") is { } given ? Path.GetFullPath(given, session.WorkingDirectory)
                    : SqlServerDriver.Find(session.WorkingDirectory) ?? throw new ImportException("no built application here has the SQL Server driver: " + SqlServerDriver.HowTo);
                driver = SqlServerDriver.Load(host);
            }

            if (string.IsNullOrEmpty(connectionString))
            {
                connectionString = environment.ReadSecret(variable + " (the connection string)");
            }

            if (string.IsNullOrEmpty(connectionString))
            {
                throw new ImportException($"set the environment variable {variable} to the connection string");
            }

            // What the script is made of now, from the database and the report: the file has to say the same.
            async Task<AdoptionTarget?> MatchAsync()
            {
                // Only the tables that the module imports: another table that the schema got since is not a reason to refuse, and least of all the rollback.
                var taken = report.Tables.Where(static t => t.Decision == "import").Select(static t => t.Table).ToList();
                PlanInput Input(DbSchema read) => new(module, read, [.. taken.Where(name => read.Tables.Exists(t => t.Name == name))], ImportReport.Parse(reportText, reportFile), null, Earlier(folder, module, read));
                var (schema, now) = await ReadAndPlanAsync(kind, driver, connectionString, report.Schema, Input).ConfigureAwait(false);
                var changes = SchemaChanges.Compare(report, now, generated: false, importedOnly: true);
                if (changes.Count > 0)
                {
                    session.Fail($"the database changed since the import, so nothing is run; run eolent db import --module {module} again:\n" + SchemaChanges.Lines(changes).TrimEnd());
                    return null;
                }

                var scripts = AdoptionScripts.Generate(now, schema);
                var made = AdoptionScripts.Parse(script == "rollback" ? scripts.Rollback : script == "adopt-window" ? scripts.Window ?? "" : scripts.Adopt);
                if (!made.Select(static s => s.Sql).SequenceEqual(written.Select(static s => s.Sql), StringComparer.Ordinal))
                {
                    session.Fail($"{file} is not the script that the database and the report make now (one of them changed, or the file was edited), so nothing is run; run eolent db import --module {module} again");
                    return null;
                }

                return new AdoptionTarget(schema, made);
            }

            if (await MatchAsync().ConfigureAwait(false) is not { } target)
            {
                return null;
            }

            await using DbConnection connection = kind == DbKind.PostgreSql ? new NpgsqlConnection() : driver!.CreateConnection()!;
            connection.ConnectionString = connectionString;
            await connection.OpenAsync().ConfigureAwait(false);
            var (server, database) = (connection.DataSource, connection.Database);
            // One transaction where the engine can: not for the adoption, whose fill commits as it goes and whose index is built while writes go on.
            var together = script != "adopt";

            await environment.Prompt.WriteLineAsync($"{file}\nServer: {server} ({report.Database} {target.Schema.ServerVersion})\nDatabase: {database}\n{(together ? "In one transaction: all of it or nothing." : "Statement by statement, each on its own; it can be run again after a stop.")}\n").ConfigureAwait(false);
            for (var i = 0; i < target.Steps.Count; i++)
            {
                await environment.Prompt.WriteLineAsync($"-- step {(i + 1).ToString(CultureInfo.InvariantCulture)}: {target.Steps[i].Title}\n{target.Steps[i].Sql}\n").ConfigureAwait(false);
            }

            var where = $"{database} on {server}";
            if (!args.Flag("apply") || session.DryRun)
            {
                foreach (var step in target.Steps)
                {
                    session.Record(new ReportStep("run", step.Title, "planned"));
                }

                session.Next.Add($"nothing was run; `eolent db adopt --module {module}{(script == "adopt" ? "" : script == "rollback" ? " --rollback" : " --window")} --apply` runs these statements on the database {where}");
                return null;
            }

            var typed = args.Get("database") ?? environment.Ask($"Type the name of the database to run these {target.Steps.Count} statements on {server}: ");
            if (typed is null)
            {
                session.Fail($"there is no terminal to ask at: give --database <name of the database> to run the statements on {where}");
                return null;
            }

            if (!string.Equals(typed.Trim(), database, StringComparison.Ordinal))
            {
                session.Fail($"the name that was given is not the name of the database ({database}): nothing was run");
                return null;
            }

            // A person may have read for a long while: the database is looked at once more.
            if (await MatchAsync().ConfigureAwait(false) is null)
            {
                return null;
            }

            if (connection is NpgsqlConnection postgres)
            {
                postgres.Notice += (_, notice) => environment.Prompt.WriteLine(notice.Notice.MessageText);
            }

            var outcome = "failed";
            try
            {
                if (together)
                {
                    await RunTogetherAsync(session, connection, kind, target).ConfigureAwait(false);
                }
                else
                {
                    foreach (var step in target.Steps)
                    {
                        await RunStepAsync(session, connection, null, step).ConfigureAwait(false);
                    }
                }

                outcome = "applied";
            }
            catch (DbException exception)
            {
                // The record is a file of the project: the database's message can quote values of rows, so only its code goes in.
                outcome = exception.SqlState is { } state ? $"failed (SQL state {state})" : "failed";
                session.Fail(Scrub(exception.Message, connectionString) + (together ? "\nThe transaction was rolled back: nothing of the script is applied." : "\nThe statements before it are applied; the script can be run again."));
            }
            finally
            {
                await RecordAppliedAsync(session, Path.Combine(folder, module + ".applied.json"),
                    new AppliedScript(script, environment.Now(), server, database, GeneratedRecord.Hash(string.Join('\n', target.Steps.Select(static s => s.Sql))), outcome, WebTool.CliVersion)).ConfigureAwait(false);
            }

            var window = Path.Combine(folder, $"{module}.adopt-window.{report.Database}.sql");
            if (!session.Failed && script == "adopt" && File.Exists(window) && AdoptionScripts.Parse(await File.ReadAllTextAsync(window).ConfigureAwait(false)).Count > 0)
            {
                session.Next.Add($"`eolent db adopt --module {module} --window --apply` adds what blocks the tables: run it in a maintenance window");
            }
        }
        catch (ImportException exception)
        {
            session.Fail(Scrub(exception.Message, connectionString, keepDatabase: true));
        }
        catch (Exception exception) when (exception is DbException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or TimeoutException or System.Net.Sockets.SocketException or FormatException or NotSupportedException or KeyNotFoundException)
        {
            session.Fail(exception is ArgumentException or FormatException or KeyNotFoundException or NotSupportedException
                ? $"the connection string in {variable} is not one the driver understands"
                : "the database could not be reached: " + Scrub(exception.Message, connectionString));
        }

        return null;
    }

    private static async Task<object?> CommandAsync(DbConnection connection, DbTransaction? transaction, string sql)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        // A fill or an index of a large table takes as long as it takes.
        command.CommandTimeout = 0;
        return await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task RunStepAsync(Session session, DbConnection connection, DbTransaction? transaction, ScriptStep step)
    {
        try
        {
            await CommandAsync(connection, transaction, step.Sql).ConfigureAwait(false);
        }
        catch (DbException)
        {
            session.Record(new ReportStep("run", step.Title, "failed"));
            throw;
        }

        session.Record(new ReportStep("run", step.Title, "done"));
    }

    // All the tables are locked first, with a short wait, and the locks are given back and asked for again when one is not got: the script then never holds one table while it waits for another.
    private static async Task RunTogetherAsync(Session session, DbConnection connection, DbKind kind, AdoptionTarget target)
    {
        var tables = target.Schema.Tables.Select(static t => t.Name).Where(name => target.Steps.Exists(s => s.Title.StartsWith(name + ":", StringComparison.Ordinal))).Order(StringComparer.Ordinal).ToList();
        var postgres = kind == DbKind.PostgreSql;
        string Quote(string name) => postgres ? "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";
        for (var attempt = 1; ; attempt++)
        {
            var before = session.Steps.Count;
            await using var transaction = await connection.BeginTransactionAsync().ConfigureAwait(false);
            try
            {
                await CommandAsync(connection, transaction, postgres ? $"SET LOCAL lock_timeout = {AdoptionScripts.LockTimeoutMilliseconds}" : $"SET LOCK_TIMEOUT {AdoptionScripts.LockTimeoutMilliseconds}").ConfigureAwait(false);
                foreach (var table in tables)
                {
                    var name = Quote(target.Schema.Schema) + "." + Quote(table);
                    await CommandAsync(connection, transaction, postgres ? $"LOCK TABLE {name} IN ACCESS EXCLUSIVE MODE" : $"SELECT TOP (1) 1 FROM {name} WITH (TABLOCKX, HOLDLOCK)").ConfigureAwait(false);
                }

                foreach (var step in target.Steps)
                {
                    await RunStepAsync(session, connection, transaction, step).ConfigureAwait(false);
                }

                await transaction.CommitAsync().ConfigureAwait(false);
                return;
            }
            catch (DbException exception) when (attempt < TransactionAttempts && LockNotGot(exception) && session.Steps.Skip(before).All(static s => s.Status != "done"))
            {
                await transaction.RollbackAsync().ConfigureAwait(false);
                session.Forget(before);
                await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
        }
    }

    // PostgreSQL: lock_not_available and deadlock_detected; SQL Server: errors 1222 and 1205 (its driver is loaded from the application, so the number is read by name).
    private static bool LockNotGot(DbException exception)
        => exception.SqlState is "55P03" or "40P01" || exception.GetType().GetProperty("Number")?.GetValue(exception) is 1222 or 1205;

    private static async Task RecordAppliedAsync(Session session, string file, AppliedScript applied)
    {
        List<AppliedScript> all = [];
        if (File.Exists(file))
        {
            try
            {
                all = JsonSerializer.Deserialize<List<AppliedScript>>(await File.ReadAllTextAsync(file).ConfigureAwait(false), AppliedJson) ?? [];
            }
            catch (JsonException)
            {
                session.Skip("replace", file, "it cannot be read, so it is left as it is; this run is not recorded in it");
                return;
            }
        }

        all.Add(applied);
        WriteOutput(session, file, JsonSerializer.Serialize(all, AppliedJson) + "\n");
    }
}
