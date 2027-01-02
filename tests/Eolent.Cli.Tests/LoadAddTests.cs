using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Cli.Db;

namespace Eolent.Cli.Tests;

/// <summary><c>eolent load add</c> and the load commands, on a small application with invented data.</summary>
public sealed class LoadAddTests : IDisposable
{
    private const string HostProgram = """
        using Acme.Sales.Api;
        using Eolent.Kernel.Data;

        var builder = WebApplication.CreateBuilder(args);
        var connection = builder.Configuration["APP_CONNECTION"];
        builder.Services.AddEolent(modules =>
        {
            modules.AddModule(new SalesModule());
        });
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.Audience = "x";
        });
        builder.Services.AddEolentData<HostContext>((_, options) => options.UseEolentPostgreSql(connection));
        builder.Services.AddEolentAudit();

        var app = builder.Build();
        app.Run();
        """;

    private const string Report = """
        { "formatVersion": 1, "module": "Sales", "database": "postgresql", "schema": "public",
          "entities": [
            { "name": "OrderLine", "plural": "OrderLines", "root": "order_line" },
            { "name": "Order", "plural": "Orders", "root": "orders" },
            { "name": "AuditNote", "plural": "AuditNotes", "root": "audit_note" }
          ],
          "tables": [
            { "table": "order_line", "key": { "column": "id" }, "columns": [
                { "column": "id", "use": "key" },
                { "column": "order_id", "use": "reference", "property": "OrderId", "references": { "table": "orders" } },
                { "column": "amount", "property": "Amount" } ] },
            { "table": "orders", "key": { "column": "id" }, "columns": [
                { "column": "id", "use": "key" },
                { "column": "number", "property": "Number" },
                { "column": "placed_on", "property": "PlacedOn" },
                { "column": "state", "property": "State", "codes": [ { "value": "1", "name": "Open" } ] },
                { "column": "fax", "property": "Fax" },
                { "column": "portal_password", "use": "secret" } ] },
            { "table": "audit_note", "key": { "column": "id" }, "columns": [] }
          ] }
        """;

    private const string Foreign = """
            { "formatVersion": 1, "module": "Sales", "schema": "public", "entities": [ { "name": "Bestellung", "plural": "Bestellungen", "root": "bestellung" } ],
              "tables": [ { "table": "bestellung", "key": { "column": "id" }, "columns": [
                { "column": "id", "use": "key" },
                { "column": "nummer", "property": "Nummer" },
                { "column": "kennwort", "use": "secret" } ] } ] }
            """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-load-" + Guid.NewGuid().ToString("N"));
    private readonly Runner _runner = new();
    private readonly StringWriter _output = new();

    public LoadAddTests()
    {
        Write("Acme.slnx", "<Solution />");
        Write("Directory.Packages.props", "<Project>\n  <ItemGroup>\n    <PackageVersion Include=\"Eolent.Audit\" Version=\"$(EolentVersion)\" />\n  </ItemGroup>\n</Project>\n");
        Write(".gitignore", "bin/\n");
        Write("src/Acme.Host/Acme.Host.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\">\n</Project>\n");
        Write("src/Acme.Host/Program.cs", HostProgram);
        Write("tests/Acme.Architecture.Tests/ArchitectureTests.cs", "class A { object Options = new() { HostProjects = [\"Acme.Host\"] }; }\n");
        Write("src/Acme.Sales/Acme.Sales.Api/module.json", "{ \"name\": \"sales\" }");
        Entity("Order", "string Number, DateOnly PlacedOn, string State, string? Note");
        Entity("OrderLine", "Guid OrderId, decimal Amount");
    }

    public void Dispose() => Directory.Delete(_root, true);

    private void Entity(string name, string fields)
    {
        Write($"src/Acme.Sales/Acme.Sales.Application/{name}Rules.cs", $"namespace Acme.Sales.Application;\n\npublic sealed record Create{name}({fields});\n");
        Write($"src/Acme.Sales/Acme.Sales.Application/{name}Service.cs", $"namespace Acme.Sales.Application;\n\npublic sealed class {name}Service;\n");
    }

    private void Write(string path, string text)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private string Read(string path) => File.ReadAllText(Path.Combine(_root, path));

    private Task<int> RunAsync(params string[] words) => new CliApp(_runner, _output).RunAsync(words, _root);

