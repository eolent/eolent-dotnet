using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Cli;
using Eolent.Cli.Db;
using Eolent.Cli.Hosting;

namespace Eolent.DbImport.Contract;

/// <summary>One database of one server that the import is run against.</summary>
internal sealed record ImportDatabase(string Provider, string ConnectionString, string Schema, Func<DbConnection> Create, string[] ExtraArguments)
{
    public async Task<DbConnection> OpenAsync()
    {
        var connection = Create();
        connection.ConnectionString = ConnectionString;
        await connection.OpenAsync();
        return connection;
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Runs a script whose batches are separated by GO lines (a PostgreSQL script has none).</summary>
    public async Task LoadAsync(string script)
    {
        foreach (var batch in System.Text.RegularExpressions.Regex.Split(script, @"^GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline).Where(b => b.Trim().Length > 0))
        {
            await ExecuteAsync(batch);
        }
    }

    public async Task<List<string>> ColumnAsync(string sql)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync())
        {
            values.Add(Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture)!);
        }

        return values;
    }

    public async Task<DbSchema> ReadAsync()
    {
        await using var connection = await OpenAsync();
        var kind = Provider == "postgresql" ? DbKind.PostgreSql : DbKind.SqlServer;
        return await SchemaReader.Create(kind, connection, Schema).ReadAsync(default);
    }
}

/// <summary>A folder in which the command runs as a person would run it.</summary>
internal sealed class ImportFolder : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-db-" + Guid.NewGuid().ToString("N"));

    public ImportFolder() => Directory.CreateDirectory(_root);

    public string Output { get; private set; } = "";

    public string PathOf(string file) => Path.Combine(_root, "import", file);

    /// <summary>Removes everything the command wrote, the report with its answers included.</summary>
    public void Forget() => Directory.Delete(Path.Combine(_root, "import"), true);

    public string Read(string file) => File.ReadAllText(PathOf(file));

    public ImportReport Report(string module = "Shop") => ImportReport.Parse(Read(module + ".import.json"), module);

    public void Change(Action<ImportReport> change, string module = "Shop")
    {
        var report = Report(module);
        change(report);
        File.WriteAllText(PathOf(module + ".import.json"), report.ToJson());
    }

    /// <summary>What a person at a terminal types when asked; null, as where there is no terminal.</summary>
    public string? Typed { get; set; }

    /// <summary>What the command showed a person: the questions and, of <c>db adopt</c>, the statements.</summary>
    public string Shown { get; private set; } = "";

    public Task<int> RunAsync(ImportDatabase database, params string[] arguments)
        => CommandAsync(database, ["db", "import", "--connection", "SHOP_DB", "--provider", database.Provider, "--schema", database.Schema, .. database.ExtraArguments, .. arguments]);

    public Task<int> AdoptAsync(ImportDatabase database, params string[] arguments)
        => CommandAsync(database, ["db", "adopt", "--module", "Shop", "--connection", "SHOP_DB", .. database.ExtraArguments, .. arguments]);

    private async Task<int> CommandAsync(ImportDatabase database, string[] line)
    {
        var writer = new StringWriter();
        var shown = new StringWriter();
        var hosting = new HostingEnvironment { Variable = name => name == "SHOP_DB" ? database.ConnectionString : null, ReadSecret = static _ => null, Prompt = shown, Ask = _ => Typed };
        var app = new CliApp(new ProcessRunner(), writer, hosting);
        var exit = await app.RunAsync(line, _root);
        (Output, Shown) = (writer.ToString(), shown.ToString());
        return exit;
    }

    public async Task ImportAsync(ImportDatabase database, params string[] arguments)
    {
        var exit = await RunAsync(database, ["--module", "Shop", .. arguments]);
        Assert.True(exit == 0, Output);
    }

    /// <summary>Everything the command wrote, to search for what must not be there.</summary>
    public string Everything() => Output + string.Concat(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Select(File.ReadAllText));

    public void Dispose() => Directory.Delete(_root, true);
}

/// <summary>The reader, the report and the command on the sample shop of the specification's conformance fixtures (a copy of its scripts).</summary>
public abstract class DbImportContract
{
    internal abstract Task<ImportDatabase> EmptyDatabaseAsync();

    private protected async Task<ImportDatabase> ShopAsync()
    {
        var database = await EmptyDatabaseAsync();
        await database.LoadAsync(Script($"sample-shop.{database.Provider}.sql"));
        return database;
    }

