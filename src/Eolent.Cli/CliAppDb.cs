using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Cli.Db;
using Npgsql;

namespace Eolent.Cli;

/// <summary><c>eolent db import</c>: reads an existing database, writes the report and the scripts and says what changed since the last time. It never changes the database.</summary>
public sealed partial class CliApp
{
    private const string DefaultConnectionVariable = "EOLENT_DB_CONNECTION";

    private static readonly JsonSerializerOptions DescriptionJson = new(JsonSerializerDefaults.Web) { AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip };

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex VariableName();

    private async Task<string?> DbImportAsync(Session session, Args args)
    {
        var problem = Check(args, ["connection", "provider", "schema", "tables", "module", "describe", "driver", "generate", "prefix", "external", "host", "ui", "web", "for-load"], 2);
        if (problem is not null)
        {
            return problem;
        }

        var module = args.Get("module");
        if (module is null || !PascalName().IsMatch(module))
        {
            return "give --module, starting with a capital letter (letters and digits only)";
        }

        if (!args.Flag("generate") && (args.Get("ui") ?? args.Get("web")) is not null)
        {
            return "--ui and --web write the screens of a generated module: use them with --generate";
        }

        if (args.Flag("generate") && args.Flag("for-load"))
        {
            return "--generate makes a module over the old tables, --for-load reads for a load into an application of its own: give one";
        }

        if (args.Flag("generate"))
        {
            return await DbGenerateAsync(session, args, module).ConfigureAwait(false);
        }

        if (args.Get("prefix") is not null || args.Get("external") is not null || args.Get("host") is not null)
        {
            return "--prefix, --external and --host are of --generate";
        }

        var provider = args.Get("provider") ?? "postgresql";
        if (provider is not ("postgresql" or "sqlserver"))
        {
            return "--provider is postgresql or sqlserver";
        }

        // Whatever was given is not repeated in the message: it may be a connection string.
        var variable = args.Get("connection") ?? DefaultConnectionVariable;
        if (!VariableName().IsMatch(variable))
        {
            return "--connection is the name of an environment variable that holds the connection string, never the connection string itself (it would stay in the shell history)";
        }

        var kind = provider == "postgresql" ? DbKind.PostgreSql : DbKind.SqlServer;
        var environment = hosting ?? new Hosting.HostingEnvironment();
        var connectionString = environment.Variable(variable);
        try
        {
            var folder = Path.Combine(session.WorkingDirectory, "import");
            var file = Path.Combine(folder, module + ".import.json");
            var previous = File.Exists(file) ? await File.ReadAllTextAsync(file).ConfigureAwait(false) : null;
            var earlierReport = previous is null ? null : ImportReport.Parse(previous, file);
            var description = args.Get("describe") is { } describe ? ReadDescription(Path.GetFullPath(describe, session.WorkingDirectory)) : null;
            var schemaName = args.Get("schema") ?? earlierReport?.Schema ?? (kind == DbKind.PostgreSql ? "public" : "dbo");
            var chosen = args.Get("tables")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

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

            // The merge changes the earlier report it is given, so each plan reads it anew.
            PlanInput Input(DbSchema read) => new(module, read, chosen, previous is null ? null : ImportReport.Parse(previous, file), description, Earlier(folder, module, read), Modules(folder));
            var (schema, report) = await ReadAndPlanAsync(kind, driver, connectionString, schemaName, Input).ConfigureAwait(false);
            ReferenceEnforcement.Mark(report, schema);
            WriteOutput(session, file, report.ToJson());
            var forLoad = args.Flag("for-load");
            WriteOutput(session, Path.Combine(folder, module + ".import.md"), ImportMarkdown.Render(report, forLoad));
            if (forLoad)
            {
                // A load writes into the application's own tables: nothing is adopted, so there is no script and no question about the other application.
                if (!session.Failed)
                {
                    session.Next.Add(session.DryRun
                        ? "run the command without --dry-run to write these files"
                        : $"answer what is open in import/{module}.import.md (edit import/{module}.import.json), then `eolent load add`");
                }

                return null;
            }

            NameUnreachable(session, report);
            var stops = await NameChangesAsync(session, folder, module, earlierReport, report).ConfigureAwait(false);
            var scripts = AdoptionScripts.Generate(report, schema);
            string Script(string kindOfScript) => Path.Combine(folder, $"{module}.{kindOfScript}.{provider}.sql");
            WriteOutput(session, Script("adopt"), scripts.Adopt);
            var window = Script("adopt-window");
            if (scripts.Window is not null || File.Exists(window))
            {
                // A window script of an earlier run is not left behind with steps that are no longer wanted.
                WriteOutput(session, window, scripts.Window ?? "-- No step needs a maintenance window.\n");
            }

            var rollback = Script("rollback");
            if (AdoptionScripts.Parse(scripts.Rollback).Count == 0 && File.Exists(rollback) && AdoptionScripts.Parse(File.ReadAllText(rollback)).Count > 0)
            {
                session.Skip("replace", rollback, "kept: it removes what an earlier adoption added, and the new one would remove nothing");
            }
            else
            {
                WriteOutput(session, rollback, scripts.Rollback);
            }

            if (!session.Failed)
            {
                session.Next.Add(session.DryRun
                    ? "run the command without --dry-run to write these files"
                    : ImportModel.Open(report).Count > 0
                        ? $"answer what is open in import/{module}.import.md (edit import/{module}.import.json), then run the command again"
                        : $"`eolent db import --module {module} --generate` writes the module; what is left to answer in import/{module}.import.md is needed only to switch writing on, to name codes or to show a key as a number");
            }

            if (stops > 0)
            {
                session.Fail($"{stops} change(s) of the database stop the generated code (import/{module}.changes.md); {(session.DryRun ? "nothing is written (--dry-run)" : "the report and the scripts are written")}. `eolent db import --module {module} --generate` changes the files that nobody changed");
            }
        }
        catch (ImportException exception)
        {
            session.Fail(Scrub(exception.Message, connectionString, keepDatabase: true));
        }
        catch (Exception exception) when (exception is DbException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or TimeoutException or System.Net.Sockets.SocketException or FormatException or NotSupportedException or KeyNotFoundException)
        {
            // The message of a driver about a connection string can quote a part of it, so a message about the string is not passed on at all.
            session.Fail(exception is ArgumentException or FormatException or KeyNotFoundException or NotSupportedException
                ? $"the connection string in {variable} is not one the {provider} driver understands"
                : "the database could not be read: " + Scrub(exception.Message, connectionString));
        }

        return null;
    }

