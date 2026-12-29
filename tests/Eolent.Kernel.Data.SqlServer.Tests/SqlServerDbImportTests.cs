using System;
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
}