    [Fact]
    public async Task Codes_for_a_field_of_fixed_values_are_drafted_as_a_map_and_listed_as_gaps()
    {
        string[] names = ["State", "Priority", "Channel", "Kind", "Done"];
        Entity("Order", string.Join(", ", names.Select(static n => "string " + n)));
        var lists = string.Concat(names.Select(static n => $"    public static readonly IReadOnlyList<string> {n}Values = [\"Open\", \"Paid\"];\n"));
        Write("src/Acme.Sales/Acme.Sales.Application/OrderValidators.cs", "namespace Acme.Sales.Application;\n\npublic sealed class CreateOrderValidator\n{\n" + lists + "}\n");
        Write("import/Sales.import.json", """
            { "formatVersion": 1, "module": "Sales", "schema": "public", "entities": [ { "name": "Order", "plural": "Orders", "root": "orders" } ],
              "tables": [ { "table": "orders", "key": { "column": "id" }, "columns": [
                { "column": "state", "type": "int", "codes": [ { "value": "1", "name": "Open" }, { "value": "2", "name": null } ] },
                { "column": "priority", "type": "int" },
                { "column": "channel", "type": "string" },
                { "column": "kind", "type": "string", "codes": [ { "value": "Paid" }, { "value": "x", "name": "Void" } ] },
                { "column": "done", "type": "string", "codes": [ { "value": "o", "name": "Open" } ] } ] } ] }
            """);

        Assert.Equal(0, await RunAsync("load", "add"));

        using var mapping = JsonDocument.Parse(Read("load/mapping.json"));
        var fields = mapping.RootElement.GetProperty("entities")[0].GetProperty("fields");
        string Map(string field) => JsonSerializer.Serialize(fields.GetProperty(field).GetProperty("map"));
        Assert.Equal("""{"1":"Open","2":"?"}""", Map("state"));
        Assert.Equal("""{"?":"?"}""", Map("priority"));
        Assert.Equal("""{"Open":"Open","Paid":"Paid"}""", Map("channel"));
        Assert.Equal("""{"Paid":"Paid","x":"Void"}""", Map("kind"));
        Assert.Equal("""{"o":"Open"}""", Map("done"));
        Assert.Equal(
            [
                "- column orders.state holds codes and Sales.Order.state takes only Open, Paid: fill in each \"?\" of its \"map\" with one of these.",
                "- column orders.priority holds numbers and Sales.Order.priority takes only Open, Paid: no codes were read, so replace the \"?\" of its \"map\" by an entry for each old value.",
                "- column orders.channel goes into Sales.Order.channel, which takes only Open, Paid, and no codes were read: its \"map\" passes these values as they are; add every other old value to it.",
                "- column orders.kind: its codes are named Void, which Sales.Order.kind does not take (it takes only Open, Paid): change them in its \"map\".",
            ],
            Read("load/gaps.md").Split('\n').Where(static l => l.StartsWith("- column ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_load_project_and_its_mapping_come_from_the_report_and_every_gap_is_listed()
    {
        Write("import/Sales.import.json", Report);

        Assert.Equal(0, await RunAsync("load", "add", "--source", "oldshop"));
        Assert.Contains("Then `eolent load plan`", _output.ToString(), StringComparison.Ordinal);

        using var mapping = JsonDocument.Parse(Read("load/mapping.json"));
        var entities = mapping.RootElement.GetProperty("entities").EnumerateArray().ToList();
        // The order before its lines, whatever the report's order is.
        Assert.Equal(["Sales.Order", "Sales.OrderLine"], entities.Select(static e => e.GetProperty("target").GetString()));
        Assert.Equal("Open", entities[0].GetProperty("fields").GetProperty("state").GetProperty("map").GetProperty("1").GetString());
        Assert.Equal("Sales.Order", entities[1].GetProperty("fields").GetProperty("orderId").GetProperty("ref").GetString());
        Assert.Equal("orders.portal_password", mapping.RootElement.GetProperty("secretColumns")[0].GetString());
        Assert.Equal(
            ["Sales.Order count", "Sales.OrderLine count", "Sales.OrderLine amount"],
            mapping.RootElement.GetProperty("checks").EnumerateArray().Select(static c => c.GetProperty("id").GetString()));
        var gaps = Read("load/gaps.md");
        Assert.Contains("table audit_note: the application has no entity AuditNote", gaps, StringComparison.Ordinal);
        Assert.Contains("column orders.fax is not loaded", gaps, StringComparison.Ordinal);
        Assert.Contains("Sales.Order.note has no column.", gaps, StringComparison.Ordinal);
        Assert.Contains("orders.portal_password is a secret", gaps, StringComparison.Ordinal);
        Assert.Contains("timeZone", gaps, StringComparison.Ordinal);

        var program = Read("src/Acme.Load/Program.cs");
        Assert.Contains("modules.AddModule(new SalesModule());", program, StringComparison.Ordinal);
        Assert.Contains("builder.Services.AddEolentData<HostContext>(", program, StringComparison.Ordinal);
        Assert.Contains("builder.Services.AddEolentLoad();", program, StringComparison.Ordinal);
        Assert.Contains("new LoadWriter<Acme.Sales.Application.CreateOrderLine>", program, StringComparison.Ordinal);
        Assert.Contains("Module = \"sales\",", program, StringComparison.Ordinal);
        Assert.DoesNotContain("AddAuthentication", program, StringComparison.Ordinal);
        Assert.Contains("builder.Services.AddEolentLoadMap();", Read("src/Acme.Host/Program.cs"), StringComparison.Ordinal);
        Assert.Contains("InternalsVisibleTo Include=\"Acme.Load\"", Read("src/Acme.Host/Acme.Host.csproj"), StringComparison.Ordinal);
        Assert.Contains("\"Acme.Host\", \"Acme.Load\"", Read("tests/Acme.Architecture.Tests/ArchitectureTests.cs"), StringComparison.Ordinal);
        Assert.Contains("Eolent.Kernel.Load", Read("Directory.Packages.props"), StringComparison.Ordinal);
        Assert.Contains("load/load-key.env", Read(".gitignore"), StringComparison.Ordinal);
        Assert.Contains(_runner.Commands, static c => c.StartsWith("dotnet sln ", StringComparison.Ordinal));

        // The key is in its file only.
        var key = Read("load/load-key.env").Trim()["EOLENT_LOAD_KEY=".Length..];
        Assert.Equal(32, Convert.FromBase64String(key).Length);
        Assert.StartsWith("EOLENT_LOAD_KEY=", Read("load/load-key.env"), StringComparison.Ordinal);
        Assert.DoesNotContain(key, _output.ToString(), StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_root, "load", "load-key.env")));
        }
    }

    [Fact]
    public async Task A_repeat_keeps_what_a_person_changed_and_a_dry_run_writes_nothing()
    {
        Write("import/Sales.import.json", Report);
        Assert.Equal(0, await RunAsync("load", "add", "--dry-run"));
        Assert.False(Directory.Exists(Path.Combine(_root, "load")));
        Assert.Empty(_runner.Commands);
        Assert.Equal(HostProgram, Read("src/Acme.Host/Program.cs"));

        Assert.Equal(0, await RunAsync("load", "add"));
        var key = Read("load/load-key.env");
        Write("load/mapping.json", "mine");
        _runner.Commands.Clear();
        Assert.Equal(0, await RunAsync("load", "add"));

        Assert.Equal("mine", Read("load/mapping.json"));
        Assert.Equal(key, Read("load/load-key.env"));
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task A_names_file_that_a_person_removed_is_not_proposed_again_where_no_table_matches()
    {
        Write("import/Sales.import.json", Foreign);
        Assert.Equal(0, await RunAsync("load", "add"));
        Assert.Contains("Then `eolent load add --describe load/names.json`", _output.ToString(), StringComparison.Ordinal);
        File.Delete(Path.Combine(_root, "load", "names.json"));

        Assert.Equal(1, await RunAsync("load", "add"));

        Assert.False(File.Exists(Path.Combine(_root, "load", "names.json")));
    }

    [Fact]
    public async Task No_next_step_about_the_names_file_is_told_after_a_step_that_failed()
    {
        Write("import/Sales.import.json", Report.Replace("{ \"name\": \"AuditNote\", \"plural\": \"AuditNotes\", \"root\": \"audit_note\" }", "{ \"name\": \"Vermerk\", \"plural\": \"Vermerke\", \"root\": \"audit_note\" }", StringComparison.Ordinal));
        Write("src/Acme.Host/Program.cs", AddOnsHost);
        // No package of Eolent to put the add-on's next to.
        Write("src/Acme.Load/Acme.Load.csproj", "<Project />\n");

        Assert.Equal(1, await RunAsync("load", "add"));

        Assert.DoesNotContain("Some tables have names of no entity", _output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "load", "names.json")));

        // Once the step works, the file is proposed.
        File.Delete(Path.Combine(_root, "src/Acme.Load/Acme.Load.csproj"));
        Assert.Equal(0, await RunAsync("load", "add"));
        Assert.True(File.Exists(Path.Combine(_root, "load", "names.json")));
    }