    // What changed: against the report the code was generated from when there is one, so that a stop is not forgotten by the next import; else against the earlier report. The number of stops.
    private static async Task<int> NameChangesAsync(Session session, string folder, string module, ImportReport? earlier, ImportReport report)
    {
        var recordFile = GeneratedRecord.PathOf(folder, module);
        var record = File.Exists(recordFile) ? GeneratedRecord.Parse(await File.ReadAllTextAsync(recordFile).ConfigureAwait(false), recordFile) : null;
        if ((record?.Report ?? earlier) is not { } baseline)
        {
            return 0;
        }

        var changes = SchemaChanges.Compare(baseline, report, record is not null);
        foreach (var change in changes.OrderByDescending(static c => c.Stop))
        {
            session.Record(new ReportStep("change", change.What, change.Stop ? "stop" : "information", change.Means));
        }

        var file = Path.Combine(folder, module + ".changes.md");
        if (changes.Count > 0 || File.Exists(file))
        {
            var since = record is null ? "the import before" : "the import that the module was generated from";
            WriteOutput(session, file, $"# What changed in the database of the module {module}\n\nSince {since}.\n\n" + (changes.Count == 0 ? "Nothing.\n" : SchemaChanges.Lines(changes)));
        }

        return changes.Count(static c => c.Stop);
    }

    private static async Task<(DbSchema Schema, ImportReport Report)> ReadAndPlanAsync(DbKind kind, DbProviderFactory? driver, string connectionString, string schema, Func<DbSchema, PlanInput> input)
    {
        await using DbConnection connection = kind == DbKind.PostgreSql ? new NpgsqlConnection() : driver!.CreateConnection()!;
        connection.ConnectionString = connectionString;
        await connection.OpenAsync().ConfigureAwait(false);
        var reader = SchemaReader.Create(kind, connection, schema);
        var read = await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        // A first plan says which columns are asked about or declared; their rows without a target are then counted.
        await reader.CountMissingTargetsAsync(read, ImportPlanner.ReferencesToCount(ImportPlanner.Plan(input(read))), CancellationToken.None).ConfigureAwait(false);
        return (read, ImportPlanner.Plan(input(read)));
    }

