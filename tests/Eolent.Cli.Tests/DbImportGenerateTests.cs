using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Cli.Db;

namespace Eolent.Cli.Tests;

/// <summary><c>eolent db import --generate</c>: what an answered report becomes. The generated code is compiled against a real database by the repository's check of the sample shop.</summary>
public sealed class DbImportGenerateTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("eolent-db-generate-").FullName;
    private readonly StringWriter _output = new();
    private readonly Runner _runner = new();

    public DbImportGenerateTests()
    {
        File.WriteAllText(Path.Combine(_root, "Shop.sln"), "");
        Directory.CreateDirectory(Path.Combine(_root, "import"));
    }

    public void Dispose()
    {
        _output.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static ReportColumn Column(string column, string use, string? property = null, string? type = null, string databaseType = "integer", bool nullable = false)
        => new() { Column = column, Use = use, Property = property, Type = type, DatabaseType = databaseType, Nullable = nullable };

    private static ReportTable Table(string name, string identifier, params ReportColumn[] columns) => new()
    {
        Table = name,
        Key = new ReportKey { Column = columns[0].Column, Type = "int", DatabaseType = "integer", Generated = identifier != "none" },
        Adoption = new ReportAdoption { Identifier = identifier, Version = "xmin" },
        Columns = [.. columns],
    };

    private static ImportReport Report()
    {
        var kind = Column("kind", "field", "kind", "string", "character varying(1)");
        kind.Length = 1;
        kind.Codes = [new ReportCode { Value = "P", Name = "Person" }, new ReportCode { Value = "C" }];
        var added = Column("added_on", "field", "addedOn", "datetime", "timestamp without time zone");
        added.Zone = "configured (UTC by default)";
        added.Timestamp = new ReportTimestamp { As = "createdAt", Confirmed = true };
        var category = Column("category_id", "reference", "categoryId", "guid", nullable: true);
        category.References = new ReportReference { Table = "categories" };
        return new ImportReport
        {
            Module = "Shop",
            Database = "postgresql",
            Schema = "shop",
            Compatibility = [new ReportQuestion { Id = "extraColumns", Question = "Does it mind extra columns?", Answer = "safe" }],
            Entities =
            [
                new ReportEntity { Name = "Category", Plural = "Categories", Root = "categories", DisplayField = "name" },
                new ReportEntity { Name = "Product", Plural = "Products", Root = "products", DisplayField = "name", RequiredParts = [], OptionalParts = [new ReportPart { Table = "product_persons", ChosenBy = "kind", Value = "P" }] },
            ],
            Tables =
            [
                Table("categories", "add", Column("category_id", "key"), Column("name", "field", "name", "string", "text")),
                Table("products", "add", Column("product_id", "key"), Column("name", "field", "name", "string", "text"), kind, added, category,
                    Column("api_token", "secret", databaseType: "text")),
                Table("product_persons", "none", Column("product_id", "key"), Column("birth_date", "field", "birthDate", "date", "date")),
            ],
        };
    }

    private Task<int> RunAsync(params string[] words) => new CliApp(_runner, _output).RunAsync(words, _root);

    private Task SaveAsync(ImportReport report) => File.WriteAllTextAsync(Path.Combine(_root, "import", "Shop.import.json"), report.ToJson());

    private string InShop(params string[] parts) => Path.Combine([_root, "src", "Acme.Shop", .. parts]);

    private Task<int> GenerateAsync()
    {
        _output.GetStringBuilder().Clear();
        _runner.Commands.Clear();
        return RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme");
    }

    private static Dictionary<string, string> Texts(string folder)
        => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText, StringComparer.Ordinal);

    private static ImportReport WithNote()
    {
        var report = Report();
        report.Tables[1].Columns.Add(Column("note", "field", "note", "string", "text", nullable: true));
        return report;
    }

    [Fact]
    public async Task A_report_answered_before_the_question_about_a_shown_key_generates_as_it_did_and_so_does_one_with_the_question_open()
    {
        var report = Report();
        Assert.All(report.Tables, t => Assert.Null(t.Key!.Shown));
        await SaveAsync(report);
        Assert.Equal(0, await GenerateAsync());
        var before = Texts(InShop());

        // What the next import adds to such a report: the question, not answered.
        report.Tables[0].Key!.Shown = new ReportShownKey();
        await SaveAsync(report);

        Assert.Equal(0, await GenerateAsync());
        Assert.Equal(before, Texts(InShop()));
    }

    [Fact]
    public async Task A_second_run_of_the_same_report_changes_no_file()
    {
        await SaveAsync(Report());
        Assert.Equal(0, await GenerateAsync());
        var record = GeneratedRecord.Parse(await File.ReadAllTextAsync(Path.Combine(_root, "import", "Shop.generated.json")), "record");
        Assert.All(record.Files.Values, f => Assert.Equal(f.Generated, f.Written));
        Assert.Contains("src/Acme.Shop/Acme.Shop.Application/Product.cs", record.Files.Keys);
        var before = Texts(_root);

        Assert.Equal(0, await GenerateAsync());

        Assert.Equal(before, Texts(_root));
        Assert.Empty(_runner.Commands);
        Assert.Contains("nothing that is generated changed", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_run_writes_what_changed_and_leaves_a_file_that_a_person_changed()
    {
        await SaveAsync(Report());
        Assert.Equal(0, await GenerateAsync());
        var mine = InShop("Acme.Shop.Application", "Product.cs");
        var changed = "// kept by hand\n" + await File.ReadAllTextAsync(mine);
        await File.WriteAllTextAsync(mine, changed);
        var definition = InShop("entities", "Product.json");
        var earlier = await File.ReadAllTextAsync(definition);
        await SaveAsync(WithNote());

        Assert.Equal(0, await GenerateAsync());

        Assert.Equal(changed, await File.ReadAllTextAsync(mine));
        Assert.NotEqual(earlier, await File.ReadAllTextAsync(definition));
        Assert.Contains("[by hand] keep: " + mine, _output.ToString(), StringComparison.Ordinal);
        var patch = await File.ReadAllTextAsync(Path.Combine(_root, "import", "Shop.patch"));
        Assert.StartsWith("--- a/src/Acme.Shop/Acme.Shop.Application/Product.cs\n+++ b/src/Acme.Shop/Acme.Shop.Application/Product.cs\n@@ ", patch, StringComparison.Ordinal);
        Assert.Contains("\n+", patch, StringComparison.Ordinal);
        Assert.Contains("Note", patch, StringComparison.Ordinal);
        Assert.DoesNotContain("kept by hand", patch, StringComparison.Ordinal);

        // The same report again: the difference was said, and is not said again nor written over.
        Assert.Equal(0, await GenerateAsync());
        Assert.Equal(changed, await File.ReadAllTextAsync(mine));
        Assert.False(File.Exists(Path.Combine(_root, "import", "Shop.2.patch")));
        Assert.Equal(patch, await File.ReadAllTextAsync(Path.Combine(_root, "import", "Shop.patch")));

        // And it stays the person's: a later change is named too, and goes to a patch of its own.
        var later = WithNote();
        later.Tables[1].Columns.Add(Column("remark", "field", "remark", "string", "text", nullable: true));
        await SaveAsync(later);
        Assert.Equal(0, await GenerateAsync());
        Assert.Equal(changed, await File.ReadAllTextAsync(mine));
        Assert.Contains("Remark", await File.ReadAllTextAsync(Path.Combine(_root, "import", "Shop.2.patch")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_generated_file_that_a_person_removed_stays_removed_and_gets_no_patch()
    {
        await SaveAsync(Report());
        Assert.Equal(0, await GenerateAsync());
        var mine = InShop("Acme.Shop.Application", "Product.cs");
        File.Delete(mine);
        await SaveAsync(WithNote());

        Assert.Equal(0, await GenerateAsync());

        Assert.False(File.Exists(mine));
        Assert.Contains("[by hand] keep: " + mine, _output.ToString(), StringComparison.Ordinal);
        Assert.Contains("it was removed after it was generated", _output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "import", "Shop.patch")));
    }

    [Fact]
    public async Task A_column_that_is_gone_is_named_as_a_stop_and_taken_out_of_the_untouched_files()
    {
        await SaveAsync(WithNote());
        Assert.Equal(0, await GenerateAsync());
        await SaveAsync(Report());

        Assert.Equal(0, await GenerateAsync());

        Assert.Contains("[stop] change: column products.note removed", _output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Note", await File.ReadAllTextAsync(InShop("Acme.Shop.Application", "Product.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_module_without_a_record_of_what_was_generated_is_not_touched()
    {
        await SaveAsync(Report());
        Assert.Equal(0, await GenerateAsync());
        File.Delete(Path.Combine(_root, "import", "Shop.generated.json"));
        var before = Texts(_root);

        Assert.NotEqual(0, await GenerateAsync());

        Assert.Equal(before, Texts(_root));
        Assert.Contains("nothing of it is changed", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_access_endpoint_is_mapped_in_a_test_once()
    {
        var once = HostWiring.AddAccessEndpointToTest("using System;\n\nclass A\n{\n    void B()\n    {\n        app.MapEolentShop();\n    }\n}\n", "Shop", "shop");

        Assert.Contains("app.MapEolentAccess(\"shop\");", once, StringComparison.Ordinal);
        Assert.Equal(once, HostWiring.AddAccessEndpointToTest(once, "Shop", "shop"));
    }

    [Fact]
    public void Changes_under_generated_code_are_stops_and_the_others_are_information()
    {
        var before = Report();
        var after = Report();
        after.Tables[1].Columns.RemoveAll(c => c.Column == "name");
        after.Tables[1].Columns.Add(Column("note", "field", "note", "string", "text", nullable: true));
        after.Tables[0].Columns[1].Nullable = true;

        var changes = SchemaChanges.Compare(before, after, generated: true);

        Assert.True(Assert.Single(changes, c => c.What == "column products.name removed").Stop);
        Assert.True(Assert.Single(changes, c => c.What == "column categories.name became nullable").Stop);
        Assert.False(Assert.Single(changes, c => c.What.StartsWith("column products.note new", StringComparison.Ordinal)).Stop);
        Assert.All(SchemaChanges.Compare(before, after, generated: false), c => Assert.False(c.Stop));
        Assert.Empty(SchemaChanges.Compare(before, Report(), generated: true));

        SwitchOn(after.Entities[1]);
        SwitchOn(before.Entities[1]);
        after.Tables[1].Columns.Add(Column("code", "field", "code", "string", "text"));
        Assert.True(Assert.Single(SchemaChanges.Compare(before, after, generated: true), c => c.What.StartsWith("column products.code new", StringComparison.Ordinal)).Stop);
    }

    [Fact]
    public void A_difference_is_written_with_its_lines_of_context()
    {
        Assert.Equal("", UnifiedDiff.Of("a.txt", "a\nb\n", "a\r\nb\r\n"));
        Assert.Equal(
            "--- a/a.txt\n+++ b/a.txt\n@@ -2,7 +2,7 @@\n 2\n 3\n 4\n-5\n+five\n 6\n 7\n 8\n@@ -10,3 +10,4 @@\n 10\n 11\n 12\n+13\n",
            UnifiedDiff.Of("a.txt", "1\n2\n3\n4\n5\n6\n7\n8\n9\n10\n11\n12\n", "1\n2\n3\n4\nfive\n6\n7\n8\n9\n10\n11\n12\n13\n"));
    }

    [Fact]
    public async Task Open_questions_are_named_and_nothing_is_generated()
    {
        var report = Report();
        report.Compatibility[0].Answer = null;
        report.Tables[1].Columns[3].Timestamp!.Confirmed = null;
        await SaveAsync(report);

        Assert.NotEqual(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        Assert.Contains("compatibility.extraColumns", _output.ToString(), StringComparison.Ordinal);
        Assert.Contains("products.added_on", _output.ToString(), StringComparison.Ordinal);
        Assert.Empty(_runner.Commands);
        Assert.False(Directory.Exists(Path.Combine(_root, "src")));
    }

    [Fact]
    public async Task A_module_over_the_old_tables_and_a_load_are_not_asked_for_together()
    {
        Assert.NotEqual(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--for-load"));
        Assert.Contains("--for-load", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_answered_report_becomes_a_read_only_module_over_the_tables()
    {
        await SaveAsync(Report());

        Assert.Equal(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        Assert.Contains(_runner.Commands, c => c.Contains("eolent-module", StringComparison.Ordinal));
        var folder = Path.Combine(_root, "src", "Acme.Shop");
        string Read(string file) => File.ReadAllText(Path.Combine(folder, file));
        using var manifest = JsonDocument.Parse(Read("Acme.Shop.Api/module.json"));
        Assert.All(manifest.RootElement.GetProperty("entities").EnumerateArray(), e => Assert.Equal("boundTenant", e.GetProperty("tenancy").GetString()));
        Assert.All(manifest.RootElement.GetProperty("operations").EnumerateArray(), o => Assert.Equal("GET", o.GetProperty("method").GetString()));
        var model = Read("Acme.Shop.Infrastructure/ShopModel.cs");
        Assert.Contains("ExcludeFromMigrations", model, StringComparison.Ordinal);
        Assert.Contains("HasBoundTenant(\"shop\")", model, StringComparison.Ordinal);
        Assert.Contains("IsImportedIdentifier()", model, StringComparison.Ordinal);
        Assert.DoesNotContain("api_token", model, StringComparison.Ordinal);
        var product = Read("Acme.Shop.Application/Product.cs");
        Assert.Contains("\"P\" => \"Person\"", product, StringComparison.Ordinal);
        Assert.Contains("BirthDate", product, StringComparison.Ordinal);
        Assert.Contains("Guid? CategoryId", product, StringComparison.Ordinal);
        Assert.DoesNotContain("Key", product, StringComparison.Ordinal);
        Assert.Contains("EolentImported()", Read("Acme.Shop.Api/ProductEndpoints.cs"), StringComparison.Ordinal);
        Assert.Contains("\"create\": false", Read("entities/Product.json"), StringComparison.Ordinal);
        var stores = File.ReadAllText(Path.Combine(_root, "tests", "Acme.Shop.Tests", "StoreTests.cs"));
        Assert.Contains("Product_list_pages_by_a_cursor", stores, StringComparison.Ordinal);
        Assert.Contains("Product_version_changes", stores, StringComparison.Ordinal);
        Assert.Contains("Product_is_not_seen_in_another_tenant", stores, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    public async Task A_reference_that_no_foreign_key_enforces_is_optional_everywhere(bool? enforced)
    {
        var report = Report();
        var category = report.Tables[1].Columns[4];
        category.Nullable = false;
        category.References!.Enforced = enforced;
        await SaveAsync(report);

        Assert.Equal(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        var folder = Path.Combine(_root, "src", "Acme.Shop");
        var record = await File.ReadAllTextAsync(Path.Combine(folder, "Acme.Shop.Application", "Product.cs"));
        Assert.Contains(enforced is true ? "required Guid CategoryId" : "Guid? CategoryId", record, StringComparison.Ordinal);
        using var definition = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "entities", "Product.json")));
        Assert.Equal(enforced is true, definition.RootElement.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == "categoryId").GetProperty("required").GetBoolean());
        var tests = await File.ReadAllTextAsync(Path.Combine(_root, "tests", "Acme.Shop.Tests", "StoreTests.cs"));
        Assert.Equal(enforced is null, tests.Contains("Product_is_shown_when_CategoryId_names_a_record_that_is_gone", StringComparison.Ordinal));
        Assert.Equal(enforced is null, ImportMarkdown.Render(report).Contains("no enforced foreign key", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task The_form_of_a_create_requires_an_unenforced_reference_where_the_column_must_hold_a_value(bool nullable, bool required)
    {
        var report = Report();
        var category = report.Tables[1].Columns[4];
        category.Nullable = nullable;
        category.References!.Enforced = null;
        SwitchOn(report.Entities[1]);
        await SaveAsync(report);

        Assert.Equal(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        var folder = Path.Combine(_root, "src", "Acme.Shop");
        using var definition = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "entities", "Product.json")));
        Assert.Equal(required, definition.RootElement.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == "categoryId").GetProperty("required").GetBoolean());
        // What is read may still be missing.
        Assert.Contains("Guid? CategoryId", await File.ReadAllTextAsync(Path.Combine(folder, "Acme.Shop.Application", "Product.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_column_named_id_that_is_not_the_key_does_not_make_a_second_Id()
    {
        var report = Report();
        report.Tables[1].Columns[1].Property = "id";
        report.Entities[1].DisplayField = "id";
        await SaveAsync(report);

        Assert.Equal(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        var record = await File.ReadAllTextAsync(Path.Combine(_root, "src", "Acme.Shop", "Acme.Shop.Application", "Product.cs"));
        Assert.Contains("string IdValue", record, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("open")]
    [InlineData("damaged")]
    [InlineData("not json")]
    public async Task Another_report_that_cannot_be_used_is_named_and_nothing_is_written(string how)
    {
        var report = Report();
        report.Entities.RemoveAt(0);
        report.Tables.RemoveAt(0);
        report.Tables[0].Columns[4].References = new ReportReference { Table = "categories", Module = "Catalog", Entity = "Category", Enforced = true };
        await SaveAsync(report);
        Directory.CreateDirectory(Path.Combine(_root, "src", "Acme.Catalog"));
        var other = Report();
        other.Module = "Catalog";
        if (how == "open")
        {
            other.Compatibility[0].Answer = null;
        }
        else
        {
            other.Tables[0].Adoption = null;
        }

        var file = Path.Combine(_root, "import", "Catalog.import.json");
        await File.WriteAllTextAsync(file, how == "not json" ? "{ half" : other.ToJson());

        Assert.NotEqual(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        Assert.Contains("Catalog.import.json", _output.ToString(), StringComparison.Ordinal);
        Assert.Empty(_runner.Commands);
        Assert.False(Directory.Exists(Path.Combine(_root, "src", "Acme.Shop")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_that_was_there_before_is_never_removed(bool dryRun)
    {
        await SaveAsync(Report());
        var tests = Path.Combine(_root, "tests", "Acme.Shop.Tests");
        Directory.CreateDirectory(tests);
        var mine = Path.Combine(tests, "StoreTests.cs");
        var placeholder = Path.Combine(tests, "CategoryServiceTests.cs");
        await File.WriteAllTextAsync(mine, "// by hand");
        await File.WriteAllTextAsync(placeholder, "// by hand too");

        Assert.NotEqual(0, await RunAsync(["db", "import", "--module", "Shop", "--generate", "--prefix", "Acme", .. dryRun ? ["--dry-run"] : Array.Empty<string>()]));
        Assert.Empty(_runner.Commands);
        Assert.Equal("// by hand", await File.ReadAllTextAsync(mine));

        File.Delete(mine);
        Assert.Equal(0, await RunAsync(["db", "import", "--module", "Shop", "--generate", "--prefix", "Acme", .. dryRun ? ["--dry-run"] : Array.Empty<string>()]));
        Assert.Equal("// by hand too", await File.ReadAllTextAsync(placeholder));
    }

    private static void SwitchOn(ReportEntity entity)
        => entity.Writing = new ReportWriting { Enabled = true, OtherApplicationKeepsOtherDataUpToDate = "no", OtherApplicationStoppedWriting = "yes" };

    [Fact]
    public async Task An_entity_with_writing_switched_on_is_created_and_changed_and_the_others_stay_read_only()
    {
        var report = Report();
        SwitchOn(report.Entities[1]);
        // The module writes this one itself, so no request gives it.
        var changed = Column("changed_on", "field", "changedOn", "datetime", "timestamp without time zone");
        changed.Zone = "configured (UTC by default)";
        changed.Required = new ReportRequired { Answer = "timeOfChange" };
        report.Tables[1].Columns.Add(changed);
        // A part with more than one property, each with its own check of the value that chooses it.
        report.Tables[2].Columns.Add(Column("nickname", "field", "nickname", "string", "text", nullable: true));
        await SaveAsync(report);

        Assert.Equal(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        var folder = Path.Combine(_root, "src", "Acme.Shop");
        string Read(string file) => File.ReadAllText(Path.Combine(folder, file));
        using var manifest = JsonDocument.Parse(Read("Acme.Shop.Api/module.json"));
        var operations = manifest.RootElement.GetProperty("operations").EnumerateArray().Select(o => o.GetProperty("method").GetString() + " " + o.GetProperty("path").GetString() + " " + o.GetProperty("permission").GetString()).ToList();
        Assert.Contains("POST /api/v1/products Shop.Products.Create", operations);
        Assert.Contains("PATCH /api/v1/products/{productId} Shop.Products.Update", operations);
        Assert.DoesNotContain(operations, static o => o.StartsWith("DELETE", StringComparison.Ordinal) || o.Contains("/categories", StringComparison.Ordinal) && !o.StartsWith("GET", StringComparison.Ordinal));
        var writer = Read("Acme.Shop.Infrastructure/ProductWriter.cs");
        var names = System.Text.RegularExpressions.Regex.Matches(writer, @"is \{ \} (of\w+)").Select(static m => m.Groups[1].Value).ToList();
        Assert.Equal(names.Distinct(), names);
        // The rows are locked, the root first, before the record is read and compared.
        Assert.Contains("LockAsync([new ImportedRow(typeof(ProductsRow), key), new ImportedRow(typeof(ProductPersonsRow), key)]", writer, StringComparison.Ordinal);
        Assert.Contains("precondition(before);", writer, StringComparison.Ordinal);
        Assert.Contains("audit.RecordCreate(\"shop\", \"Product\"", writer, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(folder, "Acme.Shop.Application", "CategoryInput.cs")));
        // The refusal of a unique index has a text, or a person reads its key.
        Assert.Equal("Shop.Product.Duplicate", manifest.RootElement.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Contains("\"Shop.Product.Duplicate.Title\"", Read("Acme.Shop.Api/i18n/en.json"), StringComparison.Ordinal);
        Assert.Contains("\"create\": true", Read("entities/Product.json"), StringComparison.Ordinal);
        // Another application writes the tables too, and the answers have no createdAt of their own; a column a request cannot give is read-only for the screens.
        using var definition = JsonDocument.Parse(Read("entities/Product.json"));
        Assert.True(definition.RootElement.GetProperty("externalChanges").GetBoolean());
        Assert.False(definition.RootElement.GetProperty("listFilters").GetBoolean());
        // The other application's table says when a row was created only where a column was confirmed to be that.
        Assert.False(definition.RootElement.TryGetProperty("createdAt", out _));
        var readOnly = definition.RootElement.GetProperty("fields").EnumerateArray().Where(static f => f.TryGetProperty("readOnly", out _)).Select(static f => f.GetProperty("name").GetString()).ToList();
        Assert.Equal(["changedOn"], readOnly);
        Assert.Contains("Product_refuses_a_version", File.ReadAllText(Path.Combine(_root, "tests", "Acme.Shop.Tests", "WriteTests.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_name_of_a_code_that_is_not_one_word_is_refused_before_a_file_is_written()
    {
        var report = Report();
        report.Tables[1].Columns.Single(static c => c.Column == "kind").Codes![0].Name = "Natural person";
        await SaveAsync(report);

        Assert.Equal(1, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        Assert.Contains("products.kind: the name of the code P is \"Natural person\"", _output.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_root, "src", "Acme.Shop")));
    }

    [Fact]
    public async Task Delete_switched_on_in_the_report_removes_the_parts_first_and_needs_writing()
    {
        var report = Report();
        report.Entities[1].Delete = true;
        await SaveAsync(report);
        Assert.Equal(1, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));
        Assert.Contains("Product: delete needs writing to be switched on", _output.ToString(), StringComparison.Ordinal);

        SwitchOn(report.Entities[1]);
        await SaveAsync(report);
        _output.GetStringBuilder().Clear();
        Assert.Equal(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        var folder = Path.Combine(_root, "src", "Acme.Shop");
        string Read(string file) => File.ReadAllText(Path.Combine(folder, file));
        using var manifest = JsonDocument.Parse(Read("Acme.Shop.Api/module.json"));
        var deletes = manifest.RootElement.GetProperty("operations").EnumerateArray().Where(static o => o.GetProperty("method").GetString() == "DELETE")
            .Select(static o => o.GetProperty("path").GetString() + " " + o.GetProperty("permission").GetString()).ToList();
        Assert.Equal(["/api/v1/products/{productId} Shop.Products.Delete"], deletes);
        var writer = Read("Acme.Shop.Infrastructure/ProductWriter.cs");
        var removal = writer[writer.IndexOf("public Task DeleteAsync", StringComparison.Ordinal)..];
        Assert.Contains("precondition(before);", removal, StringComparison.Ordinal);
        Assert.True(removal.IndexOf("Set<ProductPersonsRow>", StringComparison.Ordinal) < removal.IndexOf("Set<ProductsRow>().SingleAsync", StringComparison.Ordinal));
        Assert.Contains("audit.RecordDelete(\"shop\", \"Product\"", removal, StringComparison.Ordinal);
        Assert.Contains(".RequiresIfMatch()", Read("Acme.Shop.Api/ProductEndpoints.cs"), StringComparison.Ordinal);
        using var definition = JsonDocument.Parse(Read("entities/Product.json"));
        Assert.True(definition.RootElement.GetProperty("delete").GetBoolean());
        Assert.False(definition.RootElement.TryGetProperty("softDelete", out _));
    }

    [Fact]
    public async Task Ui_writes_the_screens_of_every_entity_into_the_web_project()
    {
        await SaveAsync(Report());
        var web = Path.Combine(_root, "web");
        Directory.CreateDirectory(Path.Combine(web, "src", "modules"));
        await File.WriteAllTextAsync(Path.Combine(web, "package.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(web, "src", "modules", "index.ts"), "// the web project's module registry\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "Directory.Packages.props"), "<Project><PropertyGroup><EolentVersion>9.9.9-alpha.1</EolentVersion></PropertyGroup></Project>");

        Assert.Equal(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme", "--ui"));

        // The column of a code is one letter long; the value the API shows is its name.
        using var definition = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_root, "src", "Acme.Shop", "entities", "Product.json")));
        var kind = definition.RootElement.GetProperty("fields").EnumerateArray().Single(static f => f.GetProperty("name").GetString() == "kind");
        Assert.Equal("Person".Length, kind.GetProperty("length").GetInt32());
        var screens = _runner.Commands.Where(static c => c.Contains("eolent-web screens", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, screens.Count);
        Assert.Contains(screens, static c => c.Contains("Product.json", StringComparison.Ordinal));
        Assert.Contains("npm run typecheck", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_run_names_the_screens_that_show_what_a_definition_was()
    {
        var report = Report();
        await SaveAsync(report);
        var web = Path.Combine(_root, "web");
        Directory.CreateDirectory(Path.Combine(web, "src", "modules"));
        await File.WriteAllTextAsync(Path.Combine(web, "package.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(web, "src", "modules", "index.ts"), "// the web project's module registry\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "Directory.Packages.props"), "<Project><PropertyGroup><EolentVersion>9.9.9-alpha.1</EolentVersion></PropertyGroup></Project>");
        string[] generate = ["db", "import", "--module", "Shop", "--generate", "--prefix", "Acme", "--ui"];
        Assert.Equal(0, await RunAsync(generate));

        _output.GetStringBuilder().Clear();
        Assert.Equal(0, await RunAsync(generate));
        Assert.DoesNotContain("are left as they are", _output.ToString(), StringComparison.Ordinal);

        report.Tables[1].Columns.Single(static c => c.Column == "kind").Property = "sort";
        await SaveAsync(report);
        _output.GetStringBuilder().Clear();
        Assert.Equal(0, await RunAsync(generate));

        Assert.Contains("The screens of Product are left as they are", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Screens_are_asked_of_generate_only()
    {
        Assert.NotEqual(0, await RunAsync("db", "import", "--module", "Shop", "--ui"));
        Assert.Contains("--generate", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ui_without_a_web_project_writes_nothing()
    {
        await SaveAsync(Report());

        Assert.NotEqual(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme", "--ui"));

        Assert.Contains("eolent web add", _output.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_root, "src", "Acme.Shop")));
    }

    [Fact]
    public async Task Writing_that_cannot_be_done_is_refused_and_named()
    {
        var report = Report();
        SwitchOn(report.Entities[1]);
        report.Entities[1].Writing.OtherApplicationKeepsOtherDataUpToDate = "unknown";
        report.Tables[1].Key!.Generated = false;
        await SaveAsync(report);

        Assert.NotEqual(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        var output = _output.ToString();
        Assert.Contains("otherApplicationKeepsOtherDataUpToDate", output, StringComparison.Ordinal);
        Assert.Contains("the database does not give the key products.product_id", output, StringComparison.Ordinal);
        Assert.Empty(_runner.Commands);
    }

    [Theory]
    [InlineData("sqlserver", true, true)]
    [InlineData("sqlserver", false, false)]
    [InlineData("postgresql", true, false)]
    public async Task A_table_with_triggers_whose_key_comes_from_a_default_is_not_written_on_SQL_Server(string database, bool fromDefault, bool refused)
    {
        var report = Report();
        report.Database = database;
        report.Tables[1].Triggers = ["products_audit"];
        report.Tables[1].Key!.FromDefault = fromDefault;
        SwitchOn(report.Entities[1]);
        await SaveAsync(report);

        Assert.Equal(refused, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme") != 0);

        Assert.Equal(refused, _output.ToString().Contains("products has triggers and its key comes from a default", StringComparison.Ordinal));
        Assert.Equal(!refused, Directory.Exists(Path.Combine(_root, "src", "Acme.Shop")));
    }

    [Fact]
    public async Task A_reference_to_a_table_that_is_left_out_is_refused_before_anything_is_written()
    {
        var report = Report();
        report.Entities.RemoveAt(0);
        report.Tables[0].Decision = "skip";
        await SaveAsync(report);

        Assert.NotEqual(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        Assert.Contains("products.category_id refers to the table categories, which is not imported", _output.ToString(), StringComparison.Ordinal);
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task An_update_asks_only_about_a_reference_that_it_changes_and_checks_that_its_key_fits()
    {
        var report = Report();
        SwitchOn(report.Entities[1]);
        await SaveAsync(report);

        Assert.Equal(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        var writer = await File.ReadAllTextAsync(Path.Combine(_root, "src", "Acme.Shop", "Acme.Shop.Infrastructure", "ProductWriter.cs"));
        Assert.Contains("!= before.CategoryId", writer, StringComparison.Ordinal);
        Assert.Contains("int.CreateSaturating(", writer, StringComparison.Ordinal);
        var tests = await File.ReadAllTextAsync(Path.Combine(_root, "tests", "Acme.Shop.Tests", "WriteTests.cs"));
        Assert.Contains("Product_is_saved_though_CategoryId_names_a_record_that_is_gone", tests, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_key_that_people_use_is_a_read_only_number_that_names_the_record_and_is_searched()
    {
        var report = Report();
        report.Entities[0].DisplayField = null;
        report.Tables[0].Columns.RemoveAt(1);
        report.Tables[0].Key!.Shown = new ReportShownKey { Answer = "yes" };
        SwitchOn(report.Entities[0]);
        await SaveAsync(report);

        Assert.Equal(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        var folder = Path.Combine(_root, "src", "Acme.Shop");
        using var definition = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "entities", "Category.json")));
        var number = definition.RootElement.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == "number");
        Assert.True(number.GetProperty("readOnly").GetBoolean());
        Assert.Equal("int", number.GetProperty("type").GetString());
        var store = File.ReadAllText(Path.Combine(folder, "Acme.Shop.Infrastructure", "CategoryStore.cs"));
        Assert.Contains("rows.Where(x => x.Root.Key == number)", store, StringComparison.Ordinal);
        // Only the number as it is written out finds the record: not 007, +7 or -0.
        Assert.Contains("asked.ToString(CultureInfo.InvariantCulture) == written ? asked : null", store, StringComparison.Ordinal);
        Assert.Contains("x.Number.ToString(CultureInfo.InvariantCulture)", store, StringComparison.Ordinal);
        Assert.DoesNotContain("Number", File.ReadAllText(Path.Combine(folder, "Acme.Shop.Application", "CategoryInput.cs")), StringComparison.Ordinal);
        using var product = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "entities", "Product.json")));
        Assert.Contains("kind", product.RootElement.GetProperty("columns").EnumerateArray().Select(c => c.GetString()));
        Assert.Contains("public required int Number { get; init; }", File.ReadAllText(Path.Combine(folder, "Acme.Shop.Application", "Category.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_number_of_a_64_bit_key_is_a_string_that_the_server_compares_as_a_number()
    {
        var report = Report();
        report.Entities[0].DisplayField = null;
        report.Tables[0].Columns.RemoveAt(1);
        report.Tables[0].Key!.Type = "long";
        report.Tables[0].Key!.DatabaseType = "bigint";
        report.Tables[0].Key!.Shown = new ReportShownKey { Answer = "yes" };
        SwitchOn(report.Entities[0]);
        await SaveAsync(report);

        Assert.Equal(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        var folder = Path.Combine(_root, "src", "Acme.Shop");
        var record = File.ReadAllText(Path.Combine(folder, "Acme.Shop.Application", "Category.cs"));
        Assert.Contains("[RegularExpression(\"^(0|-?[1-9][0-9]*)$\")]", record, StringComparison.Ordinal);
        Assert.Contains("public required string Number { get; init; }", record, StringComparison.Ordinal);
        Assert.Contains("ValueFilter<long>? Number = null", record, StringComparison.Ordinal);
        var store = File.ReadAllText(Path.Combine(folder, "Acme.Shop.Infrastructure", "CategoryStore.cs"));
        Assert.Contains("Number = x.Root.Key.ToString(System.Globalization.CultureInfo.InvariantCulture)", store, StringComparison.Ordinal);
        Assert.Contains("ListFilterType.LargeWholeNumber", File.ReadAllText(Path.Combine(folder, "Acme.Shop.Api", "CategoryEndpoints.cs")), StringComparison.Ordinal);
        using var definition = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "entities", "Category.json")));
        var number = definition.RootElement.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == "number");
        // The screens show and export it as the 64-bit number it is; only the API's answer holds it as a string.
        Assert.Equal("long", number.GetProperty("type").GetString());
        Assert.True(number.GetProperty("readOnly").GetBoolean());
    }

    [Theory]
    [InlineData("maybe", "number", "key.shown.answer is yes, no or null")]
    [InlineData("yes", "name", "key.shown.property")]
    [InlineData("yes", "id", "key.shown.property")]
    public async Task A_wrong_answer_about_a_shown_key_is_named(string answer, string property, string error)
    {
        var report = Report();
        report.Tables[0].Key!.Shown = new ReportShownKey { Answer = answer, Property = property };
        await SaveAsync(report);

        Assert.NotEqual(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        Assert.Contains(error, _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_owners_columns_are_written_in_their_order_and_an_unknown_one_is_refused()
    {
        var report = Report();
        report.Entities[1].Columns = ["categoryId", "createdAt", "kind"];
        await SaveAsync(report);

        Assert.Equal(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        using var product = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, "src", "Acme.Shop", "entities", "Product.json")));
        Assert.Equal(["categoryId", "createdAt", "kind"], product.RootElement.GetProperty("columns").EnumerateArray().Select(c => c.GetString()!));

        report.Entities[1].Columns = ["colour"];
        await SaveAsync(report);
        Directory.Delete(Path.Combine(_root, "src"), recursive: true);
        Assert.NotEqual(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));
        Assert.Contains("columns names colour", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_filter_by_a_reference_to_a_table_without_an_entity_is_named()
    {
        var report = Report();
        report.Entities.RemoveAt(0);
        report.Entities[0].FilterBy = ["categoryId"];
        await SaveAsync(report);

        Assert.NotEqual(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        Assert.Contains("Product: filterBy names categoryId, which refers to a table without an entity", _output.ToString(), StringComparison.Ordinal);
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task A_code_of_the_list_is_searched_with_what_names_the_record()
    {
        var report = Report();
        report.Tables[1].Columns.Add(Column("product_code", "field", "productCode", "string", "text"));
        report.Entities[1].Columns = ["productCode"];
        await SaveAsync(report);

        Assert.Equal(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        var store = await File.ReadAllTextAsync(Path.Combine(_root, "src", "Acme.Shop", "Acme.Shop.Infrastructure", "ProductStore.cs"));
        Assert.Contains("x.Root.Name.ToLower().Contains(needle) || x.Root.ProductCode.ToLower().Contains(needle)", store, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("kind")]
    [InlineData("colour")]
    public async Task A_search_by_what_is_no_text_is_refused(string name)
    {
        var report = Report();
        report.Entities[1].SearchBy = [name];
        await SaveAsync(report);

        Assert.NotEqual(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        Assert.Contains($"searchBy names {name}, which is not a text of it", _output.ToString(), StringComparison.Ordinal);
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task An_existing_module_is_never_rewritten_and_the_database_options_are_refused()
    {
        await SaveAsync(Report());
        Directory.CreateDirectory(Path.Combine(_root, "src", "Acme.Shop"));

        Assert.NotEqual(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));
        Assert.Contains("never rewritten", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, await RunAsync("db", "import", "--module", "Shop", "--generate", "--connection", "X"));
    }

    [Fact]
    public async Task A_reference_into_another_module_needs_that_module_and_is_a_dependency_of_this_one()
    {
        var report = Report();
        report.Entities.RemoveAt(0);
        report.Tables.RemoveAt(0);
        report.Tables[0].Columns[4].References = new ReportReference { Table = "categories", Module = "Catalog", Entity = "Category", Enforced = true };
        await SaveAsync(report);

        Assert.NotEqual(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));
        Assert.Contains("generate it first", _output.ToString(), StringComparison.Ordinal);

        var categories = Path.Combine(_root, "src", "Acme.Catalog", "entities");
        Directory.CreateDirectory(categories);
        await File.WriteAllTextAsync(Path.Combine(categories, "Category.json"), """{ "plural": "Categories", "apiPath": "categories", "idParam": "categoryId", "fields": [{ "name": "name", "type": "string", "required": true }] }""");
        Assert.Equal(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme", "--dry-run"));
        Assert.False(Directory.Exists(Path.Combine(_root, "src", "Acme.Shop")));

        // The template would have written the test project.
        var tests = Path.Combine(_root, "tests", "Acme.Shop.Tests");
        Directory.CreateDirectory(tests);
        await File.WriteAllTextAsync(Path.Combine(tests, "Acme.Shop.Tests.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n    <PackageReference Include=\"Eolent.Kernel.Testing\" />\n  </ItemGroup>\n</Project>\n");
        var infrastructure = Path.Combine(_root, "src", "Acme.Shop", "Acme.Shop.Infrastructure");
        _runner.OnRun = () =>
        {
            Directory.CreateDirectory(infrastructure);
            File.WriteAllText(Path.Combine(infrastructure, "Acme.Shop.Infrastructure.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n  </ItemGroup>\n</Project>\n");
        };

        Assert.Equal(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        var folder = Path.Combine(_root, "src", "Acme.Shop");
        Assert.Contains("\"name\": \"catalog\"", await File.ReadAllTextAsync(Path.Combine(folder, "Acme.Shop.Api", "module.json")), StringComparison.Ordinal);
        // The screens ask for the Read permission of the module that has the referred entity.
        using (var definition = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "entities", "Product.json"))))
        {
            var referred = definition.RootElement.GetProperty("references").EnumerateObject().Single(static r => r.Value.GetProperty("entity").GetString() == "Category");
            Assert.Equal("Catalog", referred.Value.GetProperty("module").GetString());
        }

        var store = await File.ReadAllTextAsync(Path.Combine(folder, "Acme.Shop.Infrastructure", "ProductStore.cs"));
        Assert.Contains("ICategoryLookup", store, StringComparison.Ordinal);
        // The other module may not answer a record, although the database holds the key.
        Assert.Contains("r1.TryGetValue(kr1, out var ir1)", store, StringComparison.Ordinal);
        Assert.DoesNotContain("r1[", store, StringComparison.Ordinal);
        Assert.Contains("Acme.Catalog.Contracts.csproj", await File.ReadAllTextAsync(Path.Combine(infrastructure, "Acme.Shop.Infrastructure.csproj")), StringComparison.Ordinal);
        Assert.Contains("Eolent.Kernel.Testing.Data.PostgreSql", await File.ReadAllTextAsync(Path.Combine(tests, "Acme.Shop.Tests.csproj")), StringComparison.Ordinal);
        // The other module has no report here, so its tables are not known and there are no store tests.
        Assert.False(File.Exists(Path.Combine(tests, "StoreTests.cs")));
        Assert.Contains("new CatalogModule()", await File.ReadAllTextAsync(Path.Combine(tests, "ManifestOperationsTests.cs")), StringComparison.Ordinal);
        // Only the reads of the module itself are asked for: the module it refers to may write.
        Assert.Contains("operations.Where(static o => o.Module == \"shop\")", await File.ReadAllTextAsync(Path.Combine(tests, "ManifestOperationsTests.cs")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_create_requires_a_reference_into_another_module_where_the_column_must_hold_a_value(bool nullable)
    {
        var report = Report();
        report.Entities.RemoveAt(0);
        report.Tables.RemoveAt(0);
        report.Tables[0].Columns[4].References = new ReportReference { Table = "categories", Module = "Catalog", Entity = "Category", Enforced = true };
        report.Tables[0].Columns[4].Nullable = nullable;
        SwitchOn(report.Entities[0]);
        await SaveAsync(report);
        var categories = Path.Combine(_root, "src", "Acme.Catalog", "entities");
        Directory.CreateDirectory(categories);
        await File.WriteAllTextAsync(Path.Combine(categories, "Category.json"), """{ "plural": "Categories", "apiPath": "categories", "idParam": "categoryId", "fields": [{ "name": "name", "type": "string", "required": true }] }""");

        Assert.Equal(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        var folder = Path.Combine(_root, "src", "Acme.Shop");
        Assert.Contains("Guid? CategoryId", await File.ReadAllTextAsync(Path.Combine(folder, "Acme.Shop.Application", "Product.cs")), StringComparison.Ordinal);
        using var definition = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "entities", "Product.json")));
        Assert.Equal(!nullable, definition.RootElement.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == "categoryId").GetProperty("required").GetBoolean());
        var requests = await File.ReadAllTextAsync(Path.Combine(folder, "Acme.Shop.Application", "ProductInput.cs"));
        Assert.Equal(!nullable, requests.Contains("public required Guid CategoryId", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_entity_that_is_a_record_of_a_referred_one_says_so_for_the_screens()
    {
        var report = Report();
        report.Entities[0].RootOnly = true;
        report.Entities.Add(new ReportEntity { Name = "Promotion", Plural = "Promotions", Root = "categories", DisplayField = "name", RequiredParts = ["promotions"] });
        report.Tables.Add(Table("promotions", "none", Column("category_id", "key"), Column("ends_on", "field", "endsOn", "date", "date")));
        await SaveAsync(report);

        Assert.Equal(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        var entities = Path.Combine(_root, "src", "Acme.Shop", "entities");
        // A product refers to a category, and a promotion is a category: its page shows the products too.
        using var promotion = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(entities, "Promotion.json")));
        Assert.Equal("Category", promotion.RootElement.GetProperty("sameRecordAs").EnumerateArray().Single().GetString());
        using var category = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(entities, "Category.json")));
        Assert.False(category.RootElement.TryGetProperty("sameRecordAs", out _));
        // What the report says names a row, the screens use too.
        Assert.Equal("name", category.RootElement.GetProperty("display").GetString());
    }

    [Fact]
    public async Task A_reference_to_a_table_without_an_entity_is_named_by_the_report_and_by_the_command()
    {
        var report = Report();
        report.Entities.RemoveAt(0);
        await SaveAsync(report);

        Assert.Contains("products.category_id refers to the table categories, which has no entity", ImportMarkdown.Render(report), StringComparison.Ordinal);
        Assert.Equal(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));
        Assert.Contains("products.category_id", _output.ToString(), StringComparison.Ordinal);
        Assert.Contains("has no entity", _output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("""{ "Eolent": { "Tenancy": { "Mode": "Single" } } }""", false)]
    [InlineData("""{ /* set */ "Eolent": { "BoundTenants": { "shop": "aaaaaaaa-0000-4000-8000-000000000001" } } }""", false)]
    [InlineData("""{ "eolent": { "boundTenants": { "Shop": "aaaaaaaa-0000-4000-8000-000000000001" } } }""", false)]
    public async Task A_multi_tenant_application_is_told_the_bound_tenant_setting_it_still_lacks(string? settings, bool told)
    {
        await SaveAsync(Report());
        var host = Path.Combine(_root, "src", "Acme.Host");
        Directory.CreateDirectory(host);
        await File.WriteAllTextAsync(Path.Combine(host, "Acme.Host.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk.Web\">\n  <ItemGroup>\n  </ItemGroup>\n</Project>\n");
        await File.WriteAllTextAsync(Path.Combine(host, "Program.cs"), "using System;\n\n// Your modules go here\n// Your modules' operations go here\n");
        if (settings is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(host, "appsettings.json"), settings);
        }

        await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme");

        Assert.Equal(told, _output.ToString().Contains("Eolent__BoundTenants__shop", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("builder.AddEolentOwnTokens();\n", true)]
    [InlineData("builder.AddEolentOwnTokens();\napp.MapEolentAccess(\"other\");\n", false)]
    [InlineData("", false)]
    public async Task A_host_with_its_own_tokens_and_no_access_endpoint_gets_one_with_its_operation(string wiring, bool added)
    {
        await SaveAsync(Report());
        var host = Path.Combine(_root, "src", "Acme.Host");
        Directory.CreateDirectory(host);
        await File.WriteAllTextAsync(Path.Combine(host, "Acme.Host.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk.Web\">\n  <ItemGroup>\n  </ItemGroup>\n</Project>\n");
        await File.WriteAllTextAsync(Path.Combine(host, "Program.cs"), "using System;\n\n" + wiring + "// Your modules go here\n// Your modules' operations go here\n");
        var test = Path.Combine(_root, "tests", "Acme.Shop.Tests", "ManifestOperationsTests.cs");
        _runner.OnRun = () =>
        {
            // What the template leaves behind.
            Directory.CreateDirectory(Path.GetDirectoryName(test)!);
            File.WriteAllText(test, "using System;\n\n        app.MapEolentShop();\n");
        };

        Assert.Equal(0, await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme"));

        var manifest = await File.ReadAllTextAsync(Path.Combine(_root, "src", "Acme.Shop", "Acme.Shop.Api", "module.json"));
        Assert.Equal(added, manifest.Contains("shopMeAccessGet", StringComparison.Ordinal));
        Assert.Equal(added, (await File.ReadAllTextAsync(Path.Combine(host, "Program.cs"))).Contains("app.MapEolentAccess(\"shop\");", StringComparison.Ordinal));
        Assert.Equal(added, (await File.ReadAllTextAsync(test)).Contains("app.MapEolentAccess(\"shop\");", StringComparison.Ordinal));
    }

    private sealed class Runner : IProcessRunner
    {
        public List<string> Commands { get; } = [];

        public Action? OnRun { get; set; }

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory)
        {
            Commands.Add(file + " " + string.Join(' ', arguments));
            OnRun?.Invoke();
            // Node answers its version and @eolent/web its report, for --ui.
            var answer = file.StartsWith("node", StringComparison.Ordinal) ? "v22.18.0\n" : file.StartsWith("npx", StringComparison.Ordinal) ? "{ \"ok\": true, \"steps\": [] }" : "";
            return Task.FromResult((0, answer));
        }

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string> environment)
            => RunAsync(file, arguments, workingDirectory);
    }

    [Fact]
    public async Task Without_a_host_the_command_does_not_claim_that_the_application_has_several_tenants()
    {
        await SaveAsync(Report());

        await RunAsync("db", "import", "--module", "Shop", "--generate", "--prefix", "Acme");

        var output = _output.ToString();
        Assert.Contains("Eolent__BoundTenants__shop", output, StringComparison.Ordinal);
        Assert.Contains("one with a single tenant needs nothing", output, StringComparison.Ordinal);
        Assert.DoesNotContain("is not set, and a multi-tenant application", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_reference_is_enforced_only_by_an_enforced_foreign_key_to_its_own_table()
    {
        var orders = new DbTable { Name = "orders" };
        orders.ForeignKeys.Add(new DbForeignKey("fk_old", ["party_id"], "shop", "customers", ["id"]) { Enforced = false });
        orders.ForeignKeys.Add(new DbForeignKey("fk_new", ["party_id"], "shop", "parties", ["id"]));
        var schema = new DbSchema { Kind = DbKind.PostgreSql, ServerVersion = "18", MajorVersion = 18, Schema = "shop" };
        schema.Tables.Add(orders);
        bool? Enforced(string target)
        {
            var column = new ReportColumn { Column = "party_id", References = new ReportReference { Table = target } };
            var table = new ReportTable { Table = "orders" };
            table.Columns.Add(column);
            var report = new ImportReport();
            report.Tables.Add(table);
            ReferenceEnforcement.Mark(report, schema);
            return column.References.Enforced;
        }

        Assert.Null(Enforced("customers"));
        Assert.True(Enforced("parties"));
    }
}
