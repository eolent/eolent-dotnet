using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Cli.Db;
using Eolent.DbImport.Contract;
using Xunit.Abstractions;

namespace Eolent.Kernel.Data.SqlServer.Tests;

[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerDbImportTests(SqlServerFixture fixture) : DbImportContract
{
    // The command takes the driver from a built application that has it; this test's own build is one.
    private static readonly string Application = typeof(SqlServerDbImportTests).Assembly.Location;

    internal override Task<ImportDatabase> EmptyDatabaseAsync()
    {
        var factory = SqlServerDriver.Load(Application);
        return Task.FromResult(new ImportDatabase("sqlserver", fixture.EmptyConnectionString(Guid.NewGuid().ToString("N")), "shop", () => factory.CreateConnection()!, ["--driver", Application]));
    }

    [Fact]
    public async Task Without_an_application_that_has_the_driver_the_command_says_what_to_do()
    {
        var database = await EmptyDatabaseAsync();
        using var folder = new ImportFolder();

        Assert.Equal(1, await folder.RunAsync(database with { ExtraArguments = [] }, "--module", "Shop"));
        Assert.Contains("Eolent.Kernel.Data.SqlServer", folder.Output, StringComparison.Ordinal);
    }
}

[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerDbAdoptionTests(SqlServerFixture fixture, ITestOutputHelper output) : DbAdoptionContract(output)
{
    private static readonly string Application = typeof(SqlServerDbImportTests).Assembly.Location;

    internal override Task<ImportDatabase> EmptyDatabaseAsync()
    {
        var factory = SqlServerDriver.Load(Application);
        return Task.FromResult(new ImportDatabase("sqlserver", fixture.EmptyConnectionString(Guid.NewGuid().ToString("N")), "shop", () => factory.CreateConnection()!, ["--driver", Application]));
    }

    // SqlClient's message event, without this project knowing the driver at compile time.
    private protected override List<string> Listen(DbConnection connection)
    {
        var messages = new List<string>();
        var message = connection.GetType().GetEvent("InfoMessage")!;
        Action<object, EventArgs> handler = (_, e) => messages.Add((string)e.GetType().GetProperty("Message")!.GetValue(e)!);
        message.AddEventHandler(connection, Delegate.CreateDelegate(message.EventHandlerType!, handler.Target, handler.Method));
        return messages;
    }

    [Fact]
    public async Task A_step_that_fails_in_its_transaction_leaves_XACT_ABORT_off()
    {
        var database = await EmptyDatabaseAsync();
        await database.LoadAsync(DbImportContract.Script("sample-shop.sqlserver.sql"));
        using var folder = new ImportFolder();
        await folder.ImportAsync(database);
        await using var connection = await database.OpenAsync();
        await RunAsync(connection, AdoptionScripts.Parse(folder.Read("Shop.adopt.sqlserver.sql")));
        // A row without an identifier makes the required column fail.
        await database.ExecuteAsync("UPDATE TOP (1) shop.categories SET eolent_id = NULL");
        var required = AdoptionScripts.Parse(folder.Read("Shop.adopt-window.sqlserver.sql")).Single(s => s.Title.StartsWith("categories: optional", StringComparison.Ordinal));

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(connection, [required]));

        await using var options = connection.CreateCommand();
        options.CommandText = "SELECT @@OPTIONS & 16384";
        Assert.Equal(0, await options.ExecuteScalarAsync());
    }

    [Fact]
    public async Task On_an_edition_without_online_builds_the_window_builds_each_index_once()
    {
        var database = await EmptyDatabaseAsync();
        await database.LoadAsync(DbImportContract.Script("sample-shop.sqlserver.sql"));
        using var folder = new ImportFolder();
        await folder.ImportAsync(database);
        var schema = new DbSchema { Kind = DbKind.SqlServer, ServerVersion = "16.0", MajorVersion = 16, OnlineIndexes = false, Schema = "shop" };
        var set = AdoptionScripts.Generate(folder.Report(), schema);
        await using var connection = await database.OpenAsync();
        await RunAsync(connection, AdoptionScripts.Parse(set.Adopt));
        Assert.Equal(["0"], await database.ColumnAsync(Indexes));

        // Every index is there after the step that makes the column required, so the step of its own finds nothing to do.
        var window = AdoptionScripts.Parse(set.Window!);
        var alone = window.Where(s => s.Title.Contains("this edition blocks writes", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(alone);
        await RunAsync(connection, window.Except(alone));
        Assert.Equal([$"{alone.Count}"], await database.ColumnAsync(Indexes));
        var built = await database.ColumnAsync(IndexIds);
        await RunAsync(connection, window);
        Assert.Equal(built, await database.ColumnAsync(IndexIds));

        // The required column is optional: without its step, the step of its own builds the index.
        await RunAsync(connection, AdoptionScripts.Parse(set.Rollback));
        await RunAsync(connection, AdoptionScripts.Parse(set.Adopt));
        await RunAsync(connection, window.Where(s => !s.Title.Contains("make eolent_id required", StringComparison.Ordinal)));
        Assert.Equal([$"{alone.Count}"], await database.ColumnAsync(Indexes));
    }

    private const string FromIndexes = " FROM sys.indexes i JOIN sys.index_columns k ON k.object_id = i.object_id AND k.index_id = i.index_id JOIN sys.columns c ON c.object_id = k.object_id AND c.column_id = k.column_id JOIN sys.partitions p ON p.object_id = i.object_id AND p.index_id = i.index_id WHERE i.is_unique = 1 AND c.name = N'eolent_id'";
    private const string Indexes = "SELECT COUNT(*)" + FromIndexes;
    private const string IndexIds = "SELECT p.hobt_id" + FromIndexes + " ORDER BY p.hobt_id";
}

[Collection("sqlserver")]
[Trait("Category", "Database")]
public sealed class SqlServerDbImportAgainTests(SqlServerFixture fixture) : DbImportAgainContract
{
    private static readonly string Application = typeof(SqlServerDbImportTests).Assembly.Location;

    internal override Task<ImportDatabase> EmptyDatabaseAsync()
    {
        var factory = SqlServerDriver.Load(Application);
        return Task.FromResult(new ImportDatabase("sqlserver", fixture.EmptyConnectionString(Guid.NewGuid().ToString("N")), "shop", () => factory.CreateConnection()!, ["--driver", Application]));
    }
}