    internal static string Script(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "DbImport", name));

    private static ReportColumn Column(ImportReport report, string table, string column) => report.Table(table)!.Columns.Single(c => c.Column == column);

    [Fact]
    public async Task The_sample_shop_gives_a_report_with_its_records_codes_and_open_answers()
    {
        var database = await ShopAsync();
        using var folder = new ImportFolder();

        await folder.ImportAsync(database);

        var report = folder.Report();
        Assert.Equal("a view", report.Table("product_list")!.Reason);
        Assert.Equal("a composite primary key", report.Table("order_lines")!.Reason);
        Assert.Equal(
            ["categories:", "customers:", "orders:", "parties:party_companies", "parties:party_customers", "parties:party_persons", "parties:party_suppliers", "parties:", "products:"],
            report.Entities.Select(e => e.Root + ":" + string.Join(',', e.RequiredParts)).ToArray());
        var root = Assert.Single(report.Entities, e => e.RootOnly);
        Assert.Equal(("Party", "Parties", "name"), (root.Name, root.Plural, root.DisplayField));
        Assert.Contains(report.Entities, e => e is { Name: "PartyCustomer", Plural: "PartyCustomers" });
        Assert.All(report.Entities, e => Assert.False(e.Writing.Enabled || e.Delete));

        Assert.Equal(["C", "P"], Column(report, "parties", "kind").Codes!.Select(c => c.Value).ToArray());
        Assert.Equal(["new", "paid", "shipped"], Column(report, "orders", "status").Codes!.Select(c => c.Value).ToArray());
        // Names, addresses and unique values are never read, however short and repetitive the rows are.
        Assert.Null(Column(report, "customers", "full_name").Codes);
        Assert.Null(Column(report, "products", "sku").Codes);

        Assert.Equal(("key", null, "add"), (Column(report, "categories", "category_id").Use, Column(report, "categories", "category_id").Property, report.Table("categories")!.Adoption!.Identifier));
        Assert.Equal(("reference", "parentId", "categories"), (Column(report, "categories", "parent_id").Use, Column(report, "categories", "parent_id").Property, Column(report, "categories", "parent_id").References!.Table));
        Assert.Equal("none", report.Table("party_customers")!.Adoption!.Identifier);
        Assert.Equal(1, report.Table("parties")!.RowsWithoutPart);
        Assert.Equal("configured (UTC by default)", Column(report, "orders", "ordered_at").Zone);
        Assert.Null(Column(report, "customers", "created_at").Zone);
        Assert.Equal(("createdAt", null), (Column(report, "customers", "created_at").Timestamp!.As, Column(report, "customers", "created_at").Timestamp!.Confirmed));
        Assert.Equal("sourceCreatedAt", Column(report, "customers", "created_at").Property);
        Assert.NotNull(Column(report, "party_customers", "price_level").Required);
        Assert.Null(Column(report, "products", "added_on").Required);
        Assert.All(report.Compatibility, q => Assert.Null(q.Answer));
        Assert.True(report.Space.ExtraBytes > 0);
        Assert.Contains(report.Grants, g => g.StartsWith("GRANT SELECT ON", StringComparison.Ordinal) && g.Contains("parties", StringComparison.Ordinal));
        Assert.Contains(report.Grants, g => g.StartsWith("ALTER ", StringComparison.Ordinal) && g.Contains("eolent_app", StringComparison.Ordinal) && g.EndsWith("= eolent;", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Grants, g => g.Contains("INSERT", StringComparison.Ordinal) || g.Contains("order_lines", StringComparison.Ordinal));
        Assert.DoesNotContain("Jana", folder.Everything(), StringComparison.Ordinal);
        Assert.DoesNotContain("example.com", folder.Everything(), StringComparison.Ordinal);
        Assert.DoesNotContain(database.ConnectionString, folder.Everything(), StringComparison.Ordinal);
        Assert.Contains("One program should write a table at a time", folder.Read("Shop.import.md"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reference_is_marked_enforced_only_when_the_database_holds_every_row_to_it()
    {
        var database = await EmptyDatabaseAsync();
        await database.ExecuteAsync("CREATE SCHEMA shop");
        await database.ExecuteAsync("CREATE TABLE shop.kinds (kind_id int PRIMARY KEY)");
        await database.ExecuteAsync("CREATE TABLE shop.things (thing_id int PRIMARY KEY, kind_id int NOT NULL CONSTRAINT held REFERENCES shop.kinds, old_kind_id int NOT NULL)");
        await database.ExecuteAsync("INSERT INTO shop.things (thing_id, kind_id, old_kind_id) SELECT 1, 1, 1 WHERE 1 = 0");
        // A key that was added without looking at the rows there are: they may name a record that is gone.
        await database.ExecuteAsync(database.Provider == "postgresql"
            ? "ALTER TABLE shop.things ADD CONSTRAINT unchecked FOREIGN KEY (old_kind_id) REFERENCES shop.kinds (kind_id) NOT VALID"
            : "ALTER TABLE shop.things WITH NOCHECK ADD CONSTRAINT unchecked FOREIGN KEY (old_kind_id) REFERENCES shop.kinds (kind_id)");
        using var folder = new ImportFolder();

        await folder.ImportAsync(database);

        var report = folder.Report();
        Assert.True(Column(report, "things", "kind_id").References!.Enforced);
        Assert.Null(Column(report, "things", "old_kind_id").References!.Enforced);
        Assert.Contains("no enforced foreign key", folder.Read("Shop.import.md"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_key_that_a_trigger_table_takes_from_a_default_is_named_before_writing_is_switched_on()
    {
        var database = await EmptyDatabaseAsync();
        var postgres = database.Provider == "postgresql";
        await database.ExecuteAsync("CREATE SCHEMA shop");
        await database.ExecuteAsync("CREATE SEQUENCE shop.numbers AS int START WITH 1");
        var next = postgres ? "nextval('shop.numbers')" : "NEXT VALUE FOR shop.numbers";
        await database.ExecuteAsync($"CREATE TABLE shop.drawn (id int PRIMARY KEY DEFAULT {next}, label varchar(20))");
        await database.ExecuteAsync($"CREATE TABLE shop.counted (id int {(postgres ? "GENERATED ALWAYS AS IDENTITY" : "IDENTITY")} PRIMARY KEY, label varchar(20))");
        foreach (var table in new[] { "drawn", "counted" })
        {
            if (postgres)
            {
                await database.ExecuteAsync($"CREATE FUNCTION shop.{table}_noop() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$");
                await database.ExecuteAsync($"CREATE TRIGGER {table}_noop BEFORE INSERT ON shop.{table} FOR EACH ROW EXECUTE FUNCTION shop.{table}_noop()");
            }
            else
            {
                await database.ExecuteAsync($"CREATE TRIGGER shop.{table}_noop ON shop.{table} AFTER INSERT AS SET NOCOUNT ON");
            }
        }

        using var folder = new ImportFolder();
        await folder.ImportAsync(database);

        var report = folder.Report();
        Assert.True(report.Table("drawn")!.Key!.FromDefault);
        Assert.False(report.Table("counted")!.Key!.FromDefault);
        var named = report.Risks.Where(r => r.Contains("only for an identity column", StringComparison.Ordinal)).ToList();
        if (postgres)
        {
            Assert.Empty(named);
        }
        else
        {
            Assert.EndsWith(": drawn.", Assert.Single(named), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_import_changes_nothing_in_the_database()
    {
        var database = await ShopAsync();
        var before = await SnapshotAsync(database);
        using var folder = new ImportFolder();

        await folder.ImportAsync(database);

        Assert.Equal(before, await SnapshotAsync(database));
    }

    [Fact]
    public async Task A_repeat_keeps_the_answers_and_changes_nothing()
    {
        var database = await ShopAsync();
        using var folder = new ImportFolder();
        await folder.ImportAsync(database);
        var first = folder.Read("Shop.import.json");
        await folder.ImportAsync(database);
        Assert.Equal(first, folder.Read("Shop.import.json"));

        folder.Change(report =>
        {
            report.Compatibility[0].Answer = "safe";
            var parties = report.Entities.Where(e => e.Root == "parties").ToList();
            var customer = parties.Single(e => e.RequiredParts is ["party_customers"]);
            var supplier = parties.Single(e => e.RequiredParts is ["party_suppliers"]);
            report.Entities.RemoveAll(e => e.RequiredParts is ["party_persons"] or ["party_companies"]);
            foreach (var entity in new[] { customer, supplier })
            {
                entity.OptionalParts = [new() { Table = "party_companies", ChosenBy = "kind", Value = "C" }, new() { Table = "party_persons", ChosenBy = "kind", Value = "P" }];
            }

            customer.Name = "Buyer";
            customer.Plural = "Buyers";
            customer.Writing = new ReportWriting { Enabled = true, OtherApplicationKeepsOtherDataUpToDate = "no", OtherApplicationStoppedWriting = "yes" };
            foreach (var code in Column(report, "parties", "kind").Codes!)
            {
                code.Name = code.Value == "P" ? "Person" : "Company";
            }

            Column(report, "parties", "name").Property = "displayName";
            Column(report, "parties", "registered_on").Required!.Answer = "timeOfCreate";
            Column(report, "parties", "name").Required!.Answer = "request";
            Column(report, "parties", "kind").Required!.Answer = "request";
            Column(report, "party_customers", "credit_limit").Required!.Answer = "request";
            Column(report, "party_companies", "registration_no").Required!.Answer = "request";
            (Column(report, "party_customers", "price_level").Required!.Answer, Column(report, "party_customers", "price_level").Required!.Value) = ("fixed", "1");
            Column(report, "customers", "created_at").Timestamp!.Confirmed = true;
            Column(report, "products", "sku").Use = "skip";
        });
        await folder.ImportAsync(database);
        var answered = folder.Read("Shop.import.json");
        var report = folder.Report();

        Assert.Equal("safe", report.Compatibility[0].Answer);
        var customer = report.Entities.Single(e => e.Name == "Buyer");
        Assert.Equal(2, customer.OptionalParts.Count);
        Assert.Null(customer.Note);
        Assert.DoesNotContain(report.Entities, e => e.RequiredParts is ["party_persons"]);
        Assert.Equal("Company", Column(report, "parties", "kind").Codes![0].Name);
        Assert.Equal("displayName", Column(report, "parties", "name").Property);
        Assert.Equal("skip", Column(report, "products", "sku").Use);
        Assert.True(Column(report, "customers", "created_at").Timestamp!.Confirmed);
        Assert.DoesNotContain(report.Problems, p => p.Contains("Buyer", StringComparison.Ordinal));
        Assert.Contains(report.Grants, g => g.StartsWith("GRANT SELECT, INSERT, UPDATE ON", StringComparison.Ordinal) && g.Contains("party_customers", StringComparison.Ordinal));
        Assert.Contains(report.Grants, g => g.StartsWith("GRANT SELECT ON", StringComparison.Ordinal) && g.Contains("party_suppliers", StringComparison.Ordinal));

        await folder.ImportAsync(database);
        Assert.Equal(answered, folder.Read("Shop.import.json"));
    }

    [Fact]
    public async Task A_table_that_is_left_out_takes_its_entities_out_of_the_scripts_until_it_is_back()
    {
        var database = await ShopAsync();
        using var folder = new ImportFolder();
        await folder.ImportAsync(database);
        var first = folder.Read($"Shop.adopt.{database.Provider}.sql");

        folder.Change(report => report.Table("products")!.Decision = "skip");
        await folder.ImportAsync(database);
        var without = folder.Read("Shop.import.json");
        Assert.DoesNotContain("products", folder.Read($"Shop.adopt.{database.Provider}.sql"), StringComparison.Ordinal);
        Assert.Contains(folder.Report().Problems, p => p.StartsWith("the entity Product is left out", StringComparison.Ordinal));
        Assert.DoesNotContain(ImportModel.Open(folder.Report()), line => line.Contains("is left out", StringComparison.Ordinal));
        await folder.ImportAsync(database);
        Assert.Equal(without, folder.Read("Shop.import.json"));

        folder.Change(report => report.Table("products")!.Decision = "import");
        await folder.ImportAsync(database);
        Assert.Equal(first, folder.Read($"Shop.adopt.{database.Provider}.sql"));
    }

    [Fact]
    public async Task A_reference_to_a_root_of_an_earlier_module_names_the_entity_over_it()
    {
        var database = await ShopAsync();
        await database.ExecuteAsync($"CREATE TABLE {database.Schema}.addresses (address_id int NOT NULL PRIMARY KEY, party_id int NOT NULL REFERENCES {database.Schema}.parties (party_id))");
        using var folder = new ImportFolder();
        Assert.Equal(0, await folder.RunAsync(database, "--module", "Catalog", "--tables", "parties,party_companies,party_customers,party_persons,party_suppliers"));
        // An optional part has no entity of its own; it is still the earlier module's table.
        folder.Change(
            report =>
            {
                report.Entities.RemoveAll(e => e.RequiredParts is ["party_persons"]);
                report.Entities.Single(e => e.RequiredParts is ["party_customers"]).OptionalParts = [new() { Table = "party_persons", ChosenBy = "kind", Value = "P" }];
            },
            "Catalog");

        await folder.ImportAsync(database);

        var report = folder.Report();
        Assert.Equal(("Catalog", "Party"), (Column(report, "addresses", "party_id").References!.Module, Column(report, "addresses", "party_id").References!.Entity));
        Assert.Equal("imported by the module Catalog", report.Table("party_persons")!.Reason);
    }

    [Fact]
    public async Task A_table_that_an_earlier_module_holds_in_no_entity_is_not_said_to_be_imported()
    {
        var database = await ShopAsync();
        using var folder = new ImportFolder();
        Assert.Equal(0, await folder.RunAsync(database, "--module", "Catalog", "--tables", "parties,party_companies,party_customers,party_persons,party_suppliers"));
        folder.Change(report => report.Entities.RemoveAll(e => e.RequiredParts is ["party_persons"]), "Catalog");

        await folder.ImportAsync(database);

        var reason = folder.Report().Table("party_persons")!.Reason!;
        Assert.DoesNotContain("imported by", reason, StringComparison.Ordinal);
        Assert.Contains("the module Catalog, which holds it in no entity", reason, StringComparison.Ordinal);
        Assert.Equal("imported by the module Catalog", folder.Report().Table("parties")!.Reason);

        // What the reason tells the owner to do works.
        folder.Change(report => report.Table("party_persons")!.Decision = "skip", "Catalog");
        await folder.ImportAsync(database);
        Assert.Equal("import", folder.Report().Table("party_persons")!.Decision);
    }

    [Theory]
    [InlineData("party_persons")]
    [InlineData("party_companies,party_persons")]
    public async Task A_table_described_as_a_part_stays_with_an_entity(string parts)
    {
        var database = await ShopAsync();
        using var folder = new ImportFolder();
        var names = parts.Split(',');
        var description = Path.Combine(Path.GetTempPath(), "eolent-describe-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(description, "{ \"tables\": { " + string.Join(", ", names.Select(n => $"\"{n}\": {{ \"partOf\": {{ \"chosenBy\": \"kind\", \"value\": \"{n[6]}\" }} }}")) + " } }");
        try
        {
            await folder.ImportAsync(database, "--tables", "parties," + parts, "--describe", description);

            var entity = Assert.Single(folder.Report().Entities);
            Assert.Equal(("Party", "parties", false), (entity.Name, entity.Root, entity.RootOnly));
            Assert.Empty(entity.RequiredParts);
            Assert.Equal(names, entity.OptionalParts.Select(p => p.Table).ToArray());
            Assert.All(entity.OptionalParts, p => Assert.NotNull(p.Value));
        }
        finally
        {
            File.Delete(description);
        }
    }

    [Fact]
    public async Task A_repeat_without_tables_keeps_the_choice_and_asks_nothing_of_the_tables_left_out()
    {
        var database = await ShopAsync();
        using var folder = new ImportFolder();
        await folder.ImportAsync(database, "--tables", "categories");
        var chosen = folder.Read("Shop.import.json");

        await folder.ImportAsync(database);

        Assert.Equal(chosen, folder.Read("Shop.import.json"));
        Assert.Empty(folder.Report().Problems);
    }

    [Fact]
    public async Task A_table_that_tables_leaves_out_keeps_the_owners_answers()
    {
        var database = await ShopAsync();
        using var folder = new ImportFolder();
        await folder.ImportAsync(database);
        folder.Change(report =>
        {
            Column(report, "products", "sku").Use = "skip";
            Column(report, "products", "name").Property = "title";
            Column(report, "products", "name").Required!.Answer = "request";
        });
        await folder.ImportAsync(database, "--tables", "categories");
        await folder.ImportAsync(database, "--tables", "categories");

        await folder.ImportAsync(database, "--tables", "categories,products");

        var report = folder.Report();
        Assert.Equal("import", report.Table("products")!.Decision);
        Assert.Equal(("skip", "title", "request"), (Column(report, "products", "sku").Use, Column(report, "products", "name").Property, Column(report, "products", "name").Required!.Answer));
    }

    [Fact]
    public async Task Tables_whose_keys_refer_to_each_other_are_reported()
    {
        var database = await EmptyDatabaseAsync();
        await database.ExecuteAsync($"CREATE SCHEMA {database.Schema}");
        foreach (var sql in new[]
        {
            "CREATE TABLE shop.a_side (id int NOT NULL PRIMARY KEY)",
            "CREATE TABLE shop.b_side (id int NOT NULL PRIMARY KEY REFERENCES shop.a_side (id))",
            "ALTER TABLE shop.a_side ADD FOREIGN KEY (id) REFERENCES shop.b_side (id)",
            "CREATE TABLE shop.c_below (id int NOT NULL PRIMARY KEY REFERENCES shop.b_side (id))",
            "CREATE TABLE shop.d_note (id int NOT NULL PRIMARY KEY, a_id int NOT NULL REFERENCES shop.a_side (id))",
        })
        {
            await database.ExecuteAsync(sql);
        }

        using var folder = new ImportFolder();

        await folder.ImportAsync(database);

        var report = folder.Report();
        var problem = Assert.Single(report.Problems);
        Assert.StartsWith("a_side and b_side: their primary keys refer to each other", problem, StringComparison.Ordinal);
        Assert.Contains("c_below", problem, StringComparison.Ordinal);
        Assert.Equal(["d_note"], report.Entities.Select(e => e.Root).ToArray());
        Assert.Equal("skip", Column(report, "d_note", "a_id").Use);

        folder.Change(r =>
        {
            foreach (var table in r.Tables.Where(t => t.Table != "d_note"))
            {
                table.Decision = "skip";
            }
        });
        await folder.ImportAsync(database);
        Assert.Empty(folder.Report().Problems);
    }

    [Theory]
    [InlineData("total", "field")]
    [InlineData("seq", "field")]
    [InlineData("id", "skip")]
    [InlineData("id", "field")]
    public async Task What_the_database_decides_cannot_be_answered_otherwise(string column, string use)
    {
        var database = await EmptyDatabaseAsync();
        await database.ExecuteAsync($"CREATE SCHEMA {database.Schema}");
        await database.ExecuteAsync(database.Provider == "postgresql"
            ? "CREATE TABLE shop.things (id int PRIMARY KEY, price int NOT NULL, seq int GENERATED ALWAYS AS IDENTITY, total int GENERATED ALWAYS AS (price * 2) STORED)"
            : "CREATE TABLE shop.things (id int NOT NULL PRIMARY KEY, price int NOT NULL, seq int IDENTITY, total AS (price * 2))");
        using var folder = new ImportFolder();
        await folder.ImportAsync(database);
        folder.Change(report => Column(report, "things", column).Use = use);
        var edited = folder.Read("Shop.import.json");

        Assert.Equal(1, await folder.RunAsync(database, "--module", "Shop"));

        Assert.Contains("things." + column, folder.Output, StringComparison.Ordinal);
        Assert.Equal(edited, folder.Read("Shop.import.json"));
    }

    [Fact]
    public async Task An_index_of_the_adoptions_name_on_another_column_does_not_make_eolent_id_the_adoptions()
    {
        var database = await ShopAsync();
        var type = database.Provider == "postgresql" ? "uuid" : "uniqueidentifier";
        var index = AdoptionMarks.IndexName(database.Provider == "postgresql" ? DbKind.PostgreSql : DbKind.SqlServer, "categories");
        await database.ExecuteAsync($"ALTER TABLE {database.Schema}.categories ADD eolent_id {type} NULL");
        await database.ExecuteAsync($"CREATE UNIQUE INDEX {index} ON {database.Schema}.categories (name)");
        using var folder = new ImportFolder();

        Assert.Equal(1, await folder.RunAsync(database, "--module", "Shop"));

        Assert.Contains("no mark of this adoption", folder.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Who_did_something_is_not_read_for_codes_and_a_large_table_is_not_read_through()
    {
        var database = await ShopAsync();
        string[] actors = ["owner", "created_by", "assigned_to", "sales_rep", "agent"];
        await database.ExecuteAsync($"CREATE TABLE {database.Schema}.tickets (id int PRIMARY KEY, status varchar(3) NOT NULL, {string.Join(", ", actors.Select(a => a + " varchar(3) NOT NULL"))})");
        await database.ExecuteAsync($"CREATE TABLE {database.Schema}.ticket_notes (id int PRIMARY KEY REFERENCES {database.Schema}.tickets (id))");
        foreach (var (id, status) in new[] { (1, "new"), (2, "new"), (3, "old"), (4, "old") })
        {
            await database.ExecuteAsync($"INSERT INTO {database.Schema}.tickets (id, status, {string.Join(", ", actors)}) VALUES ({id}, '{status}', {string.Join(", ", actors.Select(_ => "'jd'"))})");
        }

        await database.ExecuteAsync($"INSERT INTO {database.Schema}.ticket_notes (id) VALUES (1)");
        await database.ExecuteAsync($"INSERT INTO {database.Schema}.ticket_notes (id) VALUES (2)");

        async Task<DbSchema> ReadAsync(long limit)
        {
            await using var connection = await database.OpenAsync();
            var kind = database.Provider == "postgresql" ? DbKind.PostgreSql : DbKind.SqlServer;
            return await SchemaReader.Create(kind, connection, database.Schema, limit).ReadAsync(System.Threading.CancellationToken.None);
        }

        var whole = await ReadAsync(SchemaReader.ExactCountBelow);
        var tickets = whole.Tables.Single(t => t.Name == "tickets");
        Assert.Equal(["new", "old"], tickets.Column("status")!.Codes);
        Assert.All(actors, a => Assert.Null(tickets.Column(a)!.Codes));
        Assert.Equal(2, whole.RowsWithoutPart["tickets"]);
        Assert.DoesNotContain(whole.Unchecked, u => u.Text.StartsWith("ticket", StringComparison.Ordinal));

        var limited = await ReadAsync(2);
        Assert.False(limited.RowsWithoutPart.ContainsKey("tickets"));
        Assert.Empty(limited.SharedKeys.Single(s => s.Child == "ticket_notes").SeenWith);
        Assert.Equal(2, limited.Unchecked.Count(u => u.Text.StartsWith("ticket", StringComparison.Ordinal)));
    }

    // Two tables that keep a category's key without a foreign key; one row of each names no category.
    private protected async Task<ImportDatabase> LabelsAsync()
    {
        var database = await ShopAsync();
        var s = database.Schema;
        await database.ExecuteAsync($"CREATE TABLE {s}.labels (id int PRIMARY KEY, category_id int NOT NULL, main int, code varchar(20))");
        var category = $"(SELECT MIN(category_id) FROM {s}.categories)";
        await database.ExecuteAsync($"INSERT INTO {s}.labels (id, category_id, main) SELECT 1, {category}, {category}");
        await database.ExecuteAsync($"INSERT INTO {s}.labels (id, category_id, main) VALUES (2, 999999, 999999)");
        return database;
    }

    [Fact]
    public async Task A_reference_without_a_foreign_key_is_asked_about_and_holds_only_after_a_yes()
    {
        var database = await LabelsAsync();
        using var folder = new ImportFolder();

        await folder.ImportAsync(database);

        var asked = Column(folder.Report(), "labels", "category_id");
        Assert.Equal(("field", "categories", null, 1L), (asked.Use, asked.DeclaredReference!.Table, asked.DeclaredReference.Answer, asked.DeclaredReference.RowsWithoutTarget));
        Assert.Null(asked.References);
        Assert.Null(Column(folder.Report(), "labels", "main").DeclaredReference);
        Assert.Contains("does it hold the key of a row of `categories`", folder.Read("Shop.import.md"), StringComparison.Ordinal);

        // The name suggests nothing for this one; the owner says it.
        folder.Change(r =>
        {
            Column(r, "labels", "category_id").DeclaredReference!.Answer = "yes";
            Column(r, "labels", "main").DeclaredReference = new ReportDeclaredReference { Table = "categories", Answer = "yes" };
        });
        await folder.ImportAsync(database);

        foreach (var (name, property) in new[] { ("category_id", "categoryId"), ("main", "mainId") })
        {
            var column = Column(folder.Report(), "labels", name);
            Assert.Equal(("reference", property, "guid", "categories"), (column.Use, column.Property, column.Type, column.References!.Table));
            Assert.Equal(1L, column.DeclaredReference!.RowsWithoutTarget);
        }

        Assert.DoesNotContain("does it hold the key", folder.Read("Shop.import.md"), StringComparison.Ordinal);
        Assert.Contains("declared, not held by the database; rows without a target: 1", folder.Read("Shop.import.md"), StringComparison.Ordinal);
        var written = folder.Read("Shop.import.json");
        await folder.ImportAsync(database);
        Assert.Equal(written, folder.Read("Shop.import.json"));

        folder.Change(r => Column(r, "labels", "category_id").DeclaredReference!.Answer = "no");
        await folder.ImportAsync(database);
        var refused = Column(folder.Report(), "labels", "category_id");
        Assert.Equal(("field", "categoryId", "no"), (refused.Use, refused.Property, refused.DeclaredReference!.Answer));
        Assert.Null(refused.References);
        Assert.Equal("int", refused.Type);
    }

    [Fact]
    public async Task A_skipped_table_takes_the_references_to_it_and_gives_them_back()
    {
        var database = await LabelsAsync();
        using var folder = new ImportFolder();
        await folder.ImportAsync(database);
        folder.Change(r =>
        {
            Column(r, "labels", "category_id").DeclaredReference!.Answer = "yes";
            Column(r, "products", "category_id").Property = "group";
        });
        folder.Change(r => Assert.Equal("categoryId", Column(r, "labels", "category_id").Property));
        await folder.ImportAsync(database);

        folder.Change(r => r.Table("categories")!.Decision = "skip");
        await folder.ImportAsync(database);

        var report = folder.Report();
        foreach (var (table, reason) in new[] { ("labels", "the reference to categories is declared"), ("products", "foreign key to categories:") })
        {
            var column = Column(report, table, "category_id");
            Assert.Equal("skip", column.Use);
            Assert.StartsWith(reason, column.Reason, StringComparison.Ordinal);
            Assert.Null(column.References);
        }

        Assert.Equal("yes", Column(report, "labels", "category_id").DeclaredReference!.Answer);
        await folder.ImportAsync(database);
        Assert.Equal("skip", Column(folder.Report(), "labels", "category_id").Use);

        folder.Change(r => r.Table("categories")!.Decision = "import");
        await folder.ImportAsync(database);

        foreach (var table in new[] { "labels", "products" })
        {
            var column = Column(folder.Report(), table, "category_id");
            Assert.Equal(("reference", table == "products" ? "group" : "categoryId", "categories"), (column.Use, column.Property, column.References!.Table));
        }
    }

    [Fact]
    public async Task A_declared_reference_to_a_table_of_an_earlier_module_names_its_entity()
    {
        var database = await LabelsAsync();
        using var folder = new ImportFolder();
        Assert.Equal(0, await folder.RunAsync(database, "--module", "Catalog", "--tables", "categories"));

        await folder.ImportAsync(database);
        folder.Change(r => Column(r, "labels", "category_id").DeclaredReference!.Answer = "yes");
        await folder.ImportAsync(database);

        var reference = Column(folder.Report(), "labels", "category_id").References!;
        Assert.Equal(("categories", "Catalog", "Category"), (reference.Table, reference.Module, reference.Entity));
    }

    [Theory]
    [InlineData("code", "categories", "does not fit the key")]
    [InlineData("main", "nothing", "which the schema does not have")]
    [InlineData("id", "categories", "cannot hold a declared reference")]
    public async Task A_declaration_that_cannot_hold_is_refused(string column, string target, string why)
    {
        var database = await LabelsAsync();
        using var folder = new ImportFolder();
        await folder.ImportAsync(database);
        folder.Change(r => Column(r, "labels", column).DeclaredReference = new ReportDeclaredReference { Table = target, Answer = "yes" });

        Assert.Equal(1, await folder.RunAsync(database, "--module", "Shop"));

        Assert.Contains("labels." + column, folder.Output, StringComparison.Ordinal);
        Assert.Contains(why, folder.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("nokey", "code int")]
    [InlineData("pairs", "a int NOT NULL, b int NOT NULL, PRIMARY KEY (a, b)")]
    public async Task A_declared_reference_to_a_table_without_a_key_of_one_column_leaves_the_column_out(string target, string columns)
    {
        var database = await LabelsAsync();
        await using (var connection = await database.OpenAsync())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE TABLE {database.Schema}.{target} ({columns})";
            await command.ExecuteNonQueryAsync();
        }

        using var folder = new ImportFolder();
        await folder.ImportAsync(database);
        folder.Change(r => Column(r, "labels", "main").DeclaredReference = new ReportDeclaredReference { Table = target, Answer = "yes" });

        await folder.ImportAsync(database);

        var column = Column(folder.Report(), "labels", "main");
        Assert.Equal(("skip", "yes", null), (column.Use, column.DeclaredReference!.Answer, column.DeclaredReference.RowsWithoutTarget));
        Assert.StartsWith($"the reference to {target} is declared, but", column.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_rows_without_a_target_are_not_counted_in_a_large_table()
    {
        var database = await LabelsAsync();
        await using var connection = await database.OpenAsync();
        var kind = database.Provider == "postgresql" ? DbKind.PostgreSql : DbKind.SqlServer;
        var reader = SchemaReader.Create(kind, connection, database.Schema, 2);
        var schema = await reader.ReadAsync(System.Threading.CancellationToken.None);

        await reader.CountMissingTargetsAsync(schema, [("labels", "category_id", "categories")], System.Threading.CancellationToken.None);

        Assert.Empty(schema.MissingTargets);
        Assert.Contains(schema.Unchecked, u => u.Text.StartsWith("labels.category_id: too many rows", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_dry_run_writes_nothing_and_says_what_it_would_write()
    {
        var database = await ShopAsync();
        using var folder = new ImportFolder();

        await folder.ImportAsync(database, "--dry-run");

        Assert.False(Directory.Exists(Path.GetDirectoryName(folder.PathOf("Shop.import.json"))));
        Assert.Contains("Shop.import.json", folder.Output, StringComparison.Ordinal);
        Assert.Contains("planned", folder.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task For_a_load_nothing_about_adopting_the_tables_is_asked_or_written()
    {
        var database = await ShopAsync();
        using var folder = new ImportFolder();

        await folder.ImportAsync(database, "--for-load");

        var report = await File.ReadAllTextAsync(folder.PathOf("Shop.import.md"));
        Assert.Contains("Written by `eolent db import --for-load`", report, StringComparison.Ordinal);
        Assert.Contains("## Tables", report, StringComparison.Ordinal);
        foreach (var part in new[] { "## Entities", "## Space", "## Grants", "## Risks", "compatibility.", "Identifier:", "required without" })
        {
            Assert.DoesNotContain(part, report, StringComparison.Ordinal);
        }

        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(folder.PathOf("Shop.import.json"))!, "*.sql"));
        Assert.Contains("eolent load add", folder.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_description_may_name_a_table_with_its_module_and_another_modules_entry_is_passed_over()
    {
        var database = await ShopAsync();
        using var folder = new ImportFolder();
        var description = Path.Combine(Path.GetTempPath(), "eolent-describe-" + Guid.NewGuid().ToString("N") + ".json");
        // Catalog's entries name a table that both have and one that this schema does not have; the plain entry of parties gives way to Shop's.
        await File.WriteAllTextAsync(description, """
            { "tables": {
              "Shop.parties": { "columns": { "kind": { "codes": { "P": "Person" } } } },
              "parties": { "columns": { "kind": { "codes": { "C": "Plain" } } } },
              "Catalog.parties": { "columns": { "kind": { "codes": { "C": "Nothing" } } } },
              "Catalog.no_such_table": { "entity": "Nothing" } } }
            """);
        try
        {
            Assert.Equal(0, await folder.RunAsync(database, "--module", "Catalog", "--tables", "categories"));
            await folder.ImportAsync(database, "--tables", "parties", "--describe", description);

            var codes = folder.Report().Table("parties")!.Columns.Single(static c => c.Column == "kind").Codes!;
            Assert.Contains(codes, static c => c.Name == "Person");
            Assert.DoesNotContain(codes, static c => c.Name is "Nothing" or "Plain");

            await File.WriteAllTextAsync(description, """{ "tables": { "Shpo.parties": {} } }""");
            Assert.NotEqual(0, await folder.RunAsync(database, "--module", "Shop", "--tables", "parties", "--describe", description));
            Assert.Contains("no import/Shpo.import.json", folder.Output, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(description);
        }
    }

    [Fact]
    public async Task A_description_gives_names_codes_and_parts()
    {
        var database = await ShopAsync();
        using var folder = new ImportFolder();
        var description = Path.Combine(Path.GetTempPath(), "eolent-describe-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(description, """
            { "tables": {
              "parties": { "columns": { "kind": { "codes": { "P": "Person", "C": "Company" } } } },
              "party_persons": { "partOf": { "chosenBy": "kind", "value": "P" } },
              "party_companies": { "partOf": { "chosenBy": "kind", "value": "C" } },
              "party_customers": { "entity": "Buyer" } } }
            """);
        try
        {
            await folder.ImportAsync(database);
            folder.Change(report => report.Compatibility[0].Answer = "safe");

            await folder.ImportAsync(database, "--describe", description);

            var report = folder.Report();
            var customer = report.Entities.Single(e => e.Name == "Buyer");
            Assert.Equal("Buyers", customer.Plural);
            Assert.Equal(["party_companies:C", "party_persons:P"], customer.OptionalParts.Select(p => p.Table + ":" + p.Value).ToArray());
            Assert.Equal(3, report.Entities.Count(e => e.Root == "parties"));
            Assert.Equal("Person", Column(report, "parties", "kind").Codes![1].Name);
            Assert.Equal("safe", report.Compatibility[0].Answer);

            var described = folder.Read("Shop.import.json");
            await folder.ImportAsync(database);
            Assert.Equal(described, folder.Read("Shop.import.json"));
        }
        finally
        {
            File.Delete(description);
        }
    }

    [Fact]
    public async Task A_foreign_key_to_another_unique_column_is_no_reference_also_across_modules()
    {
        var database = await ShopAsync();
        await using (var connection = await database.OpenAsync())
        {
            foreach (var sql in new[]
            {
                $"CREATE TABLE {database.Schema}.countries (id int PRIMARY KEY, code varchar(2) NOT NULL UNIQUE)",
                $"CREATE TABLE {database.Schema}.places (id int PRIMARY KEY, country_id int NOT NULL REFERENCES {database.Schema}.countries (id), country_code varchar(2) NOT NULL REFERENCES {database.Schema}.countries (code))",
            })
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync();
            }
        }

        using var folder = new ImportFolder();
        Assert.Equal(0, await folder.RunAsync(database, "--module", "Geo", "--tables", "countries"));

        await folder.ImportAsync(database, "--tables", "places");

        var byKey = Column(folder.Report(), "places", "country_id");
        Assert.Equal(("reference", "Geo"), (byKey.Use, byKey.References!.Module));
        var byCode = Column(folder.Report(), "places", "country_code");
        Assert.Equal(("skip", null), (byCode.Use, byCode.References));
        Assert.StartsWith("foreign key to countries: it refers to a column that is not the primary key", byCode.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_table_of_an_earlier_module_is_a_reference_across_modules()
    {
        var database = await ShopAsync();
        using var folder = new ImportFolder();
        Assert.Equal(0, await folder.RunAsync(database, "--module", "Catalog", "--tables", "categories,products"));

        await folder.ImportAsync(database);

        var report = folder.Report();
        Assert.Equal("imported by the module Catalog", report.Table("products")!.Reason);
        Assert.Equal("not chosen (--tables)", folder.Report("Catalog").Table("orders")!.Reason);
    }

    [Fact]
    public async Task A_clash_with_a_column_of_that_name_stops_the_import()
    {
        var database = await ShopAsync();
        await database.ExecuteAsync($"ALTER TABLE {database.Schema}.categories ADD eolent_id int");
        using var folder = new ImportFolder();

        Assert.Equal(1, await folder.RunAsync(database, "--module", "Shop"));

        Assert.Contains("eolent_id", folder.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(folder.PathOf("Shop.import.json")));
    }

    [Fact]
    public async Task A_wrong_connection_does_not_show_the_connection_string()
    {
        var database = await EmptyDatabaseAsync();
        var builder = new DbConnectionStringBuilder { ConnectionString = database.ConnectionString };
        builder["Password"] = "Wr0ng-Secret-Value";
        using var folder = new ImportFolder();

        Assert.Equal(1, await folder.RunAsync(database with { ConnectionString = builder.ConnectionString }, "--module", "Shop"));
        Assert.DoesNotContain("Wr0ng-Secret-Value", folder.Everything(), StringComparison.Ordinal);

        Assert.Equal(1, await folder.RunAsync(database with { ConnectionString = "Nonsense=Wr0ng-Secret-Value" }, "--module", "Shop"));
        Assert.DoesNotContain("Wr0ng-Secret-Value", folder.Everything(), StringComparison.OrdinalIgnoreCase);

        Assert.Equal(2, await folder.RunAsync(database, "--module", "Shop", "--connection", database.ConnectionString));
        Assert.DoesNotContain(database.ConnectionString, folder.Output, StringComparison.Ordinal);
    }

    internal static async Task<List<string>> SnapshotAsync(ImportDatabase database)
    {
        var columns = await database.ColumnAsync(
            "SELECT CONCAT(table_schema, '.', table_name, '.', column_name, ' ', data_type, ' ', is_nullable, ' ', column_default) FROM information_schema.columns WHERE table_schema NOT IN ('pg_catalog', 'information_schema', 'sys') ORDER BY 1");
        var indexes = await database.ColumnAsync(database.Provider == "postgresql"
            ? "SELECT indexdef FROM pg_indexes WHERE schemaname NOT IN ('pg_catalog', 'information_schema') ORDER BY 1"
            : "SELECT CONCAT(t.name, '.', i.name, ' ', i.is_unique) FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id WHERE i.name IS NOT NULL ORDER BY 1");
        var constraints = await database.ColumnAsync(
            "SELECT CONCAT(table_schema, '.', table_name, '.', constraint_name) FROM information_schema.table_constraints WHERE table_schema NOT IN ('pg_catalog', 'information_schema') AND constraint_name NOT LIKE '%_not_null' ORDER BY 1");
        return [.. columns, .. indexes, .. constraints];
    }
}
