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

/// <summary><c>eolent db import</c>: reads an existing database and writes the report and the scripts. It never changes the database.</summary>
public sealed partial class CliApp
{
    private const string DefaultConnectionVariable = "EOLENT_DB_CONNECTION";

    private static readonly JsonSerializerOptions DescriptionJson = new(JsonSerializerDefaults.Web) { AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip };

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex VariableName();

    private async Task<string?> DbImportAsync(Session session, Args args)
    {
        var problem = Check(args, ["connection", "provider", "schema", "tables", "module", "describe", "driver", "generate", "prefix", "external", "host"], 2);
        if (problem is not null)
        {
            return problem;
        }

        var module = args.Get("module");
        if (module is null || !PascalName().IsMatch(module))
        {
            return "give --module, starting with a capital letter (letters and digits only)";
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
            var previous = File.Exists(file) ? ImportReport.Parse(await File.ReadAllTextAsync(file).ConfigureAwait(false), file) : null;
            var description = args.Get("describe") is { } describe ? ReadDescription(Path.GetFullPath(describe, session.WorkingDirectory)) : null;
            var schemaName = args.Get("schema") ?? previous?.Schema ?? (kind == DbKind.PostgreSql ? "public" : "dbo");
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

            var schema = await ReadSchemaAsync(kind, driver, connectionString, schemaName).ConfigureAwait(false);
            var report = ImportPlanner.Plan(new PlanInput(module, schema, chosen, previous, description, Earlier(folder, module, schema)));
            ReferenceEnforcement.Mark(report, schema);
            WriteOutput(session, file, report.ToJson());
            WriteOutput(session, Path.Combine(folder, module + ".import.md"), ImportMarkdown.Render(report));
            NameUnreachable(session, report);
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

            session.Next.Add(session.DryRun
                ? "run the command without --dry-run to write these files"
                : $"answer what is open in import/{module}.import.md (edit import/{module}.import.json), then run the command again");
        }
        catch (ImportException exception)
        {
            session.Fail(Scrub(exception.Message, connectionString));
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

    private static async Task<DbSchema> ReadSchemaAsync(DbKind kind, DbProviderFactory? driver, string connectionString, string schema)
    {
        await using DbConnection connection = kind == DbKind.PostgreSql ? new NpgsqlConnection() : driver!.CreateConnection()!;
        connection.ConnectionString = connectionString;
        await connection.OpenAsync().ConfigureAwait(false);
        return await SchemaReader.Create(kind, connection, schema).ReadAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Removes every value of the connection string from a message, and a password of any length.</summary>
    internal static string Scrub(string message, string? connectionString)
    {
        var values = new List<string>();
        try
        {
            // Read as the drivers read it: a quoted value may hold ';', '=' and quotes.
            var parts = new DbConnectionStringBuilder { ConnectionString = connectionString };
            foreach (string key in parts.Keys)
            {
                var value = Convert.ToString(parts[key], CultureInfo.InvariantCulture) ?? "";
                values.AddRange(value.Split(',').Append(value).Where(v => v.Length >= (IsSecret(key) ? 1 : 3)));
            }
        }
        catch (ArgumentException)
        {
            // Not a connection string: its pieces are removed below.
        }

        foreach (var part in (connectionString ?? "").Split(';'))
        {
            var equals = part.IndexOf('=', StringComparison.Ordinal);
            var value = part[(equals + 1)..].Trim().Trim('"', '\'');
            values.AddRange(value.Split(',').Append(value).Where(v => v.Length >= (equals >= 0 && IsSecret(part[..equals]) ? 1 : 3)));
        }

        static bool IsSecret(string key) => key.Contains("password", StringComparison.OrdinalIgnoreCase) || key.Contains("pwd", StringComparison.OrdinalIgnoreCase);
        return values.Distinct().OrderByDescending(value => value.Length).Aggregate(message, (text, value) => text.Replace(value, "***", StringComparison.OrdinalIgnoreCase));
    }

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
                var entity = report.Entities.Find(e => !e.RootOnly && (e.RequiredParts.Count == 0 ? e.Root : e.RequiredParts[^1]) == table.Table)
                    ?? report.Entities.Find(e => e.Root == table.Table);
                if (entity is not null)
                {
                    tables.TryAdd(report.Schema == schema.Schema ? table.Table : report.Schema + "." + table.Table, new EarlierTable(report.Module, entity.Name));
                }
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
