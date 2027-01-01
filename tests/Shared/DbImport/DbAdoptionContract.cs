using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Cli.Db;
using Xunit.Abstractions;

namespace Eolent.DbImport.Contract;

/// <summary>What the writer of the "other application" saw while a script ran.</summary>
internal sealed record Waits(int Statements, int Failed, double LongestMs, int OverHundredMs, double SlowTotalMs);

/// <summary>
/// The adoption and rollback scripts as the command writes them: run one statement at a time, stopped before every statement and run again, rolled back to the schema of before, and run on a table of a million rows while
/// another user writes it, also behind an open transaction.
/// </summary>
public abstract class DbAdoptionContract(ITestOutputHelper output)
{
    private const int BigRows = 1_000_000;

    private static readonly string[] ScriptKinds = ["adopt", "adopt-window", "rollback"];

    internal abstract Task<ImportDatabase> EmptyDatabaseAsync();

    private static bool Postgres(ImportDatabase database) => database.Provider == "postgresql";

    private static List<ScriptStep> Steps(ImportFolder folder, ImportDatabase database, string script)
    {
        var path = folder.PathOf($"Shop.{script}.{database.Provider}.sql");
        return File.Exists(path) ? AdoptionScripts.Parse(File.ReadAllText(path)) : [];
    }