    /// <summary>
    /// Removes every value of the connection string from a message, and a password of any length. With <paramref name="keepDatabase"/>, for a message in the command's own words, the name of the database stays unless it is
    /// also a password: it is no secret, and a message about a module of the same name says nothing without it.
    /// </summary>
    internal static string Scrub(string message, string? connectionString, bool keepDatabase = false)
    {
        var databases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var values = new List<string>();
        var secrets = new HashSet<string>(StringComparer.Ordinal);
        // What the other keys hold: a user or a host of the database's name is taken out all the same.
        var others = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parsed = true;
        try
        {
            // Read as the drivers read it: a quoted value may hold ';', '=' and quotes.
            var parts = new DbConnectionStringBuilder { ConnectionString = connectionString };
            foreach (string key in parts.Keys)
            {
                var value = Convert.ToString(parts[key], CultureInfo.InvariantCulture) ?? "";
                var secret = PasswordKey().IsMatch(key);
                if (keepDatabase && (key.Equals("database", StringComparison.OrdinalIgnoreCase) || key.Equals("initial catalog", StringComparison.OrdinalIgnoreCase)))
                {
                    databases.Add(value);
                }
                else
                {
                    others.UnionWith(value.Split(',').Append(value));
                }

                values.AddRange(value.Split(',').Append(value));
                if (secret)
                {
                    // Whole: a comma separates hosts, and means nothing in a password.
                    secrets.Add(value);
                }
            }
        }
        catch (ArgumentException)
        {
            // Not a connection string: its pieces are removed below.
            parsed = false;
        }

        values.AddRange((connectionString ?? "").Split(';')
            .Select(part => part[(part.IndexOf('=', StringComparison.Ordinal) + 1)..].Trim().Trim('"', '\''))
            .SelectMany(value => value.Split(',').Append(value)));
        // A password that the reading above does not see as one: in a string that does not parse, before another key without a ';', or in the address of a URL.
        var passwords = BarePassword().Matches(connectionString ?? "").Concat(UrlPassword().Matches(connectionString ?? ""));
        if (!parsed)
        {
            passwords = passwords.Concat(QuotedPassword().Matches(connectionString ?? ""));
        }

        foreach (var password in passwords.Select(match => match.Groups[1].Value).Where(password => password.Length > 0))
        {
            values.Add(password);
            secrets.Add(password);
        }

        databases.ExceptWith(others);
        return values.Where(value => value.Length > 0 && (!databases.Contains(value) || secrets.Contains(value, StringComparer.OrdinalIgnoreCase))).Distinct().OrderByDescending(value => value.Length).Aggregate(message, (text, value) =>
            // A short value that is no password is removed where it stands as a whole word, so that it does not take letters out of the other words.
            value.Length >= 3 || secrets.Contains(value)
                ? text.Replace(value, "***", StringComparison.OrdinalIgnoreCase)
                : Regex.Replace(text, @"(?<![\p{L}\p{N}_])" + Regex.Escape(value) + @"(?![\p{L}\p{N}_])", "***", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)));
    }

    [GeneratedRegex("password|pwd|psw", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PasswordKey();

    [GeneratedRegex(@"(?:password|pwd|psw)\s*=\s*([^;&""'\s]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BarePassword();

    [GeneratedRegex(@"(?:password|pwd|psw)\s*=\s*[""']([^""';]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuotedPassword();

    [GeneratedRegex(@"//[^/:;\s@]*:([^/;\s]+)@")]
    private static partial Regex UrlPassword();

    private static ImportDescription ReadDescription(string path)
    {
        if (!File.Exists(path))
        {
            throw new ImportException($"there is no file {path}");
        }

        try
        {
            return JsonSerializer.Deserialize<ImportDescription>(File.ReadAllText(path), DescriptionJson) ?? new ImportDescription();
        }
        catch (JsonException exception)
        {
            throw new ImportException($"{path} is not a description (line {exception.LineNumber + 1})", exception);
        }
    }

    // The modules that have a report, which a description may name before a table.
    private static HashSet<string> Modules(string folder)
        => Directory.Exists(folder)
            ? Directory.GetFiles(folder, "*.import.json").Select(static f => Path.GetFileName(f)[..^".import.json".Length]).ToHashSet(StringComparer.Ordinal)
            : [];

    /// <summary>The tables that the reports of other modules import from the same database, by their name in this schema (<c>schema.table</c> for another schema).</summary>
    private static Dictionary<string, EarlierTable> Earlier(string folder, string module, DbSchema schema)
    {
        var tables = new Dictionary<string, EarlierTable>(StringComparer.Ordinal);
        if (!Directory.Exists(folder))
        {
            return tables;
        }

        var database = schema.Kind == DbKind.PostgreSql ? "postgresql" : "sqlserver";
        foreach (var file in Directory.GetFiles(folder, "*.import.json").Order(StringComparer.Ordinal))
        {
            var report = ImportReport.Parse(File.ReadAllText(file), file);
            if (report.Module == module || report.Database != database)
            {
                continue;
            }

            foreach (var table in report.Tables.Where(t => t.Decision == "import"))
            {
                // The entity whose rows are exactly this table's: the one that ends there, or, for a root, the one over it
                // alone or without a required part. A table without one is imported all the same, and cannot be referred to.
                var entities = report.Usable().ToList();
                var entity = entities.Find(e => e.RequiredParts.Count > 0 && e.RequiredParts[^1] == table.Table)
                    ?? entities.Find(e => e.Root == table.Table && e.RootOnly)
                    ?? entities.Find(e => e.Root == table.Table && e.RequiredParts.Count == 0);
                tables.TryAdd(report.Schema == schema.Schema ? table.Table : report.Schema + "." + table.Table, new EarlierTable(report.Module, entity?.Name, table.Key?.Column, entities.Exists(e => e.AllTables().Contains(table.Table))));
            }
        }

        return tables;
    }

    // The report and the scripts are what the command is for and are made anew from the database and the answers, so they are written over.
    private static void WriteOutput(Session session, string path, string text)
    {
        var existing = File.Exists(path) ? File.ReadAllText(path) : null;
        if (existing == text)
        {
            session.Skip("create", path, "already so");
            return;
        }

        var action = existing is null ? "create" : "replace";
        if (session.DryRun)
        {
            session.Record(new ReportStep(action, path, "planned"));
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        session.Record(new ReportStep(action, path, "done"));
    }
}
