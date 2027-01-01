using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Cli.Db;

namespace Eolent.DbImport.Contract;

/// <summary>Importing again after the schema changed, and <c>db adopt</c>, on the sample shop.</summary>
public abstract class DbImportAgainContract
{
    internal abstract Task<ImportDatabase> EmptyDatabaseAsync();

    private static string Name(ImportDatabase database)
    {
        using var connection = database.Create();
        connection.ConnectionString = database.ConnectionString;
        connection.Open();
        return connection.Database;
    }

    private static Task<List<string>> SchemaAsync(ImportDatabase database) => DbImportContract.SnapshotAsync(database);

    // The shop imported, with the owner's word that its application stands the adoption.
    private async Task<(ImportDatabase Database, ImportFolder Folder)> ImportedAsync()
    {
        var database = await EmptyDatabaseAsync();
        await database.LoadAsync(DbImportContract.Script($"sample-shop.{database.Provider}.sql"));
        var folder = new ImportFolder();
        await folder.ImportAsync(database);
        folder.Change(r => r.Compatibility.ForEach(q => q.Answer = "safe"));
        await folder.ImportAsync(database);
        return (database, folder);
    }

    private static void Generated(ImportFolder folder)
        => File.WriteAllText(GeneratedRecord.PathOf(Path.GetDirectoryName(folder.PathOf("Shop.import.json"))!, "Shop"), new GeneratedRecord { Report = folder.Report() }.ToJson());

