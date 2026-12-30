using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary>
/// The import of a generated entity (hub ADR 0041, spec/import.md): <c>entity add --import</c>, <c>module add --import</c> and <c>import add</c> for an entity that exists, in an application made of the files of the
/// repository's templates. What the generated code does over HTTP and a real database is proven by the generated tests themselves.
/// </summary>
public sealed class ImportAddTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-import-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _output = new();

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private string Application(string name = "a")
    {
        var root = Path.Combine(_root, name);
        var app = Path.Combine(GeneratorOutputTests.Templates(), "eolent-app", "content");
        Directory.CreateDirectory(Path.Combine(root, "src", "Octo.Host"));
        File.WriteAllText(Path.Combine(root, "Octo.slnx"), "<Solution />");
        File.Copy(Path.Combine(app, "Directory.Packages.props"), Path.Combine(root, "Directory.Packages.props"));
        foreach (var (from, to) in new[] { ("AppPrefix.Host.csproj", "Octo.Host.csproj"), ("Program.cs", "Program.cs") })
        {
            File.WriteAllText(Path.Combine(root, "src", "Octo.Host", to), File.ReadAllText(Path.Combine(app, "src", "AppPrefix.Host", from)).Replace("AppPrefix", "Octo", StringComparison.Ordinal));
        }

        return root;
    }

    private async Task<int> RunAsync(string root, params string[] words)
    {
        _output.GetStringBuilder().Clear();
        return await new CliApp(new GeneratorOutputTests.TemplateRunner(root), _output).RunAsync(words, root);
    }

    private async Task<string> ShopAsync(string name = "a")
    {
        var root = Application(name);
        Assert.Equal(0, await RunAsync(root, "module", "add", "Shop", "--entity", "Partner", "--plural", "Partners", "--field", "name:string:required", "--field", "code:string:required", "--key", "code"));
        return root;
    }

    private static readonly string[] Order = ["entity", "add", "Order", "--module", "Shop", "--field", "number:int:required", "--field", "partnerId:guid:required:ref=Partner", "--field", "note:string", "--field", "accessToken:secret", "--key", "number"];

    private static string Read(string root, string path) => File.ReadAllText(Path.Combine(root, "src", "Octo.Shop", path));

    private static string Tests(string root, string file) => Path.Combine(root, "tests", "Octo.Shop.Tests", file);

    private static Dictionary<string, string> Snapshot(string root)
        => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(root, f), File.ReadAllText, StringComparer.Ordinal);

    [Fact]
    public async Task Entity_add_with_import_maps_the_import_and_declares_it_with_its_permission_key_and_references()
    {
        var root = await ShopAsync();
        var exit = await RunAsync(root, [.. Order, "--import"]);
        Assert.True(exit == 0, _output.ToString());

        var import = Read(root, "Octo.Shop.Api/OrderImport.cs");
        Assert.Contains("endpoints.MapImport(new ImportAction<CreateOrder>", import, StringComparison.Ordinal);
        Assert.Contains("ImportPermission = \"Shop.Orders.Import\",", import, StringComparison.Ordinal);
        Assert.Contains("CreatePermission = \"Shop.Orders.Create\",", import, StringComparison.Ordinal);
        Assert.Contains("OperationPrefix = \"shopOrders\",", import, StringComparison.Ordinal);
        Assert.Contains("Property = \"number\",", import, StringComparison.Ordinal);
        Assert.Contains("IdProperty = \"partnerId\",", import, StringComparison.Ordinal);
        Assert.Contains("SecretProperties = [\"accessToken\"],", import, StringComparison.Ordinal);
        // The partner is named by its key, in one query for all the texts.
        Assert.Contains("names.Contains(x.Code.Trim().ToLower())", Read(root, "Octo.Shop.Infrastructure/OrderImportQueries.cs"), StringComparison.Ordinal);
        Assert.Contains("endpoints.MapOrderImport();", Read(root, "Octo.Shop.Api/ShopEndpoints.cs"), StringComparison.Ordinal);

        using var manifest = JsonDocument.Parse(Read(root, "Octo.Shop.Api/module.json"));
        var entity = manifest.RootElement.GetProperty("entities").EnumerateArray().Single(static e => e.GetProperty("name").GetString() == "Order");
        Assert.True(entity.GetProperty("import").GetBoolean());
        var permission = manifest.RootElement.GetProperty("permissions").EnumerateArray().Single(static p => p.GetProperty("name").GetString() == "Shop.Orders.Import");
        Assert.Equal("Import Orders", permission.GetProperty("displayName").GetString());
        Assert.Equal("Shop.Orders", permission.GetProperty("parent").GetString());

        // A key that is taken is the module's own error, with its texts.
        Assert.Contains("EolentException.Of(\"Shop.Orders.NumberTaken\", 409, (\"number\", request.Number))", Read(root, "Octo.Shop.Application/OrderService.cs"), StringComparison.Ordinal);
        Assert.Contains("\"Shop.Orders.NumberTaken.Title\"", Read(root, "Octo.Shop.Api/i18n/en.json"), StringComparison.Ordinal);
        Assert.Contains("EmbeddedResource Include=\"i18n", Read(root, "Octo.Shop.Api/Octo.Shop.Api.csproj"), StringComparison.Ordinal);
        Assert.Equal("en", manifest.RootElement.GetProperty("localization").GetProperty("defaultCulture").GetString());

        using var definition = JsonDocument.Parse(Read(root, "entities/Order.json"));
        Assert.True(definition.RootElement.GetProperty("import").GetBoolean());
        Assert.Equal("number", definition.RootElement.GetProperty("importKey").GetString());

        var tests = File.ReadAllText(Tests(root, "OrderImportTests.cs"));
        Assert.Contains("[Trait(\"Category\", \"Database\")]", tests, StringComparison.Ordinal);
        Assert.Contains("[Collection(ShopImportGroup.Name)]", tests, StringComparison.Ordinal);
        var server = File.ReadAllText(Tests(root, "ShopImportServer.cs"));
        Assert.Contains("class ShopImportServer", server, StringComparison.Ordinal);
        // Without Docker the tests are skipped with the reason, except in CI.
        Assert.Contains("Environment.GetEnvironmentVariable(\"CI\")", server, StringComparison.Ordinal);
        Assert.Contains("[DockerFact]", tests, StringComparison.Ordinal);
        Assert.DoesNotContain("[Fact]", tests, StringComparison.Ordinal);
        Assert.Contains("row[\"partner\"] = \" alpha \";", tests, StringComparison.Ordinal);
        Assert.DoesNotContain("\"accessToken\"", tests, StringComparison.Ordinal);
        Assert.Contains("ShopApiHost(Action<DbContextOptionsBuilder>? database = null)", File.ReadAllText(Tests(root, "ShopApiHost.cs")), StringComparison.Ordinal);
        // An import writes an audit entry, so the test host needs the audit trail.
        Assert.Contains("TryAddSingleton<Eolent.Kernel.Audit.IAuditTrail, ShopImportAuditTrail>();", File.ReadAllText(Tests(root, "ShopApiHost.cs")), StringComparison.Ordinal);
        Assert.Contains("Eolent.Kernel.Testing.Data.PostgreSql", File.ReadAllText(Tests(root, "Octo.Shop.Tests.csproj")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Import_add_writes_what_entity_add_with_import_writes_and_a_second_time_nothing()
    {
        var together = await ShopAsync("together");
        Assert.Equal(0, await RunAsync(together, [.. Order, "--import"]));
        var later = await ShopAsync("later");
        Assert.Equal(0, await RunAsync(later, Order));
        Assert.Equal(0, await RunAsync(later, "import", "add", "--entity", "Order", "--module", "Shop"));
        var imported = Snapshot(later);
        Assert.Equal(Snapshot(together), imported);

        foreach (var again in new[] { ["import", "add", "--entity", "Order", "--module", "Shop", "--json"], (string[])[.. Order, "--import", "--json"], [.. Order, "--json"] })
        {
            Assert.Equal(0, await RunAsync(later, again));
            Assert.Equal(imported, Snapshot(later));
        }

        Assert.Equal(0, await RunAsync(later, "import", "add", "--entity", "Order", "--module", "Shop", "--json"));
        using var report = JsonDocument.Parse(_output.ToString());
        Assert.Equal("import add", report.RootElement.GetProperty("command").GetString());
        Assert.All(report.RootElement.GetProperty("steps").EnumerateArray(), static s => Assert.Equal("skipped", s.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task The_definition_names_the_key_of_an_import_and_has_none_for_an_entity_without_one()
    {
        var root = await ShopAsync();
        Assert.Equal(0, await RunAsync(root, "entity", "add", "Note", "--module", "Shop", "--field", "name:string:required", "--import"));
        Assert.Equal(0, await RunAsync(root, "entity", "add", "Line", "--module", "Shop", "--field", "partnerId:guid:required:ref=Partner", "--field", "lineNumber:int:required", "--key", "lineNumber", "--key-within", "partnerId"));
        Assert.Equal(0, await RunAsync(root, "import", "add", "--entity", "Line", "--module", "Shop"));
        Assert.Equal(0, await RunAsync(root, "entity", "add", "Status", "--module", "Shop", "--plural", "Statuses", "--lookup", "--import"));

        using var note = JsonDocument.Parse(Read(root, "entities/Note.json"));
        Assert.True(note.RootElement.GetProperty("import").GetBoolean());
        Assert.False(note.RootElement.TryGetProperty("importKey", out _));
        using var line = JsonDocument.Parse(Read(root, "entities/Line.json"));
        Assert.Equal("lineNumber", line.RootElement.GetProperty("importKey").GetString());
        using var status = JsonDocument.Parse(Read(root, "entities/Status.json"));
        Assert.Equal("code", status.RootElement.GetProperty("importKey").GetString());

        // A repeat of entity add writes the definition again and keeps both.
        var before = Read(root, "entities/Line.json");
        Assert.Equal(0, await RunAsync(root, "entity", "add", "Line", "--module", "Shop", "--field", "partnerId:guid:required:ref=Partner", "--field", "lineNumber:int:required", "--key", "lineNumber", "--key-within", "partnerId"));
        Assert.Equal(before, Read(root, "entities/Line.json"));
    }

    [Fact]
    public async Task A_link_that_only_the_definition_tells_is_found_when_the_service_was_changed_by_hand()
    {
        var root = await ShopAsync();
        Assert.Equal(0, await RunAsync(root, "entity", "add", "Line", "--module", "Shop", "--field", "partnerId:guid:required:ref=Partner", "--field", "text:string:required"));
        var service = Path.Combine(root, "src", "Octo.Shop", "Octo.Shop.Application", "LineService.cs");
        var code = await File.ReadAllTextAsync(service);
        var changed = code.Replace("request.PartnerId is { } ", "request.PartnerId is Guid ", StringComparison.Ordinal);
        Assert.NotEqual(code, changed);
        await File.WriteAllTextAsync(service, changed);

        Assert.Equal(0, await RunAsync(root, "import", "add", "--entity", "Line", "--module", "Shop"));

        Assert.Contains("Partner", Read(root, "Octo.Shop.Infrastructure/LineImportQueries.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_linked_record_with_a_guid_key_is_named_by_it_although_its_rows_are_shown_by_a_short_id()
    {
        var root = await ShopAsync();
        Assert.Equal(0, await RunAsync(root, "entity", "add", "Device", "--module", "Shop", "--field", "serial:guid:required", "--key", "serial"));
        Assert.Equal(0, await RunAsync(root, "entity", "add", "Reading", "--module", "Shop", "--field", "value:int:required", "--field", "deviceId:guid:required:ref=Device", "--import"));
        var queries = Read(root, "Octo.Shop.Infrastructure/ReadingImportQueries.cs");
        Assert.Contains("keys.Contains(x.Serial)", queries, StringComparison.Ordinal);
        Assert.Contains("Guid.TryParse(text, out var value)", queries, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_dry_run_of_a_new_entity_with_a_secret_plans_the_manifest_step(bool import)
    {
        var root = await ShopAsync();
        var before = Read(root, "Octo.Shop.Api/module.json");
        string[] words = ["entity", "add", "Account", "--module", "Shop", "--field", "name:string:required", "--field", "accessToken:secret", "--dry-run", .. import ? new[] { "--import" } : []];
        Assert.Equal(0, await RunAsync(root, words));
        Assert.Contains("the secrets of Account are sensitive", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, Read(root, "Octo.Shop.Api/module.json"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_department_of_an_owned_entity_is_named_by_a_row(bool withEntity)
    {
        var root = await ShopAsync();
        string[] claim = ["entity", "add", "Claim", "--module", "Shop", "--field", "subject:string:required", "--owned", "department"];
        if (withEntity)
        {
            Assert.True(await RunAsync(root, [.. claim, "--import"]) == 0, _output.ToString());
        }
        else
        {
            Assert.Equal(0, await RunAsync(root, claim));
            Assert.True(await RunAsync(root, "import", "add", "--entity", "Claim", "--module", "Shop") == 0, _output.ToString());
        }

        Assert.Contains("ImportReferences.Department(\"shop.Claim\"),", Read(root, "Octo.Shop.Api/ClaimImport.cs"), StringComparison.Ordinal);
        var tests = File.ReadAllText(Tests(root, "ClaimImportTests.cs"));
        Assert.Contains("row[\"department\"] = \" alpha \";", tests, StringComparison.Ordinal);
        Assert.DoesNotContain("[\"departmentId\"]", tests, StringComparison.Ordinal);
        var host = File.ReadAllText(Tests(root, "ShopApiHost.cs"));
        Assert.Contains("class Departments : IDepartmentMembership, IDepartmentNames", host, StringComparison.Ordinal);
        Assert.Contains("AddSingleton<IDepartmentNames, Departments>();", host, StringComparison.Ordinal);
        Assert.DoesNotContain("by its id", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_dry_run_writes_nothing()
    {
        var root = await ShopAsync();
        var before = Snapshot(root);
        var first = await RunAsync(root, "entity", "add", "Order", "--module", "Shop", "--field", "number:int:required", "--field", "partnerId:guid:required:ref=Partner", "--key", "number", "--import", "--dry-run");
        Assert.True(first == 0, _output.ToString());
        Assert.Contains("OrderImport.cs", _output.ToString(), StringComparison.Ordinal);
        var exit = await RunAsync(root, "import", "add", "--entity", "Partner", "--module", "Shop", "--dry-run");
        Assert.True(exit == 0, _output.ToString());
        Assert.True(_output.ToString().Contains("PartnerImport.cs", StringComparison.Ordinal), _output.ToString());
        Assert.Equal(before, Snapshot(root));
    }

    [Fact]
    public async Task Module_add_with_import_gives_the_first_entity_its_import()
    {
        var root = Application();
        Assert.Equal(0, await RunAsync(root, "module", "add", "Shop", "--entity", "Partner", "--plural", "Partners", "--import"));
        Assert.Contains("MapImport(", Read(root, "Octo.Shop.Api/PartnerImport.cs"), StringComparison.Ordinal);
        Assert.Contains("endpoints.MapPartnerImport();", Read(root, "Octo.Shop.Api/ShopEndpoints.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_entity_may_refer_to_itself_when_it_is_imported_and_a_row_may_name_an_earlier_one()
    {
        var root = await ShopAsync();
        Assert.Equal(0, await RunAsync(root, "entity", "add", "Category", "--module", "Shop", "--plural", "Categories", "--field", "name:string:required", "--field", "parentId:guid:ref=Category", "--import"));
        Assert.Contains("SelfReference = true,", Read(root, "Octo.Shop.Api/CategoryImport.cs"), StringComparison.Ordinal);
        var service = Read(root, "Octo.Shop.Application/CategoryService.cs");
        Assert.Contains("await _store.GetAsync(parentId, cancellationToken)", service, StringComparison.Ordinal);
        Assert.DoesNotContain("ICategoryLookup _categoryLookup", service, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--field name:string:required --no-create", "no create operation")]
    [InlineData("--field name:string:required --field token:secret:required", "a secret is never imported")]
    [InlineData("--field name:string:required --field parentId:guid:required:ref=Thing", "leave out :required")]
    public async Task An_entity_that_cannot_be_imported_is_refused_and_nothing_is_written(string options, string reason)
    {
        var root = await ShopAsync();
        var before = Snapshot(root);
        Assert.Equal(2, await RunAsync(root, ["entity", "add", "Thing", "--module", "Shop", .. options.Split(' '), "--import"]));
        Assert.Contains(reason, _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(root));
    }

    [Fact]
    public async Task Import_add_refuses_an_entity_that_is_not_there_or_has_no_create()
    {
        var root = await ShopAsync();
        Assert.Equal(2, await RunAsync(root, "import", "add", "--entity", "Nothing", "--module", "Shop"));
        Assert.Contains("has no entity Nothing", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, await RunAsync(root, "entity", "add", "Mirror", "--module", "Shop", "--field", "name:string:required", "--no-create"));
        Assert.Equal(2, await RunAsync(root, "import", "add", "--entity", "Mirror", "--module", "Shop"));
        Assert.Contains("no create operation", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task In_code_a_person_changed_what_is_not_found_is_said_and_nothing_else_changes()
    {
        var root = await ShopAsync();
        Assert.Equal(0, await RunAsync(root, Order));
        var module = Path.Combine(root, "src", "Octo.Shop");
        var service = Path.Combine(module, "Octo.Shop.Application", "OrderService.cs");
        var changed = File.ReadAllText(service).Replace("        _store.Add(entity);\n", "        _store.Add(entity);\n        Remember(entity);\n", StringComparison.Ordinal);
        File.WriteAllText(service, changed);
        var endpoints = Path.Combine(module, "Octo.Shop.Api", "ShopEndpoints.cs");
        File.WriteAllText(endpoints, File.ReadAllText(endpoints).Replace("return endpoints;", "return endpoints; // mine", StringComparison.Ordinal).Replace("        return endpoints; // mine", "        return Own(endpoints);", StringComparison.Ordinal));
        var own = File.ReadAllText(endpoints);

        Assert.Equal(1, await RunAsync(root, "import", "add", "--entity", "Order", "--module", "Shop"));

        Assert.Contains("add endpoints.MapOrderImport(); by hand", _output.ToString(), StringComparison.Ordinal);
        Assert.Contains("catch the unique violation of the key there by hand", _output.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"Shop.Orders.NumberTaken\"", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(changed, File.ReadAllText(service));
        Assert.Equal(own, File.ReadAllText(endpoints));
    }

    [Fact]
    public async Task The_rows_of_the_store_and_files_tests_of_an_entity_with_a_key_differ_by_it()
    {
        var root = await ShopAsync();
        Assert.Contains("Code = Guid.NewGuid().ToString(\"N\"), CreatedAt", File.ReadAllText(Tests(root, "PartnerStoreTests.cs")), StringComparison.Ordinal);
        Assert.Equal(0, await RunAsync(root, "attachments", "add", "Shop", "Partner"));
        Assert.Contains("Code = Guid.NewGuid().ToString(\"N\"), CreatedAt", File.ReadAllText(Tests(root, "PartnerFilesTests.cs")), StringComparison.Ordinal);
    }
}
