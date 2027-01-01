using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary>
/// <c>--ui</c> on <c>entity add</c> and <c>module add</c>: the entity's definition and <c>@eolent/web screens</c> (docs/plans/web-delegation.md). What the screens look like is <c>@eolent/web</c>'s, tested in
/// eolent-react (its golden test holds it to what this command line wrote at 0.2.0-alpha.4); CI type-checks, tests and builds a web project made through this command line (build/check-web-template.sh).
/// </summary>
[Collection(WebToolTests.Name)]
public sealed class WebDelegationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-web-" + Guid.NewGuid().ToString("N"));
    private readonly Recorder _runner = new();
    private readonly StringWriter _output = new();
    private readonly Dictionary<string, string> _environment = new(StringComparer.Ordinal);

    public WebDelegationTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "Acme.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"), "<Project><PropertyGroup><EolentVersion>9.9.9-alpha.1</EolentVersion></PropertyGroup></Project>");
        var module = Path.Combine(_root, "src", "Acme.Billing");
        Directory.CreateDirectory(Path.Combine(module, "Acme.Billing.Domain"));
        var api = Path.Combine(module, "Acme.Billing.Api");
        Directory.CreateDirectory(api);
        foreach (var (from, to) in new[] { ("ModuleNameModule.cs", "BillingModule.cs"), ("ModuleNameEndpoints.cs", "BillingEndpoints.cs"), ("module.json", "module.json") })
        {
            File.WriteAllText(Path.Combine(api, to), Template(from));
        }

        WebTool.Environment = name => _environment.GetValueOrDefault(name);
    }

    public void Dispose()
    {
        WebTool.Environment = Environment.GetEnvironmentVariable;
        Directory.Delete(_root, true);
    }

    private static string Npx => OperatingSystem.IsWindows() ? "npx.cmd" : "npx";

    private static string Root(params string[] path)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var found = Path.Combine([directory.FullName, .. path]);
            if (File.Exists(found))
            {
                return File.ReadAllText(found);
            }
        }

        throw new FileNotFoundException(Path.Combine(path));
    }

    private static string Template(string file)
        => Root("templates", "eolent-module", "content", "src", "AppPrefix.ModuleName", "AppPrefix.ModuleName.Api", file)
            .Replace("AppPrefix", "Acme", StringComparison.Ordinal).Replace("ModuleName", "Billing", StringComparison.Ordinal)
            .Replace("EntityName", "Invoice", StringComparison.Ordinal).Replace("EntityPlural", "Invoices", StringComparison.Ordinal)
            .Replace("entityname", "invoice", StringComparison.Ordinal).Replace("entityplural", "invoices", StringComparison.Ordinal)
            .Replace("modulekey", "billing", StringComparison.Ordinal);

    private string Web => Path.Combine(_root, "web");

    private void MakeWebProject()
    {
        Directory.CreateDirectory(Path.Combine(Web, "src", "modules"));
        File.WriteAllText(Path.Combine(Web, "package.json"), "{}");
        File.WriteAllText(Path.Combine(Web, "src", "modules", "index.ts"), "// the web project's module registry\n");
    }

    private string Definition(string entity) => Path.Combine(_root, "src", "Acme.Billing", "entities", entity + ".json");

    private Task<int> RunAsync(params string[] words) => new CliApp(_runner, _output).RunAsync(words, _root);

    private string Screens(string entity, string package = "@eolent/web@9.9.9-alpha.1")
        => $"{Npx} --yes --package {package} eolent-web screens --definition {Definition(entity)} --web {Web} --json";

    [Fact]
    public void The_definition_has_the_names_this_command_line_serves_an_entity_under()
    {
        // The WorkItem of eolent-react's golden test (packages/web/src/golden.test.ts): the definition @eolent/web was held to against this command line's screens of 0.2.0-alpha.4.
        var (fields, problem) = EntityDefinition.ParseFields(
            ["title:string:required:120", "estimate:int", "cost:decimal", "done:bool:required", "due:date", "closedAt:datetime", "ticketId:guid:required:ref=Ticket", "notes:string:500", "email:string", "status:string:required:20:values=Open|InProgress|Closed:default=Open"]);
        Assert.Null(problem);
        var entity = new EntityDefinition("WorkItem", "WorkItems", fields, Delete: true);
        var targets = new Dictionary<string, ReferenceTarget>(StringComparer.Ordinal) { ["TicketId"] = new("Ticket", "Tickets", "tickets", "ticketId", "name") };
        var written = JsonNode.Parse(WebDefinition.Text("Tracker", entity, targets));
        var expected = JsonNode.Parse("""
            {
              "definitionVersion": 2, "module": "Tracker", "entity": "WorkItem", "plural": "WorkItems",
              "apiPath": "work-items", "idParam": "workItemId", "operationPrefix": "trackerWorkItems",
              "fields": [
                { "name": "title", "type": "string", "required": true, "length": 120 },
                { "name": "estimate", "type": "int", "required": false },
                { "name": "cost", "type": "decimal", "required": false, "scale": 4 },
                { "name": "done", "type": "bool", "required": true },
                { "name": "due", "type": "date", "required": false },
                { "name": "closedAt", "type": "datetime", "required": false },
                { "name": "ticketId", "type": "guid", "required": true, "reference": "Ticket" },
                { "name": "notes", "type": "string", "required": false, "length": 500 },
                { "name": "email", "type": "string", "required": false, "length": 100 },
                { "name": "status", "type": "string", "required": true, "length": 20, "values": ["Open", "InProgress", "Closed"], "default": "Open" }
              ],
              "create": true, "update": true, "delete": true, "deletePermission": "Delete",
              "references": { "ticketId": { "entity": "Ticket", "apiPath": "tickets", "idParam": "ticketId", "display": "name", "plural": "Tickets" } },
              "search": true
            }
            """);
        Assert.True(JsonNode.DeepEquals(expected, written), written!.ToJsonString());
    }

    [Theory]
    [InlineData("person", "ownerUserId")]
    [InlineData("department", "departmentId")]
    public void An_owned_entity_s_definition_has_the_owner_block_and_leaves_the_owner_out_of_the_fields(string rule, string ownerProperty)
    {
        // The shape of the owner block of @eolent/web (eolent-react definition.schema.json, version 2): rule, then the last parts of the ReadAll and WriteAll permissions; no owner property among the fields.
        var (fields, problem) = EntityDefinition.ParseFields(["title:string:required:120"]);
        Assert.Null(problem);
        var entity = new EntityDefinition("Register", "Registers", [.. fields, EntityDefinition.OwnerField(rule)], Owned: rule);
        var written = JsonNode.Parse(WebDefinition.Text("Records", entity, new Dictionary<string, ReferenceTarget>(StringComparer.Ordinal)))!;

        Assert.Equal(["title"], written["fields"]!.AsArray().Select(static f => f!["name"]!.GetValue<string>()));
        Assert.DoesNotContain(ownerProperty, written.ToJsonString(), StringComparison.Ordinal);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse($$"""{ "rule": "{{rule}}", "readAllPermission": "ReadAll", "writeAllPermission": "WriteAll" }"""), written["owner"]), written.ToJsonString());

        // Version 1 (an application whose @eolent/web refuses the block) is written as before: no owner block, the client's department field stays.
        var old = JsonNode.Parse(WebDefinition.Text("Records", entity, new Dictionary<string, ReferenceTarget>(StringComparer.Ordinal), 1))!;
        Assert.Null(old["owner"]);
        Assert.Equal(rule == "department" ? ["title", "departmentId"] : ["title"], old["fields"]!.AsArray().Select(static f => f!["name"]!.GetValue<string>()));
    }

    [Fact]
    public void An_entity_that_is_not_owned_has_no_owner_block()
    {
        var (fields, _) = EntityDefinition.ParseFields(["title:string:required:120"]);
        var written = JsonNode.Parse(WebDefinition.Text("Records", new EntityDefinition("Note", "Notes", fields), new Dictionary<string, ReferenceTarget>(StringComparer.Ordinal)))!;
        Assert.Null(written["owner"]);
    }

    [Theory]
    [InlineData("person", "OwnerUserId", "ownerUserId")]
    [InlineData("department", "DepartmentId", "departmentId")]
    public async Task An_owned_entity_with_ui_writes_the_owner_block_and_a_list_that_filters_by_its_owner(string rule, string property, string wire)
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--owned", rule, "--ui", "--json"));

        using var definition = JsonDocument.Parse(File.ReadAllText(Definition("Customer")));
        var owner = definition.RootElement.GetProperty("owner");
        Assert.Equal((rule, "ReadAll", "WriteAll"), (owner.GetProperty("rule").GetString(), owner.GetProperty("readAllPermission").GetString(), owner.GetProperty("writeAllPermission").GetString()));
        Assert.Equal(["name"], definition.RootElement.GetProperty("fields").EnumerateArray().Select(static f => f.GetProperty("name").GetString()));

        // The Mine choice of the screens is a server filter: filter[ownerUserId] or filter[departmentId], any of the ids given.
        var api = Path.Combine(_root, "src", "Acme.Billing");
        var all = string.Concat(Directory.EnumerateFiles(api, "*.cs", SearchOption.AllDirectories).Select(File.ReadAllText));
        Assert.Contains($"new ListFilterSpec(\"{wire}\", ListFilterType.Uuid)", all, StringComparison.Ordinal);
        Assert.Contains($"Ids(request, \"{wire}\")", all, StringComparison.Ordinal);
        Assert.Contains($"IReadOnlyCollection<Guid>? {property} = null", all, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ui_without_a_web_project_is_refused_before_anything_runs_with_the_one_line_fix()
    {
        Assert.Equal(2, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--ui"));
        Assert.Contains("eolent web add", _output.ToString(), StringComparison.Ordinal);
        Assert.Empty(_runner.Commands);
        Assert.False(File.Exists(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Domain", "Customer.cs")));
    }

    [Fact]
    public async Task Ui_writes_the_definition_and_runs_eolent_web_screens_at_the_application_s_version()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--delete", "--no-update", "--ui", "--json"));
        Assert.Equal([(OperatingSystem.IsWindows() ? "node.exe" : "node") + " --version", Screens("Customer")], _runner.Commands);
        using var definition = JsonDocument.Parse(File.ReadAllText(Definition("Customer")));
        Assert.Equal("customers", definition.RootElement.GetProperty("apiPath").GetString());
        Assert.False(definition.RootElement.GetProperty("update").GetBoolean());
        Assert.True(definition.RootElement.GetProperty("delete").GetBoolean());

        // The tool's own steps are part of the report, after the step that ran it.
        using var report = JsonDocument.Parse(_output.ToString());
        var steps = report.RootElement.GetProperty("steps").EnumerateArray().Select(static s => s.GetProperty("target").GetString()).ToList();
        Assert.Contains("eolent-web screens (@eolent/web@9.9.9-alpha.1)", steps);
        Assert.Contains("web/src/modules/billing/customer.tsx", steps);
        Assert.Contains(report.RootElement.GetProperty("next").EnumerateArray(), static n => n.GetString()!.StartsWith("eolent web sync", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Soft_delete_changes_the_screens_of_an_entity_that_was_added_with_a_hard_delete()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--delete", "--hard-delete", "--ui", "--json"));
        _runner.Commands.Clear();

        Assert.Equal(0, await RunAsync("entity", "soft-delete", "Billing", "Customer", "--json"));

        var command = $"{Npx} --yes --package @eolent/web@9.9.9-alpha.1 eolent-web soft-delete --definition {Definition("Customer")} --web {Web} --json";
        Assert.Contains(command, _runner.Commands);
        using var definition = JsonDocument.Parse(File.ReadAllText(Definition("Customer")));
        Assert.True(definition.RootElement.GetProperty("softDelete").GetBoolean());
    }

    [Fact]
    public async Task Soft_delete_names_the_migration_also_when_the_screens_could_not_be_changed()
    {
        MakeWebProject();
        SetEolentVersion("9.9.9-alpha.1");
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--delete", "--hard-delete", "--ui", "--json"));
        _output.GetStringBuilder().Clear();
        _runner.WebAnswer = (1, "{ \"ok\": false, \"steps\": [], \"error\": \"the file was edited\" }");

        Assert.NotEqual(0, await RunAsync("entity", "soft-delete", "Billing", "Customer"));

        Assert.Contains("eolent migrations add SoftDeleteCustomer", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Soft_delete_says_that_the_screens_of_an_older_application_are_not_changed()
    {
        MakeWebProject();
        SetEolentVersion("0.2.0-alpha.20");
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--delete", "--hard-delete", "--ui", "--json"));
        _runner.Commands.Clear();
        _output.GetStringBuilder().Clear();

        Assert.Equal(0, await RunAsync("entity", "soft-delete", "Billing", "Customer"));

        Assert.DoesNotContain(_runner.Commands, static c => c.Contains("eolent-web", StringComparison.Ordinal));
        Assert.Contains("still say that a removed record is gone for good", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ui_of_a_soft_deleted_entity_is_refused_for_a_kit_that_would_write_the_hard_delete_screens()
    {
        MakeWebProject();
        SetEolentVersion("0.2.0-alpha.17");

        Assert.Equal(2, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--delete", "--ui"));

        Assert.Contains("gone for good", _output.ToString(), StringComparison.Ordinal);
        Assert.Empty(_runner.Commands);
        Assert.False(File.Exists(Definition("Customer")));
    }

    [Fact]
    public async Task Long_text_is_marked_in_the_definition_and_names_no_row()
    {
        MakeWebProject();

        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "notes:text:required", "--ui", "--json"));

        using var definition = JsonDocument.Parse(File.ReadAllText(Definition("Customer")));
        var notes = definition.RootElement.GetProperty("fields")[0];
        Assert.Equal(("string", 20000, true), (notes.GetProperty("type").GetString(), notes.GetProperty("length").GetInt32(), notes.GetProperty("long").GetBoolean()));
        Assert.Equal("id", definition.RootElement.GetProperty("display").GetString());
    }

    [Theory]
    [InlineData("entity", "add", "Customer", "--module", "Billing")]
    [InlineData("module", "add", "Sales", "--entity", "Customer")]
    public async Task Ui_of_long_text_is_refused_for_a_kit_that_would_list_it(params string[] command)
    {
        MakeWebProject();
        SetEolentVersion("0.2.0-alpha.20");

        Assert.Equal(2, await RunAsync([.. command, "--field", "notes:text", "--ui", "--prefix", "Acme"]));

        Assert.Contains("long text", _output.ToString(), StringComparison.Ordinal);
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task Fields_of_one_group_title_are_a_group_of_the_definition()
    {
        MakeWebProject();

        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--field", "street:string:group=Billing address",
            "--field", "vat:string:group=Tax", "--field", "city:string:group=billing address", "--ui", "--json"));

        var written = JsonNode.Parse(File.ReadAllText(Definition("Customer")))!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            [
              { "name": "billingAddress", "title": { "en": "Billing address" }, "fields": ["street", "city"] },
              { "name": "tax", "title": { "en": "Tax" }, "fields": ["vat"] }
            ]
            """), written["groups"]), written.ToJsonString());
    }

    [Theory]
    [InlineData("street:string:group=")]
    [InlineData("street:string:group=A, B")]
    [InlineData("street:string:server:group=Address")]
    public async Task A_group_that_cannot_work_is_refused(string field)
    {
        Assert.Equal(2, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--field", field));
        Assert.Contains("group", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ui_with_groups_is_refused_for_a_kit_that_would_ignore_them()
    {
        MakeWebProject();
        SetEolentVersion("0.2.0-alpha.20");

        Assert.Equal(2, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "street:string:group=Address", "--ui"));

        Assert.Empty(_runner.Commands);
    }

    private void SetEolentVersion(string version)
        => File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"), $"<Project><PropertyGroup><EolentVersion>{version}</EolentVersion></PropertyGroup></Project>");

    [Fact]
    public async Task Action_add_collection_ui_runs_eolent_web_collection_action_after_the_action_is_written()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--ui"));
        Directory.CreateDirectory(Path.Combine(Web, "src", "modules", "billing"));
        File.WriteAllText(Path.Combine(Web, "src", "modules", "billing", "customer.tsx"), "// the page\n");
        _runner.Commands.Clear();
        Assert.Equal(0, await RunAsync("action", "add", "Billing", "Customer", "refresh-all", "--collection", "--response", "RefreshResult", "--request", "force:bool", "--ui"));
        var web = $"{Npx} --yes --package @eolent/web@9.9.9-alpha.1 eolent-web collection-action --definition {Definition("Customer")} --verb RefreshAll --route refresh-all --body empty --web {Web} --json";
        Assert.Contains(web, _runner.Commands);
        Assert.True(File.Exists(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Api", "CustomerRefreshAllEndpoints.cs")));
    }

    [Theory]
    [InlineData("--ui is for an action on the whole collection", new[] { "--ui" })]
    [InlineData("--ui sends an empty request and force is required", new[] { "--collection", "--response", "R", "--request", "force:bool:required", "--ui" })]
    public async Task Action_add_ui_is_refused_before_anything_is_written_when_it_cannot_work(string problem, string[] extra)
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--ui"));
        Directory.CreateDirectory(Path.Combine(Web, "src", "modules", "billing"));
        File.WriteAllText(Path.Combine(Web, "src", "modules", "billing", "customer.tsx"), "// the page\n");
        _runner.Commands.Clear();
        Assert.Equal(2, await RunAsync(["action", "add", "Billing", "Customer", "sync", .. extra]));
        Assert.Contains(problem, _output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(_runner.Commands, static c => c.Contains("eolent-web", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Api", "CustomerSyncEndpoints.cs")));
    }

    [Fact]
    public async Task Action_add_ui_with_an_old_node_is_refused_before_anything_is_written()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--ui"));
        Directory.CreateDirectory(Path.Combine(Web, "src", "modules", "billing"));
        File.WriteAllText(Path.Combine(Web, "src", "modules", "billing", "customer.tsx"), "// the page\n");
        _runner.NodeVersion = "v20.11.1";
        Assert.Equal(2, await RunAsync("action", "add", "Billing", "Customer", "sync", "--collection", "--response", "SyncResult", "--ui"));
        Assert.Contains("Node.js", _output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Api", "CustomerSyncEndpoints.cs")));
    }

    [Fact]
    public async Task Action_add_collection_ui_needs_the_entity_s_screens()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required"));
        Assert.Equal(2, await RunAsync("action", "add", "Billing", "Customer", "sync", "--collection", "--response", "SyncResult", "--ui"));
        Assert.Contains("has no screens in the web project", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_ui_the_definition_is_written_and_nothing_runs()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required"));
        Assert.Empty(_runner.Commands);
        Assert.True(File.Exists(Definition("Customer")));
    }

    [Fact]
    public async Task A_rerun_for_an_entity_made_before_definitions_writes_its_definition_and_asks_for_a_migration_only_if_there_is_none()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required"));
        Assert.Contains("eolent migrations add AddCustomer", _output.ToString(), StringComparison.Ordinal);
        File.Delete(Definition("Customer"));
        _output.GetStringBuilder().Clear();
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required"));
        Assert.True(File.Exists(Definition("Customer")));
        Assert.Contains("only if Customer has no migration yet", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EOLENT_WEB_PACKAGE_runs_a_packed_web_tool_instead()
    {
        MakeWebProject();
        _environment["EOLENT_WEB_PACKAGE"] = "/tmp/eolent-web-1.0.0.tgz";
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--ui"));
        Assert.Equal(Screens("Customer", "/tmp/eolent-web-1.0.0.tgz"), _runner.Commands[^1]);
    }

    [Theory]
    [InlineData("v20.11.0", "node is v20.11.0")]
    [InlineData("v22.17.1", "node is v22.17.1")]
    [InlineData(null, "node was not found")]
    public async Task An_old_or_missing_node_stops_ui_before_anything_is_written(string? version, string problem)
    {
        MakeWebProject();
        _runner.NodeVersion = version;
        Assert.Equal(1, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--ui"));
        Assert.Contains("Node.js 22.18 or newer", _output.ToString(), StringComparison.Ordinal);
        Assert.Contains(problem, _output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Definition("Customer")));
        Assert.DoesNotContain(_runner.Commands, static c => c.Contains("eolent-web", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("0.2.0-alpha.4", true)]
    [InlineData("0.1.0-alpha.2", true)]
    [InlineData("0.2.0-alpha.5", false)]
    [InlineData("0.2.0-alpha.12", false)]
    [InlineData("0.2.0", false)]
    [InlineData("0.3.0-alpha.1", false)]
    [InlineData("0.1.0-beta.1", true)]
    [InlineData("0.1.0-rc.2", true)]
    [InlineData("0.2.0-beta.1", false)]
    [InlineData("0.2.0-rc.1", false)]
    [InlineData("EOLENT_VERSION", false)]
    public void Only_a_version_before_the_first_with_eolent_web_is_too_old(string version, bool older)
        => Assert.Equal(older, WebTool.IsOlderThanFirstWebVersion(version));

    [Fact]
    public async Task An_application_older_than_eolent_web_is_stopped_before_anything_is_written_unless_a_package_is_named()
    {
        MakeWebProject();
        File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"), "<Project><PropertyGroup><EolentVersion>0.2.0-alpha.4</EolentVersion></PropertyGroup></Project>");
        Assert.Equal(1, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--ui"));
        Assert.Contains("0.2.0-alpha.4 is older than 0.2.0-alpha.5", _output.ToString(), StringComparison.Ordinal);
        Assert.Contains("EOLENT_WEB_PACKAGE", _output.ToString(), StringComparison.Ordinal);
        Assert.Empty(_runner.Commands);
        Assert.False(File.Exists(Definition("Customer")));

        _environment["EOLENT_WEB_PACKAGE"] = "/tmp/eolent-web-0.2.0-alpha.5.tgz";
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--ui"));
        Assert.Equal(Screens("Customer", "/tmp/eolent-web-0.2.0-alpha.5.tgz"), _runner.Commands[^1]);
    }

    [Fact]
    public async Task An_application_whose_version_cannot_be_read_is_stopped_before_anything_is_written()
    {
        MakeWebProject();
        File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"), "<Project><PropertyGroup><EolentVersion></EolentVersion></PropertyGroup></Project>");
        Assert.Equal(1, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--ui"));
        Assert.Contains("Directory.Packages.props names none", _output.ToString(), StringComparison.Ordinal);
        Assert.Empty(_runner.Commands);
        Assert.False(File.Exists(Definition("Customer")));
    }

    [Fact]
    public async Task A_success_report_from_a_process_that_failed_is_a_failure()
    {
        MakeWebProject();
        _runner.WebAnswer = (1, "{\n  \"ok\": true,\n  \"steps\": []\n}\nnpm error code ECONNRESET");
        Assert.Equal(1, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--ui"));
        Assert.Contains("reported success but exited with code 1", _output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("eolent web sync", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_eolent_web_fails_the_command_with_its_error()
    {
        MakeWebProject();
        _runner.WebAnswer = (1, "{\n  \"ok\": false,\n  \"steps\": [],\n  \"error\": \"web/src/modules/billing/customer.tsx exists with other content; not overwritten\"\n}\n");
        Assert.Equal(1, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--ui"));
        Assert.Contains("exists with other content", _output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("eolent web sync", _output.ToString(), StringComparison.Ordinal);

        // An answer that is no report at all (npx could not fetch the package) is said with what it printed.
        _runner.WebAnswer = (1, "npm error 404 Not Found - GET https://registry.npmjs.org/@eolent%2fweb");
        _output.GetStringBuilder().Clear();
        Assert.Equal(1, await RunAsync("entity", "add", "Supplier", "--module", "Billing", "--field", "name:string:required", "--ui"));
        Assert.Contains("eolent-web screens did not answer (exit code 1): npm error 404", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reference_takes_its_target_from_the_target_s_definition()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--plural", "Clients", "--field", "code:string:required:10", "--field", "name:string:required"));
        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Billing", "--field", "number:string:required", "--field", "customerId:guid:ref=Customer", "--ui"));
        using var definition = JsonDocument.Parse(File.ReadAllText(Definition("Order")));
        var target = definition.RootElement.GetProperty("references").GetProperty("customerId");
        Assert.Equal("clients", target.GetProperty("apiPath").GetString());
        Assert.Equal("customerId", target.GetProperty("idParam").GetString());
        Assert.Equal("code", target.GetProperty("display").GetString());
        Assert.Equal("Clients", target.GetProperty("plural").GetString());
        Assert.Equal(2, definition.RootElement.GetProperty("definitionVersion").GetInt32());
    }

    [Fact]
    public async Task An_application_of_a_release_before_version_2_gets_a_definition_of_version_1_and_values_with_ui_are_refused()
    {
        MakeWebProject();
        File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"), "<Project><PropertyGroup><EolentVersion>0.2.0-alpha.6</EolentVersion></PropertyGroup></Project>");
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--field", "state:string:values=Active|Closed"));
        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Billing", "--field", "number:string:required", "--field", "customerId:guid:required:ref=Customer", "--ui"));
        using (var order = JsonDocument.Parse(File.ReadAllText(Definition("Order"))))
        {
            Assert.Equal(1, order.RootElement.GetProperty("definitionVersion").GetInt32());
            Assert.False(order.RootElement.GetProperty("references").GetProperty("customerId").TryGetProperty("plural", out _));
        }

        using (var customer = JsonDocument.Parse(File.ReadAllText(Definition("Customer"))))
        {
            Assert.False(customer.RootElement.GetProperty("fields")[1].TryGetProperty("values", out _));
        }

        Assert.Equal(2, await RunAsync("entity", "add", "Supplier", "--module", "Billing", "--field", "name:string:required", "--field", "state:string:values=Active|Closed", "--ui"));
        Assert.Contains("need 0.2.0-alpha.7 or later", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, WebDefinition.VersionFor("0.2.0-alpha.6"));
        Assert.Equal(2, WebDefinition.VersionFor("0.2.0-alpha.7"));
        Assert.Equal(2, WebDefinition.VersionFor("0.2.0"));
    }

    [Fact]
    public async Task A_lookup_and_a_reference_to_it_say_so_in_their_definitions()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "Priority", "--module", "Billing", "--plural", "Priorities", "--lookup", "--row", "Low"));
        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Billing", "--field", "number:string:required", "--field", "priorityId:guid:required:ref=Priority", "--ui"));
        using var priority = JsonDocument.Parse(File.ReadAllText(Definition("Priority")));
        Assert.True(priority.RootElement.GetProperty("lookup").GetBoolean());
        using var order = JsonDocument.Parse(File.ReadAllText(Definition("Order")));
        Assert.False(order.RootElement.TryGetProperty("lookup", out _));
        Assert.True(order.RootElement.GetProperty("references").GetProperty("priorityId").GetProperty("lookup").GetBoolean());
    }

    [Fact]
    public async Task A_target_s_display_is_its_first_free_text_field_not_a_field_of_fixed_values()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "state:string:required:values=Active|Closed", "--field", "name:string"));
        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Billing", "--field", "number:string:required", "--field", "customerId:guid:required:ref=Customer", "--ui"));
        using var definition = JsonDocument.Parse(File.ReadAllText(Definition("Order")));
        Assert.Equal("name", definition.RootElement.GetProperty("references").GetProperty("customerId").GetProperty("display").GetString());
        Assert.True(definition.RootElement.GetProperty("fields")[1].GetProperty("required").GetBoolean());
    }

    [Fact]
    public async Task A_reference_that_cannot_be_a_picker_is_refused_with_the_fix_and_nothing_is_written()
    {
        MakeWebProject();
        var order = Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Domain", "Order.cs");
        string[] withUi = ["entity", "add", "Order", "--module", "Billing", "--field", "number:string:required", "--field", "customerId:guid:ref=Customer", "--ui"];
        Assert.Equal(2, await RunAsync(withUi));
        Assert.Contains("the module Billing has no entity Customer", _output.ToString(), StringComparison.Ordinal);

        // A target whose list does not search cannot be a picker.
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required"));
        var endpoints = Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Api", "CustomerEndpoints.cs");
        File.WriteAllText(endpoints, File.ReadAllText(endpoints).Replace("Searchable = true", "Searchable = false", StringComparison.Ordinal));
        _output.GetStringBuilder().Clear();
        Assert.Equal(2, await RunAsync(withUi));
        Assert.Contains("the list of Customer does not search", _output.ToString(), StringComparison.Ordinal);

        // A target made before definitions existed has none: the fix is its own entity add again, which writes it and skips its files.
        File.WriteAllText(endpoints, File.ReadAllText(endpoints).Replace("Searchable = false", "Searchable = true", StringComparison.Ordinal));
        File.Delete(Definition("Customer"));
        _output.GetStringBuilder().Clear();
        Assert.Equal(2, await RunAsync(withUi));
        Assert.Contains("Customer has no definition for the web project", _output.ToString(), StringComparison.Ordinal);
        Assert.Contains("eolent entity add Customer --module Billing", _output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(order));
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required"));
        Assert.True(File.Exists(Definition("Customer")));
        Assert.Equal(0, await RunAsync(withUi));
    }

    [Fact]
    public async Task An_entity_cannot_reference_itself()
    {
        MakeWebProject();
        Assert.Equal(2, await RunAsync("entity", "add", "Category", "--module", "Billing", "--field", "name:string:required", "--field", "parentId:guid:ref=Category", "--ui"));
        Assert.Contains("an entity cannot pick from its own list yet", _output.ToString(), StringComparison.Ordinal);
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task Dry_run_plans_the_definition_and_the_screens_and_runs_nothing()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--ui", "--dry-run", "--json"));
        Assert.Empty(_runner.Commands);
        Assert.False(File.Exists(Definition("Customer")));
        using var report = JsonDocument.Parse(_output.ToString());
        var steps = report.RootElement.GetProperty("steps").EnumerateArray().ToList();
        Assert.Contains(steps, s => s.GetProperty("target").GetString() == Definition("Customer"));
        Assert.Contains(steps, static s => s.GetProperty("target").GetString() == "eolent-web screens (@eolent/web@9.9.9-alpha.1)" && s.GetProperty("status").GetString() == "planned");
    }

    [Fact]
    public async Task Import_add_and_web_sync_put_the_button_into_a_screen_that_was_written_before_the_import()
    {
        MakeWebProject();
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--ui", "--no-import", "--json"));
        var screens = Path.Combine(Web, "src", "modules", "billing");
        Directory.CreateDirectory(screens);
        File.WriteAllText(Path.Combine(screens, "customer.tsx"), "// the screen\n");
        var command = $"{Npx} --yes --package @eolent/web@9.9.9-alpha.1 eolent-web import --definition {Definition("Customer")} --web {Web} --json";

        _runner.Commands.Clear();
        Assert.True(await RunAsync("import", "add", "--module", "Billing", "--entity", "Customer") == 0, _output.ToString());
        Assert.Contains(command, _runner.Commands);
        Assert.Contains("eolent web sync", _output.ToString(), StringComparison.Ordinal);

        var host = Path.Combine(_root, "src", "Acme.Host");
        Directory.CreateDirectory(host);
        File.WriteAllText(Path.Combine(host, "Acme.Host.csproj"), "<Project />");
        Directory.CreateDirectory(Path.Combine(Web, "node_modules", "openapi-typescript"));
        _runner.Commands.Clear();
        Assert.True(await RunAsync("web", "sync") == 0, _output.ToString());
        Assert.Contains(command, _runner.Commands);

        // A screen that has the import's file is left alone, also when the person took the button away.
        File.WriteAllText(Path.Combine(screens, "customer.import.tsx"), "// the import\n");
        _runner.Commands.Clear();
        Assert.Equal(0, await RunAsync("web", "sync"));
        Assert.Equal(0, await RunAsync("import", "add", "--module", "Billing", "--entity", "Customer"));
        Assert.DoesNotContain(_runner.Commands, static c => c.Contains("eolent-web import", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Import_add_says_that_an_older_web_tool_cannot_add_the_button()
    {
        MakeWebProject();
        SetEolentVersion("0.2.0-alpha.20");
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--ui", "--no-import", "--json"));
        Directory.CreateDirectory(Path.Combine(Web, "src", "modules", "billing"));
        File.WriteAllText(Path.Combine(Web, "src", "modules", "billing", "customer.tsx"), "// the screen\n");
        _runner.Commands.Clear();

        Assert.True(await RunAsync("import", "add", "--module", "Billing", "--entity", "Customer") == 0, _output.ToString());

        Assert.DoesNotContain(_runner.Commands, static c => c.Contains("eolent-web", StringComparison.Ordinal));
        Assert.Contains("has no Import from Excel button", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_words_eolent_web_could_not_translate_are_a_next_step_of_the_command()
    {
        MakeWebProject();
        _runner.WebAnswer = (0, "{\n  \"ok\": true,\n  \"steps\": [],\n  \"next\": [\"write the words of toTranslate in src/modules/billing/customer.messages.ts\", \"cd web && npm run lint\"]\n}\n");
        Assert.Equal(0, await RunAsync("entity", "add", "Customer", "--module", "Billing", "--field", "name:string:required", "--ui"));
        Assert.Contains("write the words of toTranslate in src/modules/billing/customer.messages.ts", _output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("npm run lint", _output.ToString(), StringComparison.Ordinal);
    }

    private sealed class Recorder : IProcessRunner
    {
        public List<string> Commands { get; } = [];

        /// <summary>What <c>node --version</c> answers; null is a machine without Node.</summary>
        public string? NodeVersion { get; set; } = "v22.18.0";

        /// <summary>What <c>npx</c> answers: <c>@eolent/web</c>'s JSON report.</summary>
        public (int ExitCode, string Output) WebAnswer { get; set; } =
            (0, "{\n  \"ok\": true,\n  \"steps\": [\n    { \"action\": \"edit\", \"target\": \"web/src/modules/billing/customer.tsx\", \"status\": \"done\" }\n  ]\n}\n");

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory)
        {
            Commands.Add(file + " " + string.Join(' ', arguments));
            if (file.StartsWith("node", StringComparison.Ordinal))
            {
                return Task.FromResult(NodeVersion is null ? (127, "No such file or directory") : (0, NodeVersion + "\n"));
            }

            return Task.FromResult(file.StartsWith("npx", StringComparison.Ordinal) ? WebAnswer : (0, string.Empty));
        }

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string> environment)
            => RunAsync(file, arguments, workingDirectory);
    }
}