    [Fact]
    public async Task A_repeat_after_the_schema_changed_keeps_the_answers_and_says_what_changed()
    {
        var (database, folder) = await ImportedAsync();
        using var _ = folder;
        folder.Change(report =>
        {
            report.Entities.Single(e => e.Root == "customers").Name = "Buyer";
            report.Entities.Single(e => e.Root == "customers").SortBy = ["fullName"];
            report.Table("orders")!.Decision = "skip";
        });
        await folder.ImportAsync(database);
        Generated(folder);
        await database.ExecuteAsync("ALTER TABLE shop.products ADD note varchar(100) NULL");
        await database.ExecuteAsync("ALTER TABLE shop.customers DROP COLUMN full_name");
        await database.ExecuteAsync("CREATE TABLE shop.brands (brand_id integer NOT NULL PRIMARY KEY, name varchar(50) NOT NULL)");

        Assert.Equal(1, await folder.RunAsync(database, "--module", "Shop", "--dry-run"));
        Assert.Contains("nothing is written (--dry-run)", folder.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(folder.PathOf("Shop.changes.md")));

        Assert.Equal(1, await folder.RunAsync(database, "--module", "Shop"));

        Assert.Contains("[stop] change: column customers.full_name removed", folder.Output, StringComparison.Ordinal);
        Assert.Contains("[information] change: column products.note new, nullable", folder.Output, StringComparison.Ordinal);
        Assert.Contains("[information] change: table brands new", folder.Output, StringComparison.Ordinal);
        var changes = folder.Read("Shop.changes.md");
        Assert.Contains("- STOP: column customers.full_name removed", changes, StringComparison.Ordinal);
        var report = folder.Report();
        var buyer = report.Entities.Single(e => e.Root == "customers");
        Assert.Equal("Buyer", buyer.Name);
        Assert.DoesNotContain("fullName", buyer.SortBy ?? []);
        Assert.NotEqual("fullName", buyer.DisplayField);
        Assert.Equal("skip", report.Table("orders")!.Decision);
        Assert.All(report.Compatibility, q => Assert.Equal("safe", q.Answer));
        Assert.Contains(report.Entities, e => e.Root == "brands");
        ImportModel.Build(report);

        // The code is still the old one, so the next import says it again.
        Assert.Equal(1, await folder.RunAsync(database, "--module", "Shop"));
        Assert.Contains("column customers.full_name removed", folder.Read("Shop.changes.md"), StringComparison.Ordinal);

        // A table that --tables no longer names is said to be left out, not to have lost its key.
        Assert.Equal(1, await folder.RunAsync(database, "--module", "Shop", "--tables", "products,customers"));
        Assert.Contains("table categories is left out now: not chosen (--tables)", folder.Read("Shop.changes.md"), StringComparison.Ordinal);
        Assert.DoesNotContain("key of ", folder.Read("Shop.changes.md"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_generated_code_a_change_is_information_and_a_type_that_no_answer_fits_does_not_stop_the_import()
    {
        var (database, folder) = await ImportedAsync();
        using var _ = folder;
        folder.Change(report => report.Table("orders")!.Columns.Single(c => c.Column == "status").Codes!.ForEach(c => c.Name = "Code" + c.Value));
        await folder.ImportAsync(database);
        await database.ExecuteAsync(database.Provider == "postgresql"
            ? "ALTER TABLE shop.customers ALTER COLUMN full_name TYPE varchar(300)"
            : "ALTER TABLE shop.customers ALTER COLUMN full_name nvarchar(300) NOT NULL");

        await folder.ImportAsync(database);

        Assert.Contains("[information] change: column customers.full_name changed from ", folder.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("[stop]", folder.Output, StringComparison.Ordinal);
        Assert.All(folder.Report().Table("orders")!.Columns.Single(c => c.Column == "status").Codes!, c => Assert.Equal("Code" + c.Value, c.Name));
    }

    [Fact]
    public async Task Adopt_shows_what_it_would_run_and_runs_it_only_for_the_typed_name()
    {
        var (database, folder) = await ImportedAsync();
        using var _ = folder;
        var before = await SchemaAsync(database);
        var name = Name(database);

        Assert.Equal(0, await folder.AdoptAsync(database));
        Assert.Contains("Database: " + name, folder.Shown, StringComparison.Ordinal);
        Assert.Contains("ADD ", folder.Shown, StringComparison.Ordinal);
        Assert.Contains("nothing was run", folder.Output, StringComparison.Ordinal);

        Assert.Equal(1, await folder.AdoptAsync(database, "--apply"));
        Assert.Contains("--database", folder.Output, StringComparison.Ordinal);
        folder.Typed = "another";
        Assert.Equal(1, await folder.AdoptAsync(database, "--apply"));
        Assert.Equal(1, await folder.AdoptAsync(database, "--apply", "--database", "another"));
        Assert.Equal(before, await SchemaAsync(database));
        Assert.False(File.Exists(folder.PathOf("Shop.applied.json")));

        folder.Typed = name;
        var exit = await folder.AdoptAsync(database, "--apply");
        Assert.True(exit == 0, folder.Output);
        Assert.Equal(["0"], await database.ColumnAsync("SELECT COUNT(*) FROM shop.products WHERE eolent_id IS NULL"));
        Assert.Contains("\"outcome\": \"applied\"", folder.Read("Shop.applied.json"), StringComparison.Ordinal);
        if (database.Provider == "sqlserver")
        {
            Assert.Contains("--window", folder.Output, StringComparison.Ordinal);
            exit = await folder.AdoptAsync(database, "--window", "--apply");
            Assert.True(exit == 0, folder.Output);
        }

        // Again: the statements see that everything is there.
        exit = await folder.AdoptAsync(database, "--apply");
        Assert.True(exit == 0, folder.Output);

        // A table that the module does not import is none of the script's business, the rollback's least of all.
        await database.ExecuteAsync("CREATE TABLE shop.brands (brand_id integer NOT NULL PRIMARY KEY, name varchar(50) NOT NULL)");
        folder.Typed = null;
        exit = await folder.AdoptAsync(database, "--rollback", "--apply", "--database", name);
        Assert.True(exit == 0, folder.Output);
        Assert.Contains("In one transaction", folder.Shown, StringComparison.Ordinal);
        await database.ExecuteAsync("DROP TABLE shop.brands");
        Assert.Equal(before, await SchemaAsync(database));
    }

    [Fact]
    public async Task Adopt_refuses_an_unanswered_question_an_edited_script_and_a_database_that_changed()
    {
        var (database, folder) = await ImportedAsync();
        using var _ = folder;
        folder.Typed = Name(database);
        var before = await SchemaAsync(database);
        var script = folder.PathOf($"Shop.adopt.{database.Provider}.sql");
        var text = File.ReadAllText(script);

        File.WriteAllText(script, text + "\n-- step 999: one more\nDELETE FROM shop.order_lines;\n");
        Assert.Equal(1, await folder.AdoptAsync(database, "--apply"));
        Assert.Contains("is not the script", folder.Output, StringComparison.Ordinal);
        File.WriteAllText(script, text);

        folder.Change(r => r.Compatibility[0].Answer = "breaks");
        Assert.Equal(1, await folder.AdoptAsync(database, "--apply"));
        Assert.Contains(folder.Report().Compatibility[0].Id + " [breaks]", folder.Output, StringComparison.Ordinal);
        folder.Change(r => r.Compatibility[0].Answer = "safe");
        Assert.Equal(before, await SchemaAsync(database));

        await database.ExecuteAsync("ALTER TABLE shop.products ADD note varchar(100) NULL");
        var changed = await SchemaAsync(database);
        Assert.Equal(1, await folder.AdoptAsync(database, "--apply"));
        Assert.Contains("the database changed since the import", folder.Output, StringComparison.Ordinal);
        Assert.Contains("column products.note new", folder.Output, StringComparison.Ordinal);
        Assert.Equal(changed, await SchemaAsync(database));
        Assert.Equal(2, await database.ColumnAsync("SELECT COUNT(*) FROM shop.order_lines").ContinueWith(t => int.Parse(t.Result[0], System.Globalization.CultureInfo.InvariantCulture), TaskScheduler.Default));
    }

    [Fact]
    public async Task A_rollback_that_cannot_end_leaves_everything_as_it_was_and_one_waits_for_a_table_in_use()
    {
        var (database, folder) = await ImportedAsync();
        using var _ = folder;
        folder.Typed = Name(database);
        Assert.True(await folder.AdoptAsync(database, "--apply") == 0, folder.Output);
        if (database.Provider == "sqlserver")
        {
            Assert.True(await folder.AdoptAsync(database, "--window", "--apply") == 0, folder.Output);
        }

        // Somebody else's table now names categories by the identifier: the index of the last table cannot be dropped.
        await database.ExecuteAsync("CREATE SCHEMA other");
        await database.ExecuteAsync("CREATE TABLE other.links (category uuid_type REFERENCES shop.categories (eolent_id))".Replace("uuid_type", database.Provider == "postgresql" ? "uuid" : "uniqueidentifier", StringComparison.Ordinal));
        var adopted = await SchemaAsync(database);

        Assert.Equal(1, await folder.AdoptAsync(database, "--rollback", "--apply"));

        Assert.Contains("nothing of the script is applied", folder.Output, StringComparison.Ordinal);
        Assert.Equal(adopted, await SchemaAsync(database));
        // The record has the code of the refusal where the driver gives one, not the database's words, which can quote what a row holds.
        var applied = folder.Read("Shop.applied.json");
        Assert.Contains(database.Provider == "postgresql" ? "\"outcome\": \"failed (SQL state 2BP01)\"" : "\"outcome\": \"failed", applied, StringComparison.Ordinal);
        Assert.DoesNotContain("links", applied, StringComparison.Ordinal);

        await database.ExecuteAsync("DROP TABLE other.links");
        await using var user = await database.OpenAsync();
        await using var reading = await user.BeginTransactionAsync();
        await using (var command = user.CreateCommand())
        {
            command.Transaction = reading;
            command.CommandText = database.Provider == "postgresql" ? "SELECT COUNT(*) FROM shop.categories" : "SELECT COUNT(*) FROM shop.categories WITH (TABLOCK, HOLDLOCK)";
            await command.ExecuteScalarAsync();
        }

        var rollback = folder.AdoptAsync(database, "--rollback", "--apply");
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.False(rollback.IsCompleted);
        await reading.CommitAsync();
        Assert.True(await rollback == 0, folder.Output);
        Assert.Equal(["0"], await database.ColumnAsync("SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'shop' AND column_name IN ('eolent_id', 'eolent_version')"));
    }
}
