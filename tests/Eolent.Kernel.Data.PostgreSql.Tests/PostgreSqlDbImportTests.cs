using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Cli.Db;
using Eolent.DbImport.Contract;
using Npgsql;
using Xunit.Abstractions;

namespace Eolent.Kernel.Data.PostgreSql.Tests;

[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlDbImportTests(PostgreSqlFixture fixture) : DbImportContract
{
    private static readonly string[] DjangoOwn = ["django_migrations", "django_content_type", "django_session", "auth_user"];

    internal override Task<ImportDatabase> EmptyDatabaseAsync()
        => Task.FromResult(new ImportDatabase("postgresql", fixture.EmptyConnectionString(Guid.NewGuid().ToString("N")), "shop", () => new NpgsqlConnection(), []));

    [Fact]
    public async Task Only_a_btree_index_over_every_row_makes_a_column_one_that_a_list_can_be_ordered_by()
    {
        var database = await ShopAsync();
        await database.ExecuteAsync($"CREATE INDEX products_name_hash ON {database.Schema}.products USING hash (name)");
        await database.ExecuteAsync($"CREATE INDEX products_added_brin ON {database.Schema}.products USING brin (added_on)");
        using var folder = new ImportFolder();

        await folder.ImportAsync(database);

        var indexed = folder.Report().Table("products")!.Indexed ?? [];
        Assert.DoesNotContain("name", indexed);
        Assert.DoesNotContain("added_on", indexed);

        await database.ExecuteAsync($"CREATE INDEX products_name_btree ON {database.Schema}.products (name)");
        await folder.ImportAsync(database);

        Assert.Contains("name", folder.Report().Table("products")!.Indexed ?? []);
    }

    [Fact]
    public async Task Rows_hidden_by_row_level_security_are_said_to_be_missing()
    {
        var database = await LabelsAsync();
        // A role is of the whole server, so each run has its own.
        var reader = "reader_" + Guid.NewGuid().ToString("N");
        foreach (var sql in new[]
        {
            $"CREATE ROLE {reader} LOGIN PASSWORD 'reader'",
            "ALTER TABLE shop.categories ENABLE ROW LEVEL SECURITY",
            "CREATE POLICY one ON shop.categories USING (category_id = 1)",
            $"GRANT USAGE ON SCHEMA shop TO {reader}",
            $"GRANT SELECT ON ALL TABLES IN SCHEMA shop TO {reader}",
        })
        {
            await database.ExecuteAsync(sql);
        }

        var limited = database with { ConnectionString = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Username = reader, Password = "reader" }.ConnectionString };
        using var folder = new ImportFolder();

        await folder.ImportAsync(limited);

        var report = folder.Report();
        var problem = Assert.Single(report.Problems, p => p.Contains("row-level security", StringComparison.Ordinal));
        Assert.StartsWith("categories:", problem, StringComparison.Ordinal);
        Assert.Contains(report.Risks, r => r.StartsWith("Row-level security on categories limits the application's own database user", StringComparison.Ordinal));
        Assert.False(report.Table("categories")!.RowsExact);
        Assert.True(report.Table("products")!.RowsExact);

        // A hidden category would look like a missing one, so the rows that name none are not counted.
        Assert.Null(report.Table("labels")!.Columns.Single(c => c.Column == "category_id").DeclaredReference!.RowsWithoutTarget);
        Assert.Contains(report.Risks, r => r.StartsWith("labels.category_id: row-level security may hide rows of categories", StringComparison.Ordinal));

        folder.Change(r => r.Table("categories")!.Decision = "skip");
        await folder.ImportAsync(limited);
        Assert.DoesNotContain(folder.Report().Problems, p => p.Contains("row-level security", StringComparison.Ordinal));

        // Hidden rows that refer to a category would be missing from the count.
        await database.ExecuteAsync("ALTER TABLE shop.categories DISABLE ROW LEVEL SECURITY");
        await database.ExecuteAsync("ALTER TABLE shop.labels ENABLE ROW LEVEL SECURITY");
        folder.Forget();
        await folder.ImportAsync(limited);
        Assert.Null(folder.Report().Table("labels")!.Columns.Single(c => c.Column == "category_id").DeclaredReference!.RowsWithoutTarget);
        Assert.Contains(folder.Report().Risks, r => r.StartsWith("labels.category_id: row-level security may hide rows of labels", StringComparison.Ordinal));

        // The owner of the tables sees every row.
        folder.Forget();
        await folder.ImportAsync(database);
        Assert.DoesNotContain(folder.Report().Problems, p => p.Contains("row-level security", StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_could_not_be_read_of_a_table_that_is_left_out_does_not_block()
    {
        var database = await ShopAsync();
        var reader = "reader_" + Guid.NewGuid().ToString("N");
        foreach (var sql in new[]
        {
            $"CREATE ROLE {reader} LOGIN PASSWORD 'reader'",
            $"GRANT USAGE ON SCHEMA shop TO {reader}",
            $"GRANT SELECT ON ALL TABLES IN SCHEMA shop TO {reader}",
            $"REVOKE SELECT ON shop.products FROM {reader}",
        })
        {
            await database.ExecuteAsync(sql);
        }

        var limited = database with { ConnectionString = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Username = reader, Password = "reader" }.ConnectionString };
        using var folder = new ImportFolder();
        await folder.ImportAsync(limited);
        Assert.Contains(folder.Report().Problems, p => p.StartsWith("products", StringComparison.Ordinal));

        folder.Change(r => r.Table("products")!.Decision = "skip");
        await folder.ImportAsync(limited);

        Assert.DoesNotContain(folder.Report().Problems, p => p.StartsWith("products", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_Django_schema_has_its_own_tables_left_out_and_its_inheritance_as_parts()
    {
        var database = await EmptyDatabaseAsync() with { Schema = "public" };
        await database.ExecuteAsync(Script("DjangoShape.postgresql.sql"));
        using var folder = new ImportFolder();

        await folder.ImportAsync(database);

        var report = folder.Report();
        Assert.True(report.Django);
        Assert.All(DjangoOwn, t => Assert.Equal("Django's own table", report.Table(t)!.Reason));
        Assert.Equal(["Address", "Client", "Vendor", "Party"], report.Entities.Select(e => e.Name).ToArray());
        var client = report.Entities.Single(e => e.Name == "Client");
        Assert.Equal(("directory_party", "directory_client"), (client.Root, client.RequiredParts.Single()));
        Assert.Equal(["directory_individual:partyType:IN", "directory_organisation:partyType:OR"], client.OptionalParts.Select(p => $"{p.Table}:{p.ChosenBy}:{p.Value}").ToArray());
        var party = report.Table("directory_party")!;
        Assert.Equal("skip", party.Columns.Single(c => c.Column == "owner_id").Use);
        Assert.Equal("secret", report.Table("directory_client")!.Columns.Single(c => c.Column == "api_token").Use);
        Assert.Equal("partyId", report.Table("directory_address")!.Columns.Single(c => c.Column == "party_id_id").Property);
        Assert.Equal("updatedAt", party.Columns.Single(c => c.Column == "date_modified").Timestamp!.As);
        Assert.Contains(report.Risks, r => r.Contains("dumpdata", StringComparison.Ordinal));
        Assert.DoesNotContain("directory_client\".\"api_token", string.Concat(report.Grants), StringComparison.Ordinal);

        // What is known of Django is answered; the owner's answer wins over it in a repeat, and what is not known stays open.
        Assert.Equal(["insertsWithoutColumnList:safe", "ormDropsUnknownColumns:safe", "copiesByPosition:", "triggers:"], report.Compatibility.Select(q => $"{q.Id}:{q.Answer}").ToArray());
        folder.Change(r => r.Compatibility[0].Answer = "breaks");
        await folder.ImportAsync(database);
        report = folder.Report();
        Assert.Equal(("breaks", null), (report.Compatibility[0].Answer, report.Compatibility[0].Why));
        Assert.NotNull(report.Compatibility[1].Why);
    }
}

[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlDbAdoptionTests(PostgreSqlFixture fixture, ITestOutputHelper output) : DbAdoptionContract(output)
{
    internal override Task<ImportDatabase> EmptyDatabaseAsync()
        => Task.FromResult(new ImportDatabase("postgresql", fixture.EmptyConnectionString(Guid.NewGuid().ToString("N")), "shop", () => new NpgsqlConnection(), []));

    private protected override List<string> Listen(DbConnection connection)
    {
        var messages = new List<string>();
        ((NpgsqlConnection)connection).Notice += (_, e) => messages.Add(e.Notice.MessageText);
        return messages;
    }

    [Fact]
    public async Task An_index_left_invalid_by_a_stopped_build_is_dropped_and_built_again()
    {
        const string Valid = "SELECT indisvalid::text FROM pg_catalog.pg_index WHERE indexrelid = to_regclass('shop.big_eolent_id_uq')";
        var database = await EmptyDatabaseAsync();
        await database.ExecuteAsync("CREATE SCHEMA shop");
        await database.ExecuteAsync("CREATE TABLE shop.big (id integer PRIMARY KEY, label varchar(20))");
        await database.ExecuteAsync("INSERT INTO shop.big SELECT g, 'x' FROM generate_series(1, 100) g");
        using var folder = new ImportFolder();
        await folder.ImportAsync(database);
        var adopt = AdoptionScripts.Parse(folder.Read("Shop.adopt.postgresql.sql"));
        var index = adopt.FindIndex(s => s.Sql.StartsWith("CREATE UNIQUE INDEX CONCURRENTLY", StringComparison.Ordinal));
        await using var connection = await database.OpenAsync();
        foreach (var step in adopt.Take(index))
        {
            await using var command = new NpgsqlCommand(step.Sql, (NpgsqlConnection)connection);
            await command.ExecuteNonQueryAsync();
        }

        // The build waits for a transaction that has written the table; ending it there leaves the index behind, invalid.
        await using (var holder = await database.OpenAsync())
        {
            await using var transaction = await holder.BeginTransactionAsync();
            await using var write = new NpgsqlCommand("UPDATE shop.big SET label = 'y' WHERE id = 1", (NpgsqlConnection)holder);
            await write.ExecuteNonQueryAsync();

            await using var builder = await database.OpenAsync();
            await using var build = new NpgsqlCommand(adopt[index].Sql, (NpgsqlConnection)builder);
            using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var running = build.ExecuteNonQueryAsync(stop.Token);
            while (!running.IsCompleted && (await database.ColumnAsync(Valid)).Count == 0)
            {
                await Task.Delay(20, stop.Token);
            }

            build.Cancel();
            await Assert.ThrowsAnyAsync<Exception>(() => running);
            await transaction.RollbackAsync();
        }

        Assert.Equal(["false"], await database.ColumnAsync(Valid));
        foreach (var step in adopt)
        {
            await using var command = new NpgsqlCommand(step.Sql, (NpgsqlConnection)connection);
            await command.ExecuteNonQueryAsync();
        }

        Assert.Equal(["true"], await database.ColumnAsync(Valid));
    }
}

[Collection("postgresql")]
[Trait("Category", "Database")]
public sealed class PostgreSqlDbImportAgainTests(PostgreSqlFixture fixture) : DbImportAgainContract
{
    internal override Task<ImportDatabase> EmptyDatabaseAsync()
        => Task.FromResult(new ImportDatabase("postgresql", fixture.EmptyConnectionString(Guid.NewGuid().ToString("N")), "shop", () => new NpgsqlConnection(), []));
}