    [Fact]
    public async Task A_names_file_that_a_person_removed_is_not_proposed_again()
    {
        // One table has the name of an entity and one has not, so the project is written and a names file proposed.
        Write("import/Sales.import.json", Report.Replace("{ \"name\": \"AuditNote\", \"plural\": \"AuditNotes\", \"root\": \"audit_note\" }", "{ \"name\": \"Vermerk\", \"plural\": \"Vermerke\", \"root\": \"audit_note\" }", StringComparison.Ordinal));
        Assert.Equal(0, await RunAsync("load", "add"));
        Assert.True(File.Exists(Path.Combine(_root, "load", "names.json")));
        Assert.Contains("Some tables have names of no entity", _output.ToString(), StringComparison.Ordinal);
        File.Delete(Path.Combine(_root, "load", "names.json"));

        Assert.Equal(0, await RunAsync("load", "add"));

        Assert.False(File.Exists(Path.Combine(_root, "load", "names.json")));
    }

    [Fact]
    public async Task A_description_file_alone_names_the_tables_and_what_it_cannot_say_is_a_gap()
    {
        Write("names.json", """{ "tables": { "bestellung": { "entity": "Order", "columns": { "nummer": { "property": "Number" } } } } }""");

        Assert.Equal(0, await RunAsync("load", "add", "--describe", "names.json"));

        Assert.Contains("\"column\": \"nummer\"", Read("load/mapping.json"), StringComparison.Ordinal);
        var gaps = Read("load/gaps.md");
        Assert.Contains("\"id\" is assumed", gaps, StringComparison.Ordinal);
        Assert.Contains("Sales.Order.placedOn has no column and the create requires it", gaps, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Parentheses_in_the_parameters_of_a_create_are_read_and_what_cannot_be_used_is_named_with_the_reason()
    {
        Write("import/Sales.import.json", Report);
        Write("src/Acme.Sales/Acme.Sales.Application/OrderRules.cs", """
            namespace Acme.Sales.Application;

            /// <summary>An order (record CreateIgnored(int x) in a comment is not one).</summary>
            public sealed record CreateOrder(
                [property: StringLength(20, MinimumLength = (1))] string Number, // the number (as printed)
                DateOnly PlacedOn = default(DateOnly),
                string State = "a, (b",
                Dictionary<string, int>? Note = null);

            public sealed class CreateOrderValidator : AbstractValidator<CreateOrder>;
            """);
        Write("src/Acme.Sales/Acme.Sales.Application/OrderLineRules.cs", "public sealed record CreateOrderLine\n{\n    public Guid OrderId { get; init; }\n}\n");
        Write("src/Acme.Sales/Acme.Sales.Application/AuditNoteRules.cs", "public sealed record CreateAuditNote(string Body);\n");

        Assert.Equal(0, await RunAsync("load", "add"));

        var mapping = Read("load/mapping.json");
        Assert.Contains("\"number\"", mapping, StringComparison.Ordinal);
        Assert.Contains("\"placedOn\"", mapping, StringComparison.Ordinal);
        Assert.Contains("\"state\"", mapping, StringComparison.Ordinal);
        var gaps = Read("load/gaps.md");
        Assert.Contains("table order_line: Sales.OrderLine cannot be loaded: CreateOrderLine has no parameters in parentheses", gaps, StringComparison.Ordinal);
        Assert.Contains("table audit_note: Sales.AuditNote cannot be loaded: there is no AuditNoteService.cs", gaps, StringComparison.Ordinal);
        Assert.Contains("Sales.Order.note has no column.", gaps, StringComparison.Ordinal);
        Assert.DoesNotContain("has no entity", gaps, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_module_with_a_loading_operation_is_written_through_it_and_the_mapping_may_name_what_only_it_takes()
    {
        Write("import/Sales.import.json", Report);
        Write("src/Acme.Sales/Acme.Sales.Application/OrderRules.cs", "public sealed record CreateOrder(string Number);\n");
        Write("src/Acme.Sales/Acme.Sales.Application/OrderService.cs", "public sealed class OrderService\n{\n    public void LoadAsync(LoadOrder request) { }\n    public void ReloadAsync(LoadOrder request) { }\n}\n");
        Write("src/Acme.Sales/Acme.Sales.Application/OrderLoad.cs", "public sealed record LoadOrder(string Number, DateOnly? PlacedOn = null);\npublic static class OrderBusinessRules;\n");

        Assert.Equal(0, await RunAsync("load", "add"));

        var program = Read("src/Acme.Load/Program.cs");
        Assert.Contains("new LoadWriter<Acme.Sales.Application.LoadOrder>", program, StringComparison.Ordinal);
        Assert.Contains("MayMark = Acme.Sales.Application.OrderBusinessRules.LoadMayMark,", program, StringComparison.Ordinal);
        Assert.Contains("LoadAsync(request, record.LegacyId, record.Mark, cancellationToken)", program, StringComparison.Ordinal);
        Assert.Contains("ReloadAsync(record.Id, request, record.Mark, cancellationToken)", program, StringComparison.Ordinal);
        Assert.Contains("\"placedOn\"", Read("load/mapping.json"), StringComparison.Ordinal);
    }

    private const string AddOnsHost = """
        using Acme.Sales.Api;
        using Eolent.Invoicing.Api;
        using Eolent.Kernel.Data;
        using Eolent.Parties.Api;
        using Eolent.Payments.Api;

        var builder = WebApplication.CreateBuilder(args);
        var connection = builder.Configuration["APP_CONNECTION"];
        builder.Services.AddEolent(modules =>
        {
            modules.AddModule(new SalesModule());
            modules.AddModule(new PartiesModule());
            modules.AddModule(new InvoicingModule());
            modules.AddModule(new PaymentsModule());
        });
        builder.Services.AddEolentData<HostContext>((_, options) => options.UseEolentPostgreSql(connection));

        var app = builder.Build();
        app.Run();
        """;

    [Fact]
    public async Task The_add_ons_that_have_writers_for_a_load_are_registered_and_what_their_load_needs_is_named()
    {
        Write("src/Acme.Host/Program.cs", AddOnsHost);
        Write("import/Sales.import.json", Report.Replace("{ \"name\": \"AuditNote\", \"plural\": \"AuditNotes\", \"root\": \"audit_note\" }", "{ \"name\": \"Company\", \"plural\": \"Companies\", \"root\": \"audit_note\" }", StringComparison.Ordinal));

        Assert.Equal(0, await RunAsync("load", "add"));

        var program = Read("src/Acme.Load/Program.cs");
        foreach (var addOn in new[] { "Parties", "Invoicing", "Payments" })
        {
            Assert.Contains($"using Eolent.{addOn}.Load;", program, StringComparison.Ordinal);
            Assert.Contains($"builder.Services.Add{addOn}LoadWriters();", program, StringComparison.Ordinal);
            Assert.Contains($"<PackageReference Include=\"Eolent.{addOn}.Load\" />", Read("src/Acme.Load/Acme.Load.csproj"), StringComparison.Ordinal);
            Assert.Contains($"<PackageVersion Include=\"Eolent.{addOn}.Load\"", Read("Directory.Packages.props"), StringComparison.Ordinal);
        }

        Assert.True(program.IndexOf("AddPartiesLoadWriters", StringComparison.Ordinal) < program.IndexOf("AddInvoicingLoadWriters", StringComparison.Ordinal));
        var gaps = Read("load/gaps.md");
        Assert.Contains("AcceptsPaymentState = true", gaps, StringComparison.Ordinal);
        Assert.Contains("table audit_note: Parties.Company is written by the Parties add-on", gaps, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_repeat_adds_what_the_application_got_since_and_keeps_what_a_person_changed()
    {
        Write("import/Sales.import.json", Report);
        Assert.Equal(0, await RunAsync("load", "add"));
        var path = "src/Acme.Load/Program.cs";
        Write(path, Read(path).Replace("builder.Services.AddEolentLoad();", "builder.Services.AddEolentLoad();\n        builder.Services.AddSingleton<MyUsers>();", StringComparison.Ordinal));
        var mapping = Read("load/mapping.json").Replace("\"UTC\"", "\"Europe/Prague\"", StringComparison.Ordinal);
        Write("load/mapping.json", mapping);

        // Nothing new: nothing changes.
        var before = Read(path);
        Assert.Equal(0, await RunAsync("load", "add"));
        Assert.Equal(before, Read(path));

        // An entity and an add-on that came since.
        Entity("AuditNote", "string Text");
        Write("import/Sales.import.json", Report.Replace("{ \"table\": \"audit_note\", \"key\": { \"column\": \"id\" }, \"columns\": [] }", "{ \"table\": \"audit_note\", \"key\": { \"column\": \"id\" }, \"columns\": [ { \"column\": \"text\", \"property\": \"Text\" } ] }", StringComparison.Ordinal));
        Write("src/Acme.Host/Program.cs", Read("src/Acme.Host/Program.cs")
            .Replace("using Acme.Sales.Api;", "using Acme.Sales.Api;\nusing Eolent.Parties.Api;", StringComparison.Ordinal)
            .Replace("modules.AddModule(new SalesModule());", "modules.AddModule(new SalesModule());\n    modules.AddModule(new PartiesModule());", StringComparison.Ordinal)
            .Replace("builder.Services.AddEolentAudit();", "builder.Services.AddEolentAudit();\nbuilder.Services.AddEolentSettings();", StringComparison.Ordinal));

        Assert.Equal(0, await RunAsync("load", "add"));

        var program = Read(path);
        Assert.Contains("builder.Services.AddSingleton<MyUsers>();", program, StringComparison.Ordinal);
        Assert.Contains("modules.AddModule(new PartiesModule());", program, StringComparison.Ordinal);
        Assert.Contains("builder.Services.AddEolentSettings();", program, StringComparison.Ordinal);
        Assert.Contains("builder.Services.AddPartiesLoadWriters();", program, StringComparison.Ordinal);
        Assert.Contains("using Eolent.Parties.Load;", program, StringComparison.Ordinal);
        Assert.Contains("new LoadWriter<Acme.Sales.Application.CreateAuditNote>", program, StringComparison.Ordinal);
        Assert.Single(program.Split("new LoadWriter<Acme.Sales.Application.CreateOrder>").Skip(1));
        Assert.Single(program.Split("AddEolentData<").Skip(1));
        // The mapping is the person's: what it lacks is told, not written.
        Assert.Equal(mapping, Read("load/mapping.json"));
        Assert.Contains("load/mapping.json has no entry for Sales.AuditNote", Read("load/gaps.md"), StringComparison.Ordinal);
        Assert.Contains("Eolent.Parties.Load", Read("src/Acme.Load/Acme.Load.csproj"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Foreign_table_names_give_a_names_file_to_fill_in_and_not_an_error()
    {
        Write("import/Sales.import.json", Foreign);

        Assert.Equal(0, await RunAsync("load", "add"));

        Assert.False(File.Exists(Path.Combine(_root, "load/mapping.json")));
        var proposed = Read("load/names.json");
        using (var json = JsonDocument.Parse(proposed))
        {
            var table = json.RootElement.GetProperty("tables").GetProperty("bestellung");
            Assert.Equal(("?", "Bestellung"), (table.GetProperty("entity").GetString(), table.GetProperty("readAs").GetString()));
            Assert.Equal(["nummer"], table.GetProperty("columns").EnumerateObject().Select(static c => c.Name));
            Assert.Equal("?", table.GetProperty("columns").GetProperty("nummer").GetProperty("property").GetString());
        }

        Write("load/names.json", proposed.Replace("\"entity\": \"?\"", "\"entity\": \"Order\"", StringComparison.Ordinal).Replace("\"property\": \"?\"", "\"property\": \"Number\"", StringComparison.Ordinal));
        Assert.Equal(0, await RunAsync("load", "add", "--describe", "load/names.json"));

        using var mapping = JsonDocument.Parse(Read("load/mapping.json"));
        var entry = mapping.RootElement.GetProperty("entities")[0];
        Assert.Equal(("Sales.Order", "nummer"), (entry.GetProperty("target").GetString(), entry.GetProperty("fields").GetProperty("number").GetProperty("column").GetString()));
    }

    [Fact]
    public async Task Tables_of_one_name_in_two_modules_are_named_and_decided_apart()
    {
        Write("import/Sales.import.json", Foreign);
        Write("import/Shop.import.json", Foreign.Replace("\"module\": \"Sales\"", "\"module\": \"Shop\"", StringComparison.Ordinal));

        Assert.Equal(0, await RunAsync("load", "add"));

        using (var json = JsonDocument.Parse(Read("load/names.json")))
        {
            var tables = json.RootElement.GetProperty("tables");
            Assert.Equal(["Sales.bestellung", "Shop.bestellung"], tables.EnumerateObject().Select(static t => t.Name));
        }

        Write("names.json", """
            { "tables": {
              "Shop.bestellung": { "entity": "Order", "columns": { "nummer": { "property": "Number" }, "nope": { "property": "X" } } },
              "Gone.bestellung": { "entity": "Order" }, "rechnung": { "entity": "Order" } } }
            """);

        Assert.Equal(0, await RunAsync("load", "add", "--describe", "names.json"));

        using var mapping = JsonDocument.Parse(Read("load/mapping.json"));
        Assert.Equal("Sales.Order", Assert.Single(mapping.RootElement.GetProperty("entities").EnumerateArray()).GetProperty("target").GetString());
        var said = _output.ToString();
        Assert.Contains("no table rechnung", said, StringComparison.Ordinal);
        Assert.Contains("no table Gone.bestellung", said, StringComparison.Ordinal);
        Assert.Contains("Shop.bestellung has no column nope", said, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_names_file_that_db_import_read_too_names_one_entity_of_a_table_that_lies_under_several()
    {
        // The report as `db import` leaves it with this names file: the entity over the table alone has the name.
        Write("import/Sales.import.json", """
            { "formatVersion": 1, "module": "Sales", "database": "postgresql", "schema": "public",
              "entities": [
                { "name": "Quote", "plural": "Quotes", "root": "sale", "requiredParts": [ "quote" ] },
                { "name": "Order", "plural": "Orders", "root": "sale", "rootOnly": true } ],
              "tables": [
                { "table": "sale", "key": { "column": "id" }, "columns": [ { "column": "id", "use": "key" }, { "column": "number", "property": "Number" } ] },
                { "table": "quote", "key": { "column": "sale_id" }, "columns": [ { "column": "sale_id", "use": "key" } ] } ] }
            """);
        Write("names.json", """{ "tables": { "sale": { "entity": "Order" } } }""");

        Assert.Equal(0, await RunAsync("load", "add", "--describe", "names.json"));

        using var mapping = JsonDocument.Parse(Read("load/mapping.json"));
        Assert.Equal("sale", Assert.Single(mapping.RootElement.GetProperty("entities").EnumerateArray()).GetProperty("from").GetString());
        Assert.Single(mapping.RootElement.GetProperty("checks").EnumerateArray());
    }

    [Fact]
    public async Task A_source_and_a_table_with_long_names_get_an_alias()
    {
        Write("import/Sales.import.json", Report);

        Assert.Equal(0, await RunAsync("load", "add", "--source", "the-old-application-of-company"));

        using var mapping = JsonDocument.Parse(Read("load/mapping.json"));
        Assert.All(mapping.RootElement.GetProperty("entities").EnumerateArray(), static e => Assert.Equal("ord", e.GetProperty("alias").GetString()));
    }

    [Fact]
    public async Task A_reference_goes_to_the_table_of_its_own_report_when_another_report_has_one_of_the_name()
    {
        Write("import/Sales.import.json", Report);
        Write("import/Shop.import.json", """
            { "formatVersion": 1, "module": "Shop", "database": "postgresql", "schema": "public",
              "entities": [ { "name": "OrderLine", "plural": "OrderLines", "root": "orders" } ],
              "tables": [ { "table": "orders", "key": { "column": "id" }, "columns": [ { "column": "id", "use": "key" }, { "column": "amount", "property": "Amount" } ] } ] }
            """);

        Assert.Equal(0, await RunAsync("load", "add"));

        using var mapping = JsonDocument.Parse(Read("load/mapping.json"));
        var lines = mapping.RootElement.GetProperty("entities").EnumerateArray().Single(static e => e.GetProperty("from").GetString() == "order_line");
        Assert.Equal("Sales.Order", lines.GetProperty("fields").GetProperty("orderId").GetProperty("ref").GetString());
    }

    [Fact]
    public async Task A_table_of_one_name_is_named_with_its_module_also_where_it_is_no_root()
    {
        Write("import/Sales.import.json", Foreign);
        Write("import/Shop.import.json", """
            { "formatVersion": 1, "module": "Shop", "schema": "shop", "entities": [],
              "tables": [ { "table": "bestellung", "key": { "column": "id" }, "columns": [] } ] }
            """);

        Assert.Equal(0, await RunAsync("load", "add"));

        using var json = JsonDocument.Parse(Read("load/names.json"));
        Assert.Equal(["Sales.bestellung"], json.RootElement.GetProperty("tables").EnumerateObject().Select(static t => t.Name));
    }

    [Fact]
    public async Task A_code_that_a_names_file_leaves_open_is_no_name()
    {
        Write("import/Sales.import.json", Report);
        Write("names.json", """{ "tables": { "orders": { "columns": { "state": { "codes": { "1": "?" } } } } } }""");

        Assert.Equal(0, await RunAsync("load", "add", "--describe", "names.json"));

        using var mapping = JsonDocument.Parse(Read("load/mapping.json"));
        var order = mapping.RootElement.GetProperty("entities").EnumerateArray().Single(static e => e.GetProperty("target").GetString() == "Sales.Order");
        Assert.Equal("Open", order.GetProperty("fields").GetProperty("state").GetProperty("map").GetProperty("1").GetString());
    }

    [Fact]
    public async Task A_column_that_one_modules_table_lacks_is_told_for_that_module()
    {
        Write("import/Sales.import.json", Foreign);
        Write("import/Shop.import.json", """
            { "formatVersion": 1, "module": "Shop", "schema": "shop", "entities": [],
              "tables": [ { "table": "bestellung", "key": { "column": "id" }, "columns": [ { "column": "id", "use": "key" } ] } ] }
            """);
        Write("names.json", """{ "tables": { "bestellung": { "entity": "Order", "columns": { "nummer": { "property": "Number" } } } } }""");

        Assert.Equal(0, await RunAsync("load", "add", "--describe", "names.json"));

        Assert.Contains("bestellung has no column nummer in the report of Shop", _output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("in the report of Sales", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_report_for_a_load_asks_nothing_that_only_an_adoption_needs()
    {
        var report = ImportReport.Parse("""
            { "formatVersion": 1, "module": "Sales", "database": "postgresql", "schema": "public",
              "compatibility": [ { "id": "newColumns", "question": "Does the other application accept new columns?" } ],
              "entities": [ { "name": "Order", "plural": "Orders", "root": "orders" } ],
              "tables": [ { "table": "orders", "key": { "column": "id" }, "adoption": { "identifier": "new", "version": "xmin" }, "columns": [
                { "column": "state", "codes": [ { "value": "1", "name": null } ] },
                { "column": "placed_on", "required": { "needed": true } } ] } ],
              "grants": [ "GRANT SELECT ON orders TO eolent_app;" ], "risks": [ "A risk." ] }
            """, "Sales.import.json");

        var adoption = ImportMarkdown.Render(report);
        var load = ImportMarkdown.Render(report, forLoad: true);

        foreach (var only in new[] { "compatibility.newColumns", "switch writing on", "## Grants", "## Risks", "## Space", "Identifier:", "required without a default" })
        {
            Assert.Contains(only, adoption, StringComparison.Ordinal);
            Assert.DoesNotContain(only, load, StringComparison.Ordinal);
        }

        Assert.Contains("orders.state: name the codes 1", load, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_repeat_tells_once_what_it_cannot_place_and_adds_no_module_that_the_host_has_only_in_a_comment()
    {
        Write("import/Sales.import.json", Report);
        Assert.Equal(0, await RunAsync("load", "add"));
        var path = "src/Acme.Load/Program.cs";
        // Without this line nothing says where a writer goes.
        Write(path, Read(path).Replace("await using var app = builder.Build();", "var app = builder.Build();", StringComparison.Ordinal));
        Entity("AuditNote", "string Text");
        Write("import/Sales.import.json", Report.Replace("{ \"table\": \"audit_note\", \"key\": { \"column\": \"id\" }, \"columns\": [] }", "{ \"table\": \"audit_note\", \"key\": { \"column\": \"id\" }, \"columns\": [ { \"column\": \"text\", \"property\": \"Text\" } ] }", StringComparison.Ordinal));
        Write("src/Acme.Host/Program.cs", Read("src/Acme.Host/Program.cs")
            .Replace("modules.AddModule(new SalesModule());", "modules.AddModule(new SalesModule());\n    // modules.AddModule(new PartiesModule());", StringComparison.Ordinal));

        Assert.Equal(0, await RunAsync("load", "add", "--json"));
        var gaps = Read("load/gaps.md");
        var said = _output.ToString().Length;
        Assert.Equal(0, await RunAsync("load", "add", "--json"));

        Assert.DoesNotContain("the writer of Sales.AuditNote", _output.ToString()[said..], StringComparison.Ordinal);
        Assert.Contains("the writer of Sales.AuditNote", _output.ToString()[..said], StringComparison.Ordinal);
        Assert.Contains("the writer of Sales.AuditNote", gaps, StringComparison.Ordinal);
        Assert.Equal(gaps, Read("load/gaps.md"));
        // One item, with the writer as a block of code inside it.
        Assert.Contains("Add it by hand:\n  ```csharp\n  builder.Services.AddEolentLoadWriter(", gaps, StringComparison.Ordinal);
        Assert.All(gaps.Split('\n').Skip(2).Where(static l => l.Length > 0), static l => Assert.True(l.StartsWith("- ", StringComparison.Ordinal) || l.StartsWith("  ", StringComparison.Ordinal), l));
        Assert.DoesNotContain("PartiesModule", Read(path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_deleted_gap_stays_deleted_and_an_item_to_place_by_hand_goes_once_it_is_there()
    {
        Write("import/Sales.import.json", Report);
        Assert.Equal(0, await RunAsync("load", "add"));
        var path = "src/Acme.Load/Program.cs";
        var deleted = Read("load/gaps.md").Split('\n').First(static l => l.StartsWith("- ", StringComparison.Ordinal));
        Write("load/gaps.md", Read("load/gaps.md").Replace(deleted + "\n", string.Empty, StringComparison.Ordinal));
        // Without these lines nothing says where a writer or a module goes.
        var program = Read(path);
        Write(path, program.Replace("await using var app = builder.Build();", "var app = builder.Build();", StringComparison.Ordinal)
            .Replace("modules.AddModule(new SalesModule());", "modules.AddModule(new SalesModule())\n    ;", StringComparison.Ordinal));
        Entity("AuditNote", "string Text");
        Write("import/Sales.import.json", Report.Replace("{ \"table\": \"audit_note\", \"key\": { \"column\": \"id\" }, \"columns\": [] }", "{ \"table\": \"audit_note\", \"key\": { \"column\": \"id\" }, \"columns\": [ { \"column\": \"text\", \"property\": \"Text\" } ] }", StringComparison.Ordinal));
        Write("src/Acme.Host/Program.cs", Read("src/Acme.Host/Program.cs")
            .Replace("using Acme.Sales.Api;", "using Acme.Sales.Api;\nusing Eolent.Parties.Api;", StringComparison.Ordinal)
            .Replace("modules.AddModule(new SalesModule());", "modules.AddModule(new SalesModule());\n    modules.AddModule(new PartiesModule());", StringComparison.Ordinal));
        Assert.Equal(0, await RunAsync("load", "add"));
        var gaps = Read("load/gaps.md");
        Assert.DoesNotContain(deleted, gaps, StringComparison.Ordinal);
        Assert.Contains("- the writer of Sales.AuditNote", gaps, StringComparison.Ordinal);
        Assert.Contains("- PartiesModule: register it", gaps, StringComparison.Ordinal);
        Write("load/gaps.md", gaps + "- a note of mine\n");

        // The person places the writer and the module by hand, and puts the line back, so that the command places the add-on.
        var block = gaps[gaps.IndexOf("```csharp", gaps.IndexOf("- the writer of Sales.AuditNote", StringComparison.Ordinal), StringComparison.Ordinal)..];
        var writer = block["```csharp".Length..block.IndexOf("```", 3, StringComparison.Ordinal)];
        Write(path, Read(path).Replace("var app = builder.Build();", writer + "\nawait using var app = builder.Build();", StringComparison.Ordinal)
            .Replace("modules.AddModule(new SalesModule())\n    ;", "modules.AddModule(new SalesModule())\n    ;\n    modules.AddModule(new PartiesModule());", StringComparison.Ordinal));
        Assert.Equal(0, await RunAsync("load", "add"));

        var left = Read("load/gaps.md");
        Assert.DoesNotContain("Sales.AuditNote: the load project", left, StringComparison.Ordinal);
        Assert.DoesNotContain("PartiesModule", left, StringComparison.Ordinal);
        Assert.DoesNotContain("```", left, StringComparison.Ordinal);
        Assert.Contains("- a note of mine", left, StringComparison.Ordinal);
        Assert.DoesNotContain(deleted, left, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_repeat_does_not_put_back_what_a_person_removed()
    {
        Write("src/Acme.Host/Program.cs", AddOnsHost);
        Write("import/Sales.import.json", Report);
        Assert.Equal(0, await RunAsync("load", "add"));
        var path = "src/Acme.Load/Program.cs";
        var program = Read(path);
        var writer = program.IndexOf("builder.Services.AddEolentLoadWriter(new LoadWriter<Acme.Sales.Application.CreateOrder>", StringComparison.Ordinal);
        var end = program.IndexOf("});", writer, StringComparison.Ordinal) + 3;
        var removed = (program[..writer] + program[end..])
            .Replace("builder.Services.AddPartiesLoadWriters();", string.Empty, StringComparison.Ordinal)
            .Replace("modules.AddModule(new PaymentsModule());", string.Empty, StringComparison.Ordinal);
        Write(path, removed);
        var project = Read("src/Acme.Load/Acme.Load.csproj").Replace("<PackageReference Include=\"Eolent.Parties.Load\" />", string.Empty, StringComparison.Ordinal);
        Write("src/Acme.Load/Acme.Load.csproj", project);
        var versions = Read("Directory.Packages.props").Replace("<PackageVersion Include=\"Eolent.Parties.Load\" Version=\"$(EolentVersion)\" />", string.Empty, StringComparison.Ordinal);
        Write("Directory.Packages.props", versions);

        Assert.Equal(0, await RunAsync("load", "add"));

        Assert.Equal(removed, Read(path));
        Assert.Equal(project, Read("src/Acme.Load/Acme.Load.csproj"));
        Assert.Equal(versions, Read("Directory.Packages.props"));
        Assert.Contains("writer Sales.Order\n", Read("load/added.txt"), StringComparison.Ordinal);

        // Its line taken out of the record, it is added again.
        Write("load/added.txt", Read("load/added.txt").Replace("writer Sales.Order\n", string.Empty, StringComparison.Ordinal));
        Assert.Equal(0, await RunAsync("load", "add"));
        Assert.Contains("new LoadWriter<Acme.Sales.Application.CreateOrder>", Read(path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_registration_whose_name_begins_another_is_added_and_a_commented_line_places_nothing()
    {
        Write("import/Sales.import.json", Report);
        Assert.Equal(0, await RunAsync("load", "add"));
        var path = "src/Acme.Load/Program.cs";
        Write(path, Read(path).Replace("builder.Services.AddEolentLoad();", "builder.Services.AddEolentSettingsStore();\n/*\nbuilder.Services.AddEolentLoad();\nmodules.AddModule(new OldModule());\nbuilder.Services.AddEolentSettings();\nbuilder.Services.AddPartiesLoadWriters();\n*/\n// modules.AddModule(new PartiesModule());\nbuilder.Services.AddEolentLoad();", StringComparison.Ordinal));
        Write("src/Acme.Host/Program.cs", Read("src/Acme.Host/Program.cs")
            .Replace("using Acme.Sales.Api;", "using Acme.Sales.Api;\nusing Eolent.Parties.Api;", StringComparison.Ordinal)
            .Replace("modules.AddModule(new SalesModule());", "modules.AddModule(new SalesModule());\n    modules.AddModule(new PartiesModule());", StringComparison.Ordinal)
            .Replace("builder.Services.AddEolentAudit();", "builder.Services.AddEolentAudit();\nbuilder.Services.AddEolentSettings();", StringComparison.Ordinal));

        Assert.Equal(0, await RunAsync("load", "add"));

        var program = Read(path);
        var end = program.IndexOf("*/", StringComparison.Ordinal);
        // Added although a comment has the same line, and outside the comment.
        Assert.True(program.LastIndexOf("builder.Services.AddEolentSettings();", StringComparison.Ordinal) > end);
        Assert.True(program.LastIndexOf("builder.Services.AddPartiesLoadWriters();", StringComparison.Ordinal) > end);
        Assert.Matches(@"(?m)^\s*modules\.AddModule\(new PartiesModule\(\)\);", program);
        Assert.DoesNotContain("new PartiesModule", program[program.IndexOf("/*", StringComparison.Ordinal)..end], StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_setup_that_Payments_needs_goes_from_the_gaps_once_it_is_said()
    {
        Write("src/Acme.Host/Program.cs", AddOnsHost);
        Write("import/Sales.import.json", Report);
        Assert.Equal(0, await RunAsync("load", "add"));
        Assert.Contains("AcceptsPaymentState = true", Read("load/gaps.md"), StringComparison.Ordinal);
        foreach (var program in new[] { "src/Acme.Host/Program.cs", "src/Acme.Load/Program.cs" })
        {
            Write(program, Read(program).Replace("new InvoicingModule()", "new InvoicingModule { AcceptsPaymentState = true }", StringComparison.Ordinal));
        }

        Assert.Equal(0, await RunAsync("load", "add"));

        Assert.DoesNotContain("AcceptsPaymentState", Read("load/gaps.md"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_description_it_says_how_to_make_one()
    {
        Assert.Equal(1, await RunAsync("load", "add"));

        Assert.Contains("eolent db import", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_load_commands_are_those_of_the_load_project()
    {
        Assert.Equal(1, await RunAsync("load", "plan"));
        Assert.Contains("eolent load add", _output.ToString(), StringComparison.Ordinal);
        Write("src/Acme.Load/Acme.Load.csproj", "<Project />");

        Assert.Equal(0, await RunAsync("load", "run", "--overwrite", "Sales.Order", "--dry-run", "--json"));

        Assert.StartsWith("dotnet build ", _runner.Commands[0], StringComparison.Ordinal);
        Assert.EndsWith("Acme.Load.csproj -- run --overwrite Sales.Order --dry-run --json", _runner.Commands[1], StringComparison.Ordinal);
        _runner.Exit = 1;
        Assert.Equal(1, await RunAsync("load", "check"));
    }

    private sealed class Runner : IProcessRunner
    {
        public List<string> Commands { get; } = [];

        public int Exit { get; set; }

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory)
        {
            Commands.Add(file + " " + string.Join(' ', arguments));
            return Task.FromResult((arguments[0] == "run" ? Exit : 0, "answer"));
        }

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string> environment)
            => RunAsync(file, arguments, workingDirectory);
    }

    [Fact]
    public void The_map_is_added_after_a_registration_over_several_lines()
    {
        var program = "builder.Services.AddEolentData<AppDbContext>(\n    options => options\n        .UseNpgsql(connection));\nvar app = builder.Build();\n";
        Assert.Contains(".UseNpgsql(connection));\n// The tables", LoadAdd.AddLoadMap(program), StringComparison.Ordinal);
    }
}