    internal static async Task RunAsync(DbConnection connection, IEnumerable<ScriptStep> steps, Action<ScriptStep, TimeSpan>? took = null)
    {
        foreach (var step in steps)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = step.Sql;
            command.CommandTimeout = 300;
            var clock = Stopwatch.StartNew();
            try
            {
                await command.ExecuteNonQueryAsync();
            }
            catch (DbException exception)
            {
                throw new InvalidOperationException($"the step \"{step.Title}\" failed: {exception.Message}\n{step.Sql}", exception);
            }

            took?.Invoke(step, clock.Elapsed);
        }
    }

    private async Task<ImportDatabase> ShopAsync()
    {
        var database = await EmptyDatabaseAsync();
        await database.LoadAsync(DbImportContract.Script($"sample-shop.{database.Provider}.sql"));
        return database;
    }

    private static Task<List<string>> SchemaAsync(ImportDatabase database) => DbImportContract.SnapshotAsync(database);

    private static async Task AssertAdoptedAsync(ImportDatabase database)
    {
        foreach (var table in new[] { "categories", "customers", "orders", "parties", "products" })
        {
            Assert.Equal(["0"], await database.ColumnAsync($"SELECT COUNT(*) FROM shop.{table} WHERE eolent_id IS NULL"));
            Assert.Equal(await database.ColumnAsync($"SELECT COUNT(*) FROM shop.{table}"), await database.ColumnAsync($"SELECT COUNT(DISTINCT eolent_id) FROM shop.{table}"));
        }

        // The other application's own insert, with its column list, gets an identifier.
        await database.ExecuteAsync("INSERT INTO shop.categories (name) VALUES ('Herbal')");
        Assert.Equal(["1"], await database.ColumnAsync("SELECT COUNT(eolent_id) FROM shop.categories WHERE name = 'Herbal'"));
        // Keys nobody can guess, the filled ones and the default's (hub ADR 0018). The version is the digit after the second hyphen: 4, or from PostgreSQL 18 also 7.
        var (text, versions) = Postgres(database) ? ("CAST(eolent_id AS text)", "47") : ("CAST(eolent_id AS char(36))", "4");
        Assert.All(await database.ColumnAsync($"SELECT {text} FROM shop.categories"), id => Assert.Contains(id[14], versions));
        await database.ExecuteAsync("DELETE FROM shop.categories WHERE name = 'Herbal'");
    }

    [Fact]
    public async Task A_script_stopped_before_any_statement_runs_again_and_rolls_back_to_the_schema_of_before()
    {
        var database = await ShopAsync();
        using var folder = new ImportFolder();
        await folder.ImportAsync(database);
        var adopt = Steps(folder, database, "adopt");
        var window = Steps(folder, database, "adopt-window");
        var rollback = Steps(folder, database, "rollback");
        Assert.Equal(Postgres(database), window.Count == 0);
        var before = await SchemaAsync(database);

        await using var connection = await database.OpenAsync();
        await RunAsync(connection, adopt);
        await AssertAdoptedAsync(database);
        await RunAsync(connection, window);
        var adopted = await SchemaAsync(database);
        Assert.NotEqual(before, adopted);

        // The report after the adoption still asks for the same columns, so the scripts stay what they were.
        await folder.ImportAsync(database);
        Assert.Equal(adopt.Select(s => s.Sql).ToArray(), Steps(folder, database, "adopt").Select(s => s.Sql).ToArray());
        Assert.Equal(rollback.Select(s => s.Sql).ToArray(), Steps(folder, database, "rollback").Select(s => s.Sql).ToArray());

        await RunAsync(connection, rollback);
        Assert.Equal(before, await SchemaAsync(database));

        var forward = adopt.Concat(window).ToList();
        for (var stop = 1; stop <= forward.Count; stop++)
        {
            await RunAsync(connection, forward.Take(stop));
            await RunAsync(connection, adopt);
            await RunAsync(connection, window);
            Assert.Equal(adopted, await SchemaAsync(database));
            await RunAsync(connection, rollback);
            Assert.Equal(before, await SchemaAsync(database));
        }

        for (var stop = 1; stop <= rollback.Count; stop++)
        {
            await RunAsync(connection, forward);
            await RunAsync(connection, rollback.Take(stop));
            await RunAsync(connection, rollback);
            Assert.Equal(before, await SchemaAsync(database));
        }

        output.WriteLine($"{database.Provider}: {adopt.Count} online statements, {window.Count} window statements, {rollback.Count} rollback statements, each stopped at and run again");
    }

    [Fact]
    public async Task The_rollback_removes_what_was_added_also_when_the_report_is_lost_at_any_point()
    {
        var database = await ShopAsync();
        using var folder = new ImportFolder();
        await folder.ImportAsync(database);
        List<ScriptStep> forward = [.. Steps(folder, database, "adopt"), .. Steps(folder, database, "adopt-window")];
        var before = await SchemaAsync(database);
        await using var connection = await database.OpenAsync();

        for (var stop = 1; stop <= forward.Count; stop++)
        {
            await folder.ImportAsync(database);
            await RunAsync(connection, forward.Take(stop));
            folder.Forget();
            await folder.ImportAsync(database);
            await RunAsync(connection, Steps(folder, database, "rollback"));
            Assert.Equal(before, await SchemaAsync(database));
        }

        // Stopped half way and finished by the scripts of the new import.
        await RunAsync(connection, forward.Take(forward.Count / 2));
        folder.Forget();
        await folder.ImportAsync(database);
        await RunAsync(connection, Steps(folder, database, "adopt"));
        await RunAsync(connection, Steps(folder, database, "adopt-window"));
        await AssertAdoptedAsync(database);
        folder.Forget();
        await folder.ImportAsync(database);
        Assert.DoesNotContain(folder.Report().Risks, r => r.Contains("did not add it", StringComparison.Ordinal));
        await RunAsync(connection, Steps(folder, database, "rollback"));
        Assert.Equal(before, await SchemaAsync(database));

        // Marks that a tool removed: the names of the index and the constraints still tell whose columns these are.
        await folder.ImportAsync(database);
        await RunAsync(connection, Steps(folder, database, "adopt"));
        foreach (var table in new[] { "categories", "customers", "orders", "parties", "products" })
        {
            await database.ExecuteAsync(Postgres(database)
                ? $"COMMENT ON COLUMN shop.{table}.eolent_id IS NULL"
                : $"EXEC sys.sp_dropextendedproperty @name = N'eolent_adoption', @level0type = N'SCHEMA', @level0name = N'shop', @level1type = N'TABLE', @level1name = N'{table}', @level2type = N'COLUMN', @level2name = N'eolent_id'");
        }

        folder.Forget();
        await folder.ImportAsync(database);
        await RunAsync(connection, Steps(folder, database, "rollback"));
        Assert.Equal(before, await SchemaAsync(database));
    }

    [Fact]
    public async Task Columns_that_somebody_else_added_are_reported_and_never_removed()
    {
        var database = await EmptyDatabaseAsync();
        var postgres = Postgres(database);
        var (uuid, newUuid) = postgres ? ("uuid", "gen_random_uuid()") : ("uniqueidentifier", "NEWID()");
        await database.ExecuteAsync("CREATE SCHEMA shop");
        await database.ExecuteAsync($"CREATE TABLE shop.theirs (id int PRIMARY KEY, eolent_id {uuid} NOT NULL DEFAULT {newUuid} UNIQUE{(postgres ? "" : ", eolent_version rowversion")})");
        await database.ExecuteAsync("CREATE TABLE shop.ours (id int PRIMARY KEY, label varchar(20))");
        using var folder = new ImportFolder();
        var before = await SchemaAsync(database);

        await folder.ImportAsync(database);

        var report = folder.Report();
        Assert.Equal("present", report.Table("theirs")!.Adoption!.Identifier);
        Assert.Contains(report.Risks, r => r.StartsWith("theirs: eolent_id", StringComparison.Ordinal));
        if (!postgres)
        {
            Assert.Equal("reuse:eolent_version", report.Table("theirs")!.Adoption!.Version);
            Assert.Contains(report.Risks, r => r.StartsWith("theirs: eolent_version", StringComparison.Ordinal));
        }

        Assert.DoesNotContain(Steps(folder, database, "rollback"), s => s.Sql.Contains("theirs", StringComparison.Ordinal));

        // A column of the name that appears after the scripts were written: the adoption stops at it and the rollback leaves it.
        await database.ExecuteAsync($"ALTER TABLE shop.ours ADD eolent_id {uuid} NULL");
        await using var connection = await database.OpenAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(connection, Steps(folder, database, "adopt")));
        await RunAsync(connection, Steps(folder, database, "rollback"));
        Assert.Contains(await SchemaAsync(database), line => line.Contains("ours", StringComparison.Ordinal) && line.Contains("eolent_id", StringComparison.Ordinal));

        // And an import refuses to take it over.
        Assert.Equal(1, await folder.RunAsync(database, "--module", "Shop"));
        Assert.Contains("no mark of this adoption", folder.Output, StringComparison.Ordinal);
        await database.ExecuteAsync("ALTER TABLE shop.ours DROP COLUMN eolent_id");
        Assert.Equal(before, await SchemaAsync(database));
    }

    [Fact]
    public async Task The_rollback_leaves_an_index_of_the_same_name_on_another_column()
    {
        var database = await ShopAsync();
        using var folder = new ImportFolder();
        await folder.ImportAsync(database);
        await using var connection = await database.OpenAsync();
        var messages = Listen(connection);
        await RunAsync(connection, Steps(folder, database, "adopt"));
        var index = AdoptionMarks.IndexName(Postgres(database) ? DbKind.PostgreSql : DbKind.SqlServer, "categories");
        await database.ExecuteAsync(Postgres(database) ? $"DROP INDEX shop.\"{index}\"" : $"DROP INDEX [{index}] ON shop.categories");
        await database.ExecuteAsync($"CREATE INDEX {index} ON shop.categories (name)");

        await RunAsync(connection, Steps(folder, database, "rollback"));

        Assert.Contains(await SchemaAsync(database), line => line.Contains(index, StringComparison.Ordinal));
        Assert.DoesNotContain(await SchemaAsync(database), line => line.Contains("categories.eolent_id", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains(index, StringComparison.Ordinal) && m.Contains("left as it is", StringComparison.Ordinal));
    }

    /// <summary>What the server says to the person who runs a script.</summary>
    private protected abstract List<string> Listen(DbConnection connection);

    [Fact]
    public async Task A_rollback_script_with_steps_is_not_replaced_by_one_without()
    {
        var database = await ShopAsync();
        using var folder = new ImportFolder();
        await folder.ImportAsync(database);
        var rollback = folder.Read($"Shop.rollback.{database.Provider}.sql");

        folder.Change(report => report.Tables.ForEach(t => t.Decision = "skip"));
        await folder.ImportAsync(database);

        Assert.Equal(rollback, folder.Read($"Shop.rollback.{database.Provider}.sql"));
        Assert.Contains("kept", folder.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_scripts_run_in_the_command_line_tool_of_the_database_as_their_header_says()
    {
        var database = await ShopAsync();
        using var folder = new ImportFolder();
        await folder.ImportAsync(database);
        var before = await SchemaAsync(database);
        var scripts = ScriptKinds.Select(s => folder.PathOf($"Shop.{s}.{database.Provider}.sql")).Where(File.Exists).ToList();

        await RunInContainerAsync(database, scripts[0]);
        // A second run of the whole file changes nothing and fails nowhere.
        await RunInContainerAsync(database, scripts[0]);
        foreach (var script in scripts.Skip(1).SkipLast(1))
        {
            await RunInContainerAsync(database, script);
        }

        await AssertAdoptedAsync(database);
        await RunInContainerAsync(database, scripts[^1]);
        Assert.Equal(before, await SchemaAsync(database));
    }

    // psql or sqlcmd inside the server's own container, which is found by the port it publishes.
    private static async Task RunInContainerAsync(ImportDatabase database, string script)
    {
        var settings = new DbConnectionStringBuilder { ConnectionString = database.ConnectionString };
        string port, catalog, password, user;
        if (Postgres(database))
        {
            (port, catalog, user, password) = ((string)settings["Port"], (string)settings["Database"], (string)settings["Username"], (string)settings["Password"]);
        }
        else
        {
            var source = (string)settings[settings.ContainsKey("Server") ? "Server" : "Data Source"];
            (port, user, password) = (source[(source.IndexOf(',', StringComparison.Ordinal) + 1)..], (string)settings["User Id"], (string)settings["Password"]);
            catalog = (string)settings[settings.ContainsKey("Database") ? "Database" : "Initial Catalog"];
        }

        // The filters of "docker ps" match the port inside the container, so the published one is looked for in the list.
        var running = await DockerAsync([], "ps", "--format", "{{.ID}} {{.Ports}}");
        var container = running.Split('\n').Single(line => line.Contains($":{port}->", StringComparison.Ordinal)).Split(' ')[0];
        var target = "/tmp/" + Guid.NewGuid().ToString("N") + ".sql";
        await DockerAsync([], "cp", script, $"{container}:{target}");
        if (Postgres(database))
        {
            await DockerAsync(new() { ["PGPASSWORD"] = password }, "exec", "--env", "PGPASSWORD", container, "psql", "--host", "127.0.0.1", "--username", user, "--dbname", catalog, "--set", "ON_ERROR_STOP=1", "--file", target);
        }
        else
        {
            await DockerAsync(new() { ["SQLCMDPASSWORD"] = password }, "exec", "--env", "SQLCMDPASSWORD", container, "/opt/mssql-tools18/bin/sqlcmd", "-S", "localhost", "-U", user, "-C", "-d", catalog, "-I", "-b", "-i", target);
        }
    }

    private static async Task<string> DockerAsync(Dictionary<string, string> environment, params string[] arguments)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(true);
            throw;
        }

        Assert.True(process.ExitCode == 0, $"docker {arguments[0]} {string.Join(' ', arguments.TakeLast(3))} ended with {process.ExitCode}: {await output}\n{await error}");
        return await output;
    }

    [Fact]
    public async Task A_million_rows_are_adopted_while_another_user_writes()
    {
        var (database, shop) = await BigAsync();
        using var folder = new ImportFolder();
        await folder.ImportAsync(database, "--tables", "big");
        var report = folder.Report();
        Assert.Equal(BigRows, report.Table("big")!.Rows);
        var adopt = Steps(folder, database, "adopt");
        var before = await SizeAsync(database);

        await using var connection = await database.OpenAsync();
        var fill = adopt.FindIndex(s => s.Title.Contains("give the existing rows", StringComparison.Ordinal));
        var total = Stopwatch.StartNew();
        var waits = await WhileWritingAsync(shop, async () =>
        {
            // The fill is stopped in the middle of its batches, and the whole script is run again.
            await RunAsync(connection, adopt.Take(fill));
            await StopAsync(database, adopt[fill]);
            var left = await database.ColumnAsync("SELECT COUNT(*) FROM shop.big WHERE eolent_id IS NULL");
            output.WriteLine($"{database.Provider}: stopped during the fill with {left[0]} rows left");
            Assert.InRange(long.Parse(left[0], CultureInfo.InvariantCulture), 1, BigRows - 1);
            await using var again = await database.OpenAsync();
            await RunAsync(again, adopt, (step, time) => output.WriteLine($"  {time.TotalMilliseconds,8:F0} ms  {step.Title}"));
        });
        var after = await SizeAsync(database);
        Log(database, "online script", waits);
        output.WriteLine($"{database.Provider}: {total.Elapsed.TotalSeconds:F1} s; size {before / 1048576} MB before, {after / 1048576} MB after; estimated extra {report.Space.ExtraBytes / 1048576} MB");

        Assert.Equal(0, waits.Failed);
        Assert.True(waits.LongestMs < 2000, $"a writer waited {waits.LongestMs:F0} ms");
        Assert.Equal(["0"], await database.ColumnAsync("SELECT COUNT(*) FROM shop.big WHERE eolent_id IS NULL"));

        // The steps of the maintenance window block, by design: measured, not bounded.
        var window = Steps(folder, database, "adopt-window");
        if (window.Count > 0)
        {
            await using var later = await database.OpenAsync();
            var blocked = await WhileWritingAsync(shop, () => RunAsync(later, window, (step, time) => output.WriteLine($"  {time.TotalMilliseconds,8:F0} ms  {step.Title}")));
            Log(database, "window steps", blocked);
            Assert.Equal(0, blocked.Failed);
        }
    }

    [Fact]
    public async Task Behind_an_open_transaction_the_script_waits_and_tries_again_without_blocking_writers()
    {
        var (database, shop) = await BigAsync(20_000);
        using var folder = new ImportFolder();
        await folder.ImportAsync(database, "--tables", "big");
        var adopt = Steps(folder, database, "adopt");

        await using var holder = await database.OpenAsync();
        await using var connection = await database.OpenAsync();
        var rollback = Steps(folder, database, "rollback");
        var index = adopt.FindIndex(s => s.Title.Contains("the unique index", StringComparison.Ordinal));
        // What is open while a step starts: the first statement of each script, and the build of the index once the column is filled.
        var phases = new (string Name, IReadOnlyList<ScriptStep> Before, IReadOnlyList<ScriptStep> Measured)[]
        {
            ("adoption", [], adopt),
            ("rollback", [], rollback),
            ("index build", [.. adopt.Take(index)], [.. adopt.Skip(index)]),
        };
        foreach (var (name, before, steps) in phases)
        {
            await RunAsync(connection, before);
            // PostgreSQL: a transaction that has only read the table stops ALTER TABLE. SQL Server: one that has written a row of it.
            await using var transaction = await holder.BeginTransactionAsync();
            await using (var command = holder.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = Postgres(database) ? (name == "index build" ? "UPDATE shop.big SET amount = amount WHERE id = 1" : "SELECT COUNT(*) FROM shop.big") : "UPDATE shop.big SET amount = amount WHERE id = 1";
                await command.ExecuteNonQueryAsync();
            }

            var slowest = TimeSpan.Zero;
            var release = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(8));
                await transaction.CommitAsync();
            });
            var waits = await WhileWritingAsync(shop, () => RunAsync(connection, steps, (_, time) => slowest = time > slowest ? time : slowest));
            await release;
            Log(database, name + " behind an open transaction of 8 s", waits);
            output.WriteLine($"  the statement that waited for it took {slowest.TotalSeconds:F1} s in all");

            Assert.Equal(0, waits.Failed);
            Assert.True(slowest > TimeSpan.FromSeconds(5), $"nothing waited for the open transaction ({slowest})");
            Assert.True(waits.LongestMs < 2000, $"a writer waited {waits.LongestMs:F0} ms");
        }
    }

    [Fact]
    public async Task Other_keys_odd_names_and_a_rowversion_that_is_there_already()
    {
        var database = await EmptyDatabaseAsync();
        var postgres = Postgres(database);
        var (open, close, uuid, newUuid) = postgres ? ("\"", "\"", "uuid", "gen_random_uuid()") : ("[", "]", "uniqueidentifier", "NEWID()");
        var odd = $"shop.{open}Order Item's{close}";
        await database.ExecuteAsync("CREATE SCHEMA shop");
        await database.ExecuteAsync($"CREATE TABLE {odd} ({open}Item Code{close} varchar(10) PRIMARY KEY, label varchar(20))");
        await database.ExecuteAsync($"CREATE TABLE shop.tokens_of_entry (entry_id {uuid} PRIMARY KEY, label varchar(20))");
        await database.ExecuteAsync($"CREATE TABLE shop.stamped (id bigint PRIMARY KEY, label varchar(20){(postgres ? "" : ", changed rowversion")})");
        await database.ExecuteAsync($"INSERT INTO {odd} VALUES ('a', 'x'), ('B', 'x'), ('c c', 'y')");
        await database.ExecuteAsync($"INSERT INTO shop.tokens_of_entry VALUES ({newUuid}, 'x')");
        await database.ExecuteAsync("INSERT INTO shop.stamped (id, label) VALUES (-5, 'x'), (9000000000, 'y')");
        using var folder = new ImportFolder();

        await folder.ImportAsync(database);

        var report = folder.Report();
        Assert.Equal("key", report.Table("tokens_of_entry")!.Adoption!.Identifier);
        Assert.Equal(postgres ? "xmin" : "reuse:changed", report.Table("stamped")!.Adoption!.Version);
        var before = await SchemaAsync(database);
        await using var connection = await database.OpenAsync();
        await RunAsync(connection, Steps(folder, database, "adopt"));
        await RunAsync(connection, Steps(folder, database, "adopt-window"));
        Assert.Equal(["0"], await database.ColumnAsync($"SELECT COUNT(*) FROM {odd} WHERE eolent_id IS NULL"));
        Assert.Equal(["0"], await database.ColumnAsync("SELECT COUNT(*) FROM shop.stamped WHERE eolent_id IS NULL"));
        await RunAsync(connection, Steps(folder, database, "rollback"));
        Assert.Equal(before, await SchemaAsync(database));
    }

    private void Log(ImportDatabase database, string what, Waits waits)
        => output.WriteLine($"{database.Provider}, {what}: {waits.Statements} writer statements, {waits.Failed} failed, longest {waits.LongestMs:F0} ms, {waits.OverHundredMs} over 100 ms ({waits.SlowTotalMs:F0} ms together)");

    /// <summary>A table of many rows, and the login of the other application, which may read and write it and nothing else.</summary>
    private async Task<(ImportDatabase Owner, ImportDatabase Shop)> BigAsync(int rows = BigRows)
    {
        var database = await EmptyDatabaseAsync();
        var user = "shop_" + Guid.NewGuid().ToString("N")[..12];
        const string Password = "Sh0p-writer-only-in-tests";
        var builder = new DbConnectionStringBuilder { ConnectionString = database.ConnectionString };
        if (Postgres(database))
        {
            await database.ExecuteAsync("CREATE SCHEMA shop");
            await database.ExecuteAsync("CREATE TABLE shop.big (id integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, label varchar(100) NOT NULL, amount numeric(10,2) NOT NULL)");
            await database.ExecuteAsync($"INSERT INTO shop.big (label, amount) SELECT 'row ' || g, 1 FROM generate_series(1, {rows}) g");
            await database.ExecuteAsync("ANALYZE shop.big");
            await database.ExecuteAsync($"CREATE ROLE {user} LOGIN PASSWORD '{Password}'; GRANT USAGE ON SCHEMA shop TO {user}; GRANT SELECT, INSERT, UPDATE ON shop.big TO {user}");
            builder["Username"] = user;
            builder["Password"] = Password;
        }
        else
        {
            await database.ExecuteAsync("CREATE SCHEMA shop");
            await database.ExecuteAsync("CREATE TABLE shop.big (id int IDENTITY(1,1) PRIMARY KEY, label nvarchar(100) NOT NULL, amount decimal(10,2) NOT NULL)");
            await database.ExecuteAsync($"INSERT INTO shop.big (label, amount) SELECT TOP ({rows}) N'row', 1 FROM sys.all_columns a CROSS JOIN sys.all_columns b");
            await database.ExecuteAsync($"CREATE LOGIN {user} WITH PASSWORD = '{Password}'; CREATE USER {user} FOR LOGIN {user}; GRANT SELECT, INSERT, UPDATE ON shop.big TO {user}");
            builder["User Id"] = user;
            builder["Password"] = Password;
        }

        return (database, database with { ConnectionString = builder.ConnectionString });
    }

    private static async Task<long> SizeAsync(ImportDatabase database)
        => long.Parse((await database.ColumnAsync(Postgres(database)
            ? "SELECT pg_total_relation_size('shop.big')"
            : "SELECT SUM(a.total_pages) * 8192 FROM sys.partitions p JOIN sys.allocation_units a ON a.container_id = p.partition_id WHERE p.object_id = OBJECT_ID('shop.big')"))[0], CultureInfo.InvariantCulture);

    /// <summary>Runs the fill and ends it as soon as it has filled some rows, as a person who stops the script would.</summary>
    private static async Task StopAsync(ImportDatabase database, ScriptStep step)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = step.Sql;
        command.CommandTimeout = 300;
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var fill = command.ExecuteNonQueryAsync(stop.Token);
        // The first filled row is enough: counting them all takes longer than the rest of the fill on a quick server.
        var filled = Postgres(database)
            ? "SELECT COUNT(*) FROM (SELECT 1 AS one FROM shop.big WHERE eolent_id IS NOT NULL AND label <> 'new' LIMIT 1) f"
            : "SELECT COUNT(*) FROM (SELECT TOP (1) 1 AS one FROM shop.big WITH (NOLOCK) WHERE eolent_id IS NOT NULL AND label <> 'new') f";
        while (!fill.IsCompleted && (await database.ColumnAsync(filled))[0] == "0")
        {
            await Task.Delay(10);
        }

        await stop.CancelAsync();
        try
        {
            await fill;
        }
        catch (Exception exception) when (exception is OperationCanceledException or DbException)
        {
        }
    }

    // One insert and one update in turn until the work is done, never longer than the deadline.
    private static async Task<Waits> WhileWritingAsync(ImportDatabase shop, Func<Task> work)
    {
        using var done = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var writer = Task.Run(async () =>
        {
            await using var connection = await shop.OpenAsync();
            var (statements, failed, longest, slow, slowTotal) = (0, 0, 0.0, 0, 0.0);
            var row = 1000;
            while (!done.IsCancellationRequested)
            {
                row = (row * 31 % 18_999) + 2;
                foreach (var sql in new[] { "INSERT INTO shop.big (label, amount) VALUES ('new', 2)", $"UPDATE shop.big SET amount = amount + 1 WHERE id = {row.ToString(CultureInfo.InvariantCulture)}" })
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = sql;
                    command.CommandTimeout = 60;
                    var clock = Stopwatch.StartNew();
                    try
                    {
                        await command.ExecuteNonQueryAsync();
                    }
                    catch (DbException)
                    {
                        failed++;
                    }

                    statements++;
                    var time = clock.Elapsed.TotalMilliseconds;
                    longest = Math.Max(longest, time);
                    if (time > 100)
                    {
                        slow++;
                        slowTotal += time;
                    }
                }

                await Task.Delay(5);
            }

            return new Waits(statements, failed, longest, slow, slowTotal);
        });
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            await work();
        }
        finally
        {
            await done.CancelAsync();
        }

        return await writer;
    }
}
