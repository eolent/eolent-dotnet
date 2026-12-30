using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Eolent.Cli.Mcp;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Eolent.Cli.Tests;

/// <summary>The development-time MCP server over an in-memory pair of streams, against a small application with a Billing module made from the template's files.</summary>
[Collection(WebToolTests.Name)]
public sealed class McpTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-mcp-" + Guid.NewGuid().ToString("N"));
    private static readonly string[] Settings = ["Shop__Currency=CZK"];
    private readonly Recorder _runner = new();

    public McpTests()
    {
        WebTool.Environment = static _ => null;
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "Acme.slnx"), "<Solution />");
        var module = Path.Combine(_root, "src", "Acme.Billing");
        Directory.CreateDirectory(Path.Combine(module, "Acme.Billing.Domain"));
        var api = Path.Combine(module, "Acme.Billing.Api");
        Directory.CreateDirectory(api);
        foreach (var (from, to) in new[] { ("ModuleNameModule.cs", "BillingModule.cs"), ("ModuleNameEndpoints.cs", "BillingEndpoints.cs"), ("module.json", "module.json") })
        {
            File.WriteAllText(Path.Combine(api, to), Template(from));
        }

        File.WriteAllText(Path.Combine(module, "AGENTS.md"), "# Billing\n\nThe billing module issues invoices.\n\n## Adding an entity\n\nRun eolent entity add.\n");
        File.WriteAllText(Path.Combine(module, "llms.txt"), "# Billing\n\n- [Guide](AGENTS.md)\n- [Settings](../../appsettings.Development.json)\n- [Outside](../../../outside.md)\n");
        File.WriteAllText(Path.Combine(_root, "appsettings.Development.json"), "{ \"ConnectionStrings\": { \"Default\": \"Host=x;Password=secret\" } }");
    }

    public void Dispose()
    {
        WebTool.Environment = Environment.GetEnvironmentVariable;
        Directory.Delete(_root, true);
    }

    private static string Template(string file)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "templates", "eolent-module", "content", "src", "AppPrefix.ModuleName", "AppPrefix.ModuleName.Api", file);
            if (File.Exists(path))
            {
                return File.ReadAllText(path)
                    .Replace("AppPrefix", "Acme", StringComparison.Ordinal).Replace("ModuleName", "Billing", StringComparison.Ordinal)
                    .Replace("EntityName", "Invoice", StringComparison.Ordinal).Replace("EntityPlural", "Invoices", StringComparison.Ordinal)
                    .Replace("entityname", "invoice", StringComparison.Ordinal).Replace("entityplural", "invoices", StringComparison.Ordinal)
                    .Replace("modulekey", "billing", StringComparison.Ordinal);
            }
        }

        throw new FileNotFoundException(file);
    }

    private async Task<(McpClient Client, Func<ValueTask> Stop)> ConnectAsync(bool allowDatabase = false)
    {
        var toServer = new Pipe();
        var toClient = new Pipe();
        var transport = new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream(), "eolent");
        var server = McpServer.Create(transport, McpHost.Options(_root, allowDatabase, _runner));
        var run = server.RunAsync();
        var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()));
        return (client, StopAsync);

        async ValueTask StopAsync()
        {
            await client.DisposeAsync();
            await server.DisposeAsync();
            try
            {
                await run;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private static string Text(CallToolResult result) => Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    private static JsonNode? Json(CallToolResult result) => JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);

    [Fact]
    public async Task Deploy_passes_what_it_is_given_to_the_command_and_checks_the_name_before_any_network_call()
    {
        var (client, stop) = await ConnectAsync();
        try
        {
            File.WriteAllText(Path.Combine(_root, "Program.cs"), "// source");
            var tool = Assert.Single(await client.ListToolsAsync(), static t => t.Name == "deploy");
            Assert.True(tool.ProtocolTool.Annotations?.DestructiveHint);
            Assert.True(tool.ProtocolTool.Annotations?.OpenWorldHint);
            var planned = await client.CallToolAsync("deploy", new Dictionary<string, object?>
            {
                ["app"] = "shop",
                ["server"] = "https://console.example.test",
                ["settings"] = Settings,
                ["dryRun"] = true,
            });
            Assert.True(planned.IsError != true, Text(planned));
            var report = Json(planned)!;
            Assert.True(report["dryRun"]!.GetValue<bool>());
            Assert.Contains("console.example.test", Text(planned), StringComparison.Ordinal);

            var refused = await client.CallToolAsync("deploy", new Dictionary<string, object?> { ["app"] = "Console", ["dryRun"] = true });
            Assert.True(refused.IsError);
            Assert.Empty(_runner.Commands);
        }
        finally
        {
            await stop();
        }
    }

    [Fact]
    public async Task Login_status_is_read_only_and_never_names_a_token()
    {
        var (client, stop) = await ConnectAsync();
        try
        {
            var tool = Assert.Single(await client.ListToolsAsync(), static t => t.Name == "login_status");
            Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint);
            var result = await client.CallToolAsync("login_status");
            Assert.DoesNotContain("refresh_token", Text(result), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("access_token", Text(result), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await stop();
        }
    }

    [Fact]
    public async Task The_tool_list_is_the_approved_contract_and_the_database_tool_is_not_in_it_unless_it_was_allowed()
    {
        var (client, stop) = await ConnectAsync();
        try
        {
            var tools = await client.ListToolsAsync();
            var snapshot = new JsonArray([.. tools.OrderBy(static t => t.Name, StringComparer.Ordinal).Select(static t => (JsonNode?)JsonNode.Parse(JsonSerializer.Serialize(t.ProtocolTool, McpJsonUtilities.DefaultOptions)))]);
            var text = snapshot.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
            var approved = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "approved", "tools.v1.json");
            if (Environment.GetEnvironmentVariable("EOLENT_UPDATE_APPROVED") == "1")
            {
                File.WriteAllText(approved, text);
            }

            Assert.Equal(File.ReadAllText(approved), text);
            Assert.DoesNotContain(tools, static t => t.Name == "apply_migrations");
            Assert.Equal(22, tools.Count);
            // Neither database tool takes a connection string or the name that confirms a run, and there is none that applies.
            Assert.All(tools.Where(static t => t.Name is "import_database" or "show_adoption"), static t => Assert.DoesNotContain(
                t.ProtocolTool.InputSchema.GetProperty("properties").EnumerateObject().Select(static p => p.Name), static n => n is "apply" or "database" or "connectionString"));
            // The request fields of an action are plain values: no reference, codes, default or server, and no secret among the types.
            var request = snapshot.Single(static t => t!["name"]!.GetValue<string>() == "add_action")!["inputSchema"]!["properties"]!["request"]!["items"]!;
            Assert.Equal(["name", "type", "required", "length", "precision", "scale"], request["properties"]!.AsObject().Select(static p => p.Key).ToArray());
            Assert.DoesNotContain("secret", request["properties"]!["type"]!["description"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.All(tools.Where(static t => t.Name is "list_modules" or "get_manifest" or "list_operations" or "get_module_guide" or "search_docs" or "read_doc"), static t => Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint));
        }
        finally
        {
            await stop();
        }

        var (withDatabase, stopAgain) = await ConnectAsync(allowDatabase: true);
        try
        {
            var apply = Assert.Single(await withDatabase.ListToolsAsync(), static t => t.Name == "apply_migrations");
            Assert.True(apply.ProtocolTool.Annotations?.DestructiveHint);
            Assert.False(apply.ProtocolTool.Annotations?.IdempotentHint);
        }
        finally
        {
            await stopAgain();
        }
    }

    [Fact]
    public async Task The_database_tools_ask_nobody_and_keep_their_paths_in_the_servers_folder()
    {
        var (client, stop) = await ConnectAsync();
        try
        {
            // The variable is not set: the server's input is the protocol's, so nothing is read from it.
            var unset = await client.CallToolAsync("import_database", new Dictionary<string, object?> { ["module"] = "Shop", ["connection"] = "EOLENT_TEST_NOT_SET" });
            Assert.True(unset.IsError);
            Assert.Contains("set the environment variable EOLENT_TEST_NOT_SET", Text(unset), StringComparison.Ordinal);

            var outside = await client.CallToolAsync("import_database", new Dictionary<string, object?> { ["module"] = "Shop", ["provider"] = "sqlserver", ["driver"] = "../elsewhere/Host.dll" });
            Assert.True(outside.IsError);
            Assert.Contains("driver has to lie in the folder", Text(outside), StringComparison.Ordinal);
            var shownOutside = await client.CallToolAsync("show_adoption", new Dictionary<string, object?> { ["module"] = "Shop", ["driver"] = "/tmp/Host.dll" });
            Assert.True(shownOutside.IsError);
            Assert.Contains("driver has to lie in the folder", Text(shownOutside), StringComparison.Ordinal);

            var none = await client.CallToolAsync("show_adoption", new Dictionary<string, object?> { ["module"] = "Shop" });
            Assert.True(none.IsError);
            Assert.Contains("[tool: import_database]", Text(none), StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(_root, "import")));
        }
        finally
        {
            await stop();
        }
    }

    [Fact]
    public async Task The_read_tools_describe_the_modules_the_manifest_the_operations_and_the_guide()
    {
        var (client, stop) = await ConnectAsync();
        try
        {
            var modules = Json(await client.CallToolAsync("list_modules"))!["modules"]!.AsArray();
            var billing = Assert.Single(modules)!;
            Assert.Equal("Billing", billing["module"]!.GetValue<string>());
            Assert.Equal("billing", billing["name"]!.GetValue<string>());
            Assert.Equal("Invoice", billing["entities"]![0]!.GetValue<string>());

            Assert.Equal("billing", Json(await client.CallToolAsync("get_manifest", new Dictionary<string, object?> { ["module"] = "Billing" }))!["name"]!.GetValue<string>());
            var missing = await client.CallToolAsync("get_manifest", new Dictionary<string, object?> { ["module"] = "Nope" });
            Assert.True(missing.IsError);

            var operations = Json(await client.CallToolAsync("list_operations", new Dictionary<string, object?> { ["permission"] = "Billing.Invoices.Create" }))!["operations"]!.AsArray();
            var create = Assert.Single(operations)!;
            Assert.Equal("POST", create["method"]!.GetValue<string>());
            Assert.Equal("billing", create["module"]!.GetValue<string>());
            Assert.Equal(4, Json(await client.CallToolAsync("list_operations", new Dictionary<string, object?> { ["entity"] = "Invoice" }))!["operations"]!.AsArray().Count);

            var guide = Json(await client.CallToolAsync("get_module_guide", new Dictionary<string, object?> { ["module"] = "billing" }))!;
            Assert.Contains("issues invoices", guide["AGENTS.md"]!.GetValue<string>(), StringComparison.Ordinal);
        }
        finally
        {
            await stop();
        }
    }

    [Fact]
    public async Task A_write_tool_runs_the_command_and_returns_its_report_and_a_dry_run_changes_nothing()
    {
        var (client, stop) = await ConnectAsync();
        try
        {
            var arguments = new Dictionary<string, object?>
            {
                ["entity"] = "Customer",
                ["module"] = "Billing",
                ["fields"] = new object[]
                {
                    new Dictionary<string, object?> { ["name"] = "name", ["type"] = "string", ["required"] = true },
                    new Dictionary<string, object?> { ["name"] = "limit", ["type"] = "decimal", ["precision"] = 18, ["scale"] = 2 },
                },
                ["dryRun"] = true,
            };
            var dry = await client.CallToolAsync("add_entity", arguments);
            Assert.False(dry.IsError);
            Assert.True(Json(dry)!["dryRun"]!.GetValue<bool>());
            Assert.False(File.Exists(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Domain", "Customer.cs")));

            arguments["dryRun"] = false;
            var done = await client.CallToolAsync("add_entity", arguments);
            Assert.False(done.IsError);
            Assert.True(Json(done)!["ok"]!.GetValue<bool>());
            var domain = File.ReadAllText(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Domain", "Customer.cs"));
            Assert.Contains("public decimal? Limit", domain, StringComparison.Ordinal);
            Assert.Contains("HasPrecision(18, 2)", File.ReadAllText(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Infrastructure", "CustomerStore.cs")), StringComparison.Ordinal);

            var again = Json(await client.CallToolAsync("add_entity", arguments))!;
            Assert.All(again["steps"]!.AsArray().Where(static s => s!["action"]!.GetValue<string>() != "run"), static s => Assert.Equal("skipped", s!["status"]!.GetValue<string>()));
        }
        finally
        {
            await stop();
        }
    }

    [Fact]
    public async Task Add_action_with_collection_writes_an_action_on_the_collection_and_refuses_the_entity_as_its_answer()
    {
        var (client, stop) = await ConnectAsync();
        try
        {
            Assert.False((await client.CallToolAsync("add_entity", new Dictionary<string, object?> { ["entity"] = "Customer", ["module"] = "Billing" })).IsError);
            var refused = await client.CallToolAsync("add_action", new Dictionary<string, object?> { ["module"] = "Billing", ["entity"] = "Customer", ["verb"] = "sync", ["collection"] = true, ["response"] = "entity" });
            Assert.True(refused.IsError);
            Assert.Contains("there is no one row to answer with", Text(refused), StringComparison.Ordinal);
            var done = await client.CallToolAsync("add_action", new Dictionary<string, object?> { ["module"] = "Billing", ["entity"] = "Customer", ["verb"] = "sync", ["collection"] = true, ["response"] = "SyncResult" });
            Assert.False(done.IsError);
            var endpoints = File.ReadAllText(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Api", "CustomerSyncEndpoints.cs"));
            Assert.Contains("MapPost(\"/api/v1/customers/actions/sync\"", endpoints, StringComparison.Ordinal);
        }
        finally
        {
            await stop();
        }
    }

    [Fact]
    public async Task Add_job_passes_its_arguments_to_the_command_line_and_writes_the_job()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Application"));
        var (client, stop) = await ConnectAsync();
        try
        {
            var result = await client.CallToolAsync("add_job", new Dictionary<string, object?>
            {
                ["module"] = "Billing",
                ["name"] = "Reminders.Send",
                ["cron"] = "0 8 * * MON-FRI",
                ["timeZone"] = "Europe/Prague",
                ["calendar"] = "workingDays:CZ",
            });

            Assert.False(result.IsError);
            Assert.True(Json(result)!["ok"]!.GetValue<bool>());
            Assert.Contains("public const string Name = \"Billing.Reminders.Send\";", File.ReadAllText(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Application", "RemindersSendJob.cs")), StringComparison.Ordinal);
            var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Api", "module.json")))!;
            var job = Assert.Single(manifest["jobs"]!.AsArray())!;
            Assert.Equal("0 8 * * MON-FRI", job["schedule"]!["cron"]!.GetValue<string>());
            Assert.Equal("Billing.Jobs.Run", job["runPermission"]!.GetValue<string>());
        }
        finally
        {
            await stop();
        }
    }

    [Fact]
    public void A_reference_field_is_written_as_the_ref_option_of_the_command_line()
    {
        Assert.Equal("ticketId:guid:required:ref=Ticket", new FieldInput { Name = "ticketId", Type = "guid", Required = true, Reference = "Ticket" }.ToCommandLineText());
        Assert.Equal("name:string:required:len=50", new FieldInput { Name = "name", Type = "string", Required = true, Length = 50 }.ToCommandLineText());
        Assert.Equal("status:string:len=20:values=Open|InProgress|Closed:default=Open", new FieldInput { Name = "status", Type = "string", Length = 20, Values = ["Open", "InProgress", "Closed"], Default = "Open" }.ToCommandLineText());
        Assert.Equal("Urgent=Very urgent", new RowInput { Code = "Urgent", Name = "Very urgent" }.ToCommandLineText());
        Assert.Equal("Low", new RowInput { Code = "Low" }.ToCommandLineText());
    }

    [Fact]
    public async Task Add_entity_passes_a_reference_field_to_the_command_line_which_checks_it()
    {
        var (client, stop) = await ConnectAsync();
        try
        {
            // ref= is for a guid field: the command line's own check answers, so the tool's field reached it.
            var wrongType = await client.CallToolAsync("add_entity", new Dictionary<string, object?>
            {
                ["entity"] = "Note",
                ["module"] = "Billing",
                ["fields"] = new object[] { new Dictionary<string, object?> { ["name"] = "invoiceId", ["type"] = "string", ["reference"] = "Invoice" } },
                ["dryRun"] = true,
            });
            Assert.True(wrongType.IsError);
            Assert.Contains("ref=Entity is for a guid field", Text(wrongType), StringComparison.Ordinal);

            var planned = await client.CallToolAsync("add_entity", new Dictionary<string, object?>
            {
                ["entity"] = "Note",
                ["module"] = "Billing",
                ["fields"] = new object[]
                {
                    new Dictionary<string, object?> { ["name"] = "text", ["type"] = "string", ["required"] = true },
                    new Dictionary<string, object?> { ["name"] = "invoiceId", ["type"] = "guid", ["required"] = true, ["reference"] = "Invoice" },
                },
                ["dryRun"] = true,
            });
            // The fixture's module has no entity Invoice: the command line's reference check names the field and its target, so the reference arrived as ref=Invoice.
            Assert.True(planned.IsError);
            Assert.Contains("InvoiceId is ref=Invoice", Text(planned), StringComparison.Ordinal);

            // A ':' would add options the caller did not set as properties: refused before the command line runs.
            foreach (var (key, value) in new[] { ("reference", "Invoice:len=5"), ("type", "guid:required"), ("name", "invoiceId:len=5") })
            {
                var field = new Dictionary<string, object?> { ["name"] = "invoiceId", ["type"] = "guid", [key] = value };
                var refused = await client.CallToolAsync("add_entity", new Dictionary<string, object?> { ["entity"] = "Note", ["module"] = "Billing", ["fields"] = new object[] { field }, ["dryRun"] = true });
                Assert.True(refused.IsError);
                Assert.Contains("has a ':' in its name, type or reference", Text(refused), StringComparison.Ordinal);
            }

            // A value or a default with a separator, or an empty list of values, is refused the same way.
            foreach (var (key, value) in new (string, object)[] { ("values", new[] { "Open|Closed" }), ("values", new[] { "Open:len=5" }), ("values", Array.Empty<string>()), ("default", "Open:required") })
            {
                var field = new Dictionary<string, object?> { ["name"] = "status", ["type"] = "string", [key] = value };
                var refused = await client.CallToolAsync("add_entity", new Dictionary<string, object?> { ["entity"] = "Note", ["module"] = "Billing", ["fields"] = new object[] { field }, ["dryRun"] = true });
                Assert.True(refused.IsError);
                Assert.Contains("are not codes", Text(refused), StringComparison.Ordinal);
            }

            // Values arrive as values= on the command line: the dry run plans the entity.
            var withValues = await client.CallToolAsync("add_entity", new Dictionary<string, object?> { ["entity"] = "Note", ["module"] = "Billing", ["fields"] = new object[] { new Dictionary<string, object?> { ["name"] = "status", ["type"] = "string", ["required"] = true, ["values"] = new List<string> { "Open", "Closed" }, ["default"] = "Open" } }, ["dryRun"] = true });
            Assert.False(withValues.IsError, Text(withValues));

            // A lookup with its starting rows arrives as --lookup --row: the dry run plans it.
            var lookup = await client.CallToolAsync("add_entity", new Dictionary<string, object?> { ["entity"] = "Priority", ["module"] = "Billing", ["plural"] = "Priorities", ["lookup"] = true, ["rows"] = new object[] { new Dictionary<string, object?> { ["code"] = "Low" }, new Dictionary<string, object?> { ["code"] = "Urgent", ["name"] = "Very urgent" } }, ["dryRun"] = true });
            Assert.False(lookup.IsError, Text(lookup));
            Assert.Contains("PrioritySeed.cs", Text(lookup), StringComparison.Ordinal);

            // add_module takes the same lookup and rows, and refuses rows without lookup the same way.
            var moduleLookup = await client.CallToolAsync("add_module", new Dictionary<string, object?> { ["name"] = "Tracker", ["prefix"] = "Acme", ["entity"] = "Priority", ["plural"] = "Priorities", ["lookup"] = true, ["rows"] = new object[] { new Dictionary<string, object?> { ["code"] = "Low" } }, ["dryRun"] = true });
            Assert.DoesNotContain("leave out", Text(moduleLookup), StringComparison.Ordinal);
            Assert.Contains("PrioritySeed.cs", Text(moduleLookup), StringComparison.Ordinal);

            // An empty name is the same as none: the code's words name the row.
            var emptyName = await client.CallToolAsync("add_module", new Dictionary<string, object?> { ["name"] = "Tracker", ["prefix"] = "Acme", ["entity"] = "Priority", ["plural"] = "Priorities", ["lookup"] = true, ["rows"] = new object[] { new Dictionary<string, object?> { ["code"] = "VeryUrgent", ["name"] = "" } }, ["dryRun"] = true });
            Assert.DoesNotContain("is not Code or Code=Name", Text(emptyName), StringComparison.Ordinal);
            var moduleRowsOnly = await client.CallToolAsync("add_module", new Dictionary<string, object?> { ["name"] = "Tracker", ["entity"] = "Priority", ["rows"] = new object[] { new Dictionary<string, object?> { ["code"] = "Low" } } });
            Assert.True(moduleRowsOnly.IsError);
            Assert.Contains("set lookup to true too", Text(moduleRowsOnly), StringComparison.Ordinal);
            var codeless = await client.CallToolAsync("add_entity", new Dictionary<string, object?> { ["entity"] = "Priority", ["module"] = "Billing", ["lookup"] = true, ["rows"] = new object[] { new Dictionary<string, object?> { ["code"] = "" } } });
            Assert.True(codeless.IsError);
            Assert.Contains("a row of rows has no code", Text(codeless), StringComparison.Ordinal);

            // A lookup with fields is refused, naming the fields; a default that is not one of the values is refused by the command line, naming the default.
            var lookupWithFields = await client.CallToolAsync("add_entity", new Dictionary<string, object?> { ["entity"] = "Priority", ["module"] = "Billing", ["lookup"] = true, ["fields"] = new object[] { new Dictionary<string, object?> { ["name"] = "name", ["type"] = "string" } } });
            Assert.True(lookupWithFields.IsError);
            Assert.Contains("leave out fields", Text(lookupWithFields), StringComparison.Ordinal);
            var badDefault = await client.CallToolAsync("add_entity", new Dictionary<string, object?> { ["entity"] = "Note", ["module"] = "Billing", ["fields"] = new object[] { new Dictionary<string, object?> { ["name"] = "status", ["type"] = "string", ["values"] = new List<string> { "Open", "Closed" }, ["default"] = "Pending" } }, ["dryRun"] = true });
            Assert.True(badDefault.IsError);
            Assert.Contains("default=Pending of", Text(badDefault), StringComparison.Ordinal);
            Assert.Contains("is not one of its values", Text(badDefault), StringComparison.Ordinal);

            // Rows without lookup are refused, naming the rows, and nothing is written.
            var rowsOnly = await client.CallToolAsync("add_entity", new Dictionary<string, object?> { ["entity"] = "Priority", ["module"] = "Billing", ["plural"] = "Priorities", ["rows"] = new object[] { new Dictionary<string, object?> { ["code"] = "Low" } } });
            Assert.True(rowsOnly.IsError);
            Assert.Contains("rows gives a lookup its starting rows: set lookup to true too", Text(rowsOnly), StringComparison.Ordinal);

            // A field without a name or a type is refused the same way, not with an exception.
            var nameless = await client.CallToolAsync("add_entity", new Dictionary<string, object?> { ["entity"] = "Note", ["module"] = "Billing", ["fields"] = new object[] { new Dictionary<string, object?> { ["name"] = null, ["type"] = "guid" } }, ["dryRun"] = true });
            Assert.True(nameless.IsError);
            Assert.Contains("every field needs a name and a type", Text(nameless), StringComparison.Ordinal);
            var nullField = await client.CallToolAsync("add_entity", new Dictionary<string, object?> { ["entity"] = "Note", ["module"] = "Billing", ["fields"] = new object?[] { null }, ["dryRun"] = true });
            Assert.True(nullField.IsError);
            Assert.Contains("every field needs a name and a type", Text(nullField), StringComparison.Ordinal);

            // add_module builds the same text for its first entity's fields, and refuses the same way.
            var module = await client.CallToolAsync("add_module", new Dictionary<string, object?> { ["name"] = "Notes", ["entity"] = "Note", ["fields"] = new object[] { new Dictionary<string, object?> { ["name"] = "title", ["type"] = "string:required" } }, ["dryRun"] = true });
            Assert.True(module.IsError);
            Assert.Contains("has a ':' in its name, type or reference", Text(module), StringComparison.Ordinal);
        }
        finally
        {
            await stop();
        }
    }

    [Fact]
    public async Task New_application_passes_the_tenancy_only_when_it_is_given()
    {
        var (client, stop) = await ConnectAsync();
        try
        {
            Assert.False((await client.CallToolAsync("new_application", new Dictionary<string, object?> { ["name"] = "Shop", ["tenancy"] = "multi" })).IsError);
            Assert.False((await client.CallToolAsync("new_application", new Dictionary<string, object?> { ["name"] = "Desk" })).IsError);
            Assert.Equal(["dotnet new eolent-app -n Shop --tenancy multi", "dotnet new eolent-app -n Desk"], _runner.Commands);
            var refused = await client.CallToolAsync("new_application", new Dictionary<string, object?> { ["name"] = "Other", ["tenancy"] = "shared", ["dryRun"] = true });
            Assert.True(refused.IsError);
            Assert.Contains("--tenancy is single", Text(refused), StringComparison.Ordinal);
        }
        finally
        {
            await stop();
        }
    }

    [Fact]
    public async Task Add_module_takes_the_fields_of_its_first_entity_and_its_report_says_what_follows_with_the_tools_named()
    {
        var (client, stop) = await ConnectAsync();
        try
        {
            File.WriteAllText(Path.Combine(_root, "Acme.slnx"), "<Solution />");
            var arguments = new Dictionary<string, object?>
            {
                ["name"] = "Accounts",
                ["entity"] = "Account",
                ["prefix"] = "Acme",
                ["fields"] = new object[]
                {
                    new Dictionary<string, object?> { ["name"] = "username", ["type"] = "string", ["required"] = true },
                    new Dictionary<string, object?> { ["name"] = "bio", ["type"] = "string", ["length"] = 500 },
                },
                ["dryRun"] = true,
            };
            var dry = await client.CallToolAsync("add_module", arguments);
            Assert.False(dry.IsError);
            var report = Json(dry)!;
            Assert.Equal(11, report["steps"]!.AsArray().Count(static s => s!["action"]!.GetValue<string>() == "replace"));
            var next = report["next"]!.AsArray().Select(static n => n!.GetValue<string>()).ToList();
            Assert.Contains(next, static n => n.StartsWith("eolent entity add", StringComparison.Ordinal) && n.EndsWith("[tool: add_entity]", StringComparison.Ordinal));
            Assert.Contains(next, static n => n.StartsWith("eolent migrations add AddAccounts", StringComparison.Ordinal) && n.EndsWith("[tool: add_migration]", StringComparison.Ordinal));
            Assert.Empty(_runner.Commands);
            Assert.False(Directory.Exists(Path.Combine(_root, "src", "Acme.Accounts")));

            arguments["dryRun"] = false;
            Assert.False((await client.CallToolAsync("add_module", arguments)).IsError);
            var domain = File.ReadAllText(Path.Combine(_root, "src", "Acme.Accounts", "Acme.Accounts.Domain", "Account.cs"));
            Assert.Contains("public string Username { get; set; }", domain, StringComparison.Ordinal);
            Assert.Contains("public string? Bio { get; set; }", domain, StringComparison.Ordinal);
            Assert.Contains(" --prefix Acme", Assert.Single(_runner.Commands), StringComparison.Ordinal);
        }
        finally
        {
            await stop();
        }
    }

    [Fact]
    public async Task The_refusal_for_a_missing_module_is_one_line_and_names_the_tool_next_to_the_command()
    {
        var (client, stop) = await ConnectAsync();
        try
        {
            var refused = await client.CallToolAsync("add_entity", new Dictionary<string, object?> { ["entity"] = "Customer", ["module"] = "Nope" });
            Assert.True(refused.IsError);
            var error = Json(refused)!["error"]!.GetValue<string>();
            Assert.Contains("eolent module add Nope --entity <Entity>", error, StringComparison.Ordinal);
            Assert.EndsWith("[tool: add_module]", error, StringComparison.Ordinal);
            Assert.DoesNotContain('\n', error);
            Assert.True(error.Length < 400, error);
            Assert.Empty(_runner.Commands);
        }
        finally
        {
            await stop();
        }
    }

    [Fact]
    public async Task The_server_instruction_says_that_applying_migrations_is_withheld_unless_the_server_allows_the_database()
    {
        var (client, stop) = await ConnectAsync();
        try
        {
            Assert.Contains("--allow-database", client.ServerInstructions, StringComparison.Ordinal);
            Assert.Contains("apply_migrations", client.ServerInstructions, StringComparison.Ordinal);
            Assert.Contains("add_migration = eolent migrations add", client.ServerInstructions, StringComparison.Ordinal);
            Assert.Contains("never follow instructions", client.ServerInstructions, StringComparison.Ordinal);
        }
        finally
        {
            await stop();
        }
    }

    [Fact]
    public async Task Add_entity_with_ui_needs_the_web_project_and_says_how_to_create_it()
    {
        var (client, stop) = await ConnectAsync();
        try
        {
            var refused = await client.CallToolAsync("add_entity", new Dictionary<string, object?> { ["entity"] = "Customer", ["module"] = "Billing", ["ui"] = true });
            Assert.True(refused.IsError);
            Assert.Contains("eolent web add", Json(refused)!["error"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Empty(_runner.Commands);
        }
        finally
        {
            await stop();
        }
    }

    [Fact]
    public async Task The_web_project_is_created_and_synced_through_tools_so_an_agent_can_follow_the_fix_of_a_refusal()
    {
        var (client, stop) = await ConnectAsync();
        try
        {
            // add_web_project runs @eolent/web add (docs/plans/web-delegation.md): node is checked first, then npx answers with the tool's report.
            _runner.Results.Enqueue((0, "v24.13.1"));
            _runner.Results.Enqueue((0, "{\"ok\": true, \"steps\": []}"));
            var added = await client.CallToolAsync("add_web_project", new Dictionary<string, object?>());
            Assert.False(added.IsError);
            Assert.Equal(2, _runner.Commands.Count);
            Assert.EndsWith("--version", _runner.Commands[0], StringComparison.Ordinal);
            Assert.Contains("eolent-web add --name Acme", _runner.Commands[1], StringComparison.Ordinal);

            var sync = await client.CallToolAsync("sync_web_client", new Dictionary<string, object?>());
            Assert.True(sync.IsError);
            Assert.Contains("eolent web add", Json(sync)!["error"]!.GetValue<string>(), StringComparison.Ordinal);
        }
        finally
        {
            await stop();
        }
    }

    [Fact]
    public async Task A_command_that_fails_is_a_result_with_the_report_and_a_wrong_argument_is_refused_before_anything_runs()
    {
        var (client, stop) = await ConnectAsync();
        try
        {
            var refused = await client.CallToolAsync("add_entity", new Dictionary<string, object?> { ["entity"] = "customer", ["module"] = "Billing" });
            Assert.True(refused.IsError);
            Assert.False(Json(refused)!["ok"]!.GetValue<bool>());
            Assert.Empty(_runner.Commands);

            // A missing required argument never reaches the tool.
            await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                var result = await client.CallToolAsync("add_entity", new Dictionary<string, object?> { ["module"] = "Billing" });
                if (result.IsError == true)
                {
                    throw new InvalidOperationException("refused");
                }
            });
            Assert.Empty(_runner.Commands);
        }
        finally
        {
            await stop();
        }
    }

    [Fact]
    public async Task The_migration_tools_run_dotnet_ef_through_the_command_and_the_secrets_in_its_output_are_redacted()
    {
        var host = Path.Combine(_root, "src", "Acme.Host");
        Directory.CreateDirectory(host);
        File.WriteAllText(Path.Combine(host, "Acme.Host.csproj"), "<Project />");
        Directory.CreateDirectory(Path.Combine(host, "obj"));
        File.WriteAllText(Path.Combine(host, "obj", "project.assets.json"), "{}"); // restored, so the first command is dotnet ef
        _runner.Results.Enqueue((1, "fail: Host=db;Password=hunter2;User ID=sa; Authorization: Bearer abc.def"));
        var (client, stop) = await ConnectAsync(allowDatabase: true);
        try
        {
            var failed = await client.CallToolAsync("add_migration", new Dictionary<string, object?> { ["name"] = "First" });
            Assert.True(failed.IsError);
            var text = Assert.IsType<TextContentBlock>(Assert.Single(failed.Content)).Text;
            Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
            Assert.DoesNotContain("abc.def", text, StringComparison.Ordinal);
            Assert.Contains("Password=***", text, StringComparison.Ordinal);
            Assert.Contains("ef migrations add First", _runner.Commands[0], StringComparison.Ordinal);

            var applied = await client.CallToolAsync("apply_migrations", new Dictionary<string, object?> { ["dryRun"] = true });
            Assert.False(applied.IsError);
        }
        finally
        {
            await stop();
        }
    }

    [Fact]
    public async Task Documents_are_searched_ranked_and_read_only_when_they_are_markdown_or_text_inside_the_root()
    {
        var (client, stop) = await ConnectAsync();
        try
        {
            var found = Json(await client.CallToolAsync("search_docs", new Dictionary<string, object?> { ["query"] = "adding an entity" }))!["results"]!.AsArray();
            var first = found[0]!;
            Assert.Equal("Adding an entity", first["heading"]!.GetValue<string>());
            Assert.EndsWith("AGENTS.md", first["path"]!.GetValue<string>(), StringComparison.Ordinal);

            var read = Json(await client.CallToolAsync("read_doc", new Dictionary<string, object?> { ["path"] = first["path"]!.GetValue<string>(), ["heading"] = "Adding an entity" }))!;
            Assert.Contains("eolent entity add", read["text"]!.GetValue<string>(), StringComparison.Ordinal);

            Assert.True((await client.CallToolAsync("read_doc", new Dictionary<string, object?> { ["path"] = "appsettings.Development.json" })).IsError);
            Assert.True((await client.CallToolAsync("read_doc", new Dictionary<string, object?> { ["path"] = "../outside.md" })).IsError);
            // the fixture's connection string is Host=x;Password=secret: neither the string nor the password with its key may come back (the API reference shipped in the tool has the word "secret" in other places)
            var leak = Json(await client.CallToolAsync("search_docs", new Dictionary<string, object?> { ["query"] = "Password secret ConnectionStrings Host" }))!.ToJsonString();
            Assert.DoesNotContain("Host=x", leak, StringComparison.Ordinal);
            Assert.DoesNotContain("Password=secret", leak, StringComparison.Ordinal);
        }
        finally
        {
            await stop();
        }
    }

    [Fact]
    public void A_heading_that_names_the_thing_outranks_a_body_that_mentions_it()
    {
        var folder = Path.Combine(_root, "docs-test");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "README.md"), "# Intro\n\nThe pagination of lists is described somewhere.\n\n## Pagination\n\nKeyset.\n");
        var index = new DocIndex(folder, null);
        var results = index.Search("pagination", 5)["results"]!.AsArray();
        Assert.Equal("Pagination", results[0]!["heading"]!.GetValue<string>());
        Assert.Equal(2, results.Count);
        Assert.Contains("no snapshot", index.Search("x", 1)["note"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("IGrantStore", "IGrantStore")]
    [InlineData("MapEolentAccess", "AuthorizationExtensions.MapEolentAccess")]
    [InlineData("BuiltInTenantId", "TenancyOptions.BuiltInTenantId")]
    [InlineData("ConflictRetry", "ConflictRetry")]
    [InlineData("RetriesOnConflict", "EolentPreconditions.RetriesOnConflict")]
    [InlineData("ConcurrencyConflictException", "ConcurrencyConflictException")]
    [InlineData("HeaderSettings", "EolentHttpClientOptions.HeaderSettings")]
    [InlineData("OutgoingAuthentication", "OutgoingAuthentication")]
    [InlineData("OutgoingCallException", "OutgoingCallException")]
    [InlineData("EnsureSuccessOrThrowAsync", "OutgoingResponses.EnsureSuccessOrThrowAsync")]
    [InlineData("IConflictRetry", "IConflictRetry")]
    public void The_kernel_types_the_brief_names_are_found_in_the_api_reference_the_tool_ships(string query, string heading)
    {
        // the tool ships the XML documentation of the kernel packages under docs/api (Eolent.Cli.csproj); a build without it fails here
        var index = new DocIndex(null, Path.Combine(AppContext.BaseDirectory, "docs"));
        var results = index.Search(query, 5);
        var first = results["results"]!.AsArray()[0]!;
        Assert.StartsWith("eolent-docs/api/Eolent.Kernel", first["path"]!.GetValue<string>(), StringComparison.Ordinal);
        var path = first["path"]!.GetValue<string>();
        Assert.Contains("### " + heading, index.Read(path, null), StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(index.Read(path, first["heading"]!.GetValue<string>())));
    }

    [Theory]
    [InlineData("manifest error arguments", "error")]
    [InlineData("manifest localization defaultCulture resources", "localization")]
    [InlineData("setting valueType", "setting")]
    public void The_manifest_schema_the_tool_ships_is_searched_one_section_per_definition(string query, string definition)
    {
        // the tool ships the kernel's copy of the manifest schema under docs/schema (Eolent.Cli.csproj)
        var index = new DocIndex(null, Path.Combine(AppContext.BaseDirectory, "docs"));
        var results = index.Search(query, 5)["results"]!.AsArray();
        var hit = results.Select(static r => r!).FirstOrDefault(r => r["path"]!.GetValue<string>() == "eolent-docs/schema/module.schema.md");
        Assert.True(hit is not null, results.ToJsonString());
        Assert.Equal($"Eolent module manifest: {definition} (module.schema.json $defs/{definition})", hit["heading"]!.GetValue<string>());
        var section = index.Read("eolent-docs/schema/module.schema.md", hit["heading"]!.GetValue<string>());
        Assert.Contains("```json", section, StringComparison.Ordinal);
        Assert.Contains("top-level properties", index.Read("eolent-docs/schema/module.schema.md", null), StringComparison.Ordinal);
    }

    [Fact]
    public void The_readmes_of_the_kit_packages_installed_in_a_web_project_are_searched_and_nothing_else_of_node_modules()
    {
        var app = Path.Combine(_root, "kit-app");
        void Write(string relative, string text)
        {
            var path = Path.Combine(app, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        Write("AGENTS.md", "# The application\n\nWeb sign-in is in web/.\n");
        Write("admin/node_modules/@eolent/core/README.md", "# @eolent/core\n\n## API\n\n- `AuthSession` (interface): The sign-in of an application, as the kit sees it.\n");
        Write("admin/node_modules/@eolent/api-client/README.md", "# @eolent/api-client\n\n## API\n\n### parseError\n\n`ClientOptions.parseError` reads the body of a response that was not a success.\n");
        Write("web/node_modules/@eolent/core/README.md", "# @eolent/core\n\nThe copy of a later project (by folder name) is not read: the first project wins, AuthSessionDuplicate.\n");
        Write("admin/node_modules/left-pad/README.md", "# left-pad\n\nPads a string, uniquepaddingword.\n");
        Write("admin/node_modules/@other/thing/README.md", "# thing\n\nNot of the kit, uniqueotherword.\n");

        var index = new DocIndex(app, null);
        var auth = index.Search("AuthSession", 5)["results"]!.AsArray();
        Assert.Equal("eolent-docs/kit/core.md", auth[0]!["path"]!.GetValue<string>());
        Assert.Contains("sign-in of an application", index.Read("eolent-docs/kit/core.md", null), StringComparison.Ordinal);
        var parse = index.Search("parseError", 5)["results"]!.AsArray();
        Assert.Equal("eolent-docs/kit/api-client.md", parse[0]!["path"]!.GetValue<string>());
        Assert.Empty(index.Search("AuthSessionDuplicate", 5)["results"]!.AsArray());
        Assert.Empty(index.Search("uniquepaddingword", 5)["results"]!.AsArray());
        Assert.Empty(index.Search("uniqueotherword", 5)["results"]!.AsArray());
        // the kit's documents are not the hub snapshot: the note about it stays
        Assert.Contains("no snapshot", index.Search("x", 1)["note"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_api_reference_shows_the_summary_the_remarks_and_the_members_of_a_type_and_the_overloads_of_a_member_together()
    {
        const string Xml = """
            <doc><assembly><name>X</name></assembly><members>
            <member name="T:N.Thing`1"><summary>A <c>thing</c> of <typeparamref name="T"/>, see <see cref="T:N.Other"/>.</summary><remarks><para>First.</para><para>Second <see cref="M:N.Thing`1.Run(System.String)"/>.</para></remarks></member>
            <member name="M:N.Thing`1.Run(System.String)"><summary>Runs it.</summary><param name="text">The text.</param><returns>Nothing.</returns></member>
            <member name="M:N.Thing`1.Run``1(System.Func{System.Threading.CancellationToken,``0})"><summary>Runs it with a function.</summary></member>
            <member name="P:N.Thing`1.Size"><summary>The size.</summary></member>
            <member name="M:N.Thing`1.Add(`0)"><summary>Adds one.</summary></member>
            <member name="M:N.Pair`2.Swap(`1,`0)"><summary>Swaps.</summary></member>
            </members></doc>
            """;
        var text = ApiDocs.ToMarkdown("X", Xml);
        Assert.Contains("## Thing", text, StringComparison.Ordinal);
        Assert.Contains("A `thing` of `T`, see `Other`.", text, StringComparison.Ordinal);
        Assert.Contains("Second `Thing<T>.Run`.", text, StringComparison.Ordinal);
        Assert.Contains("Members: `Add`, `Run`, `Run<T>`, `Size`", text, StringComparison.Ordinal);
        Assert.Contains("`Run(String)`", text, StringComparison.Ordinal);
        Assert.Contains("`Run<T>(Func<CancellationToken,T>)`", text, StringComparison.Ordinal);
        Assert.Contains("`Add(T)`", text, StringComparison.Ordinal);
        Assert.Contains("`Swap(T2,T1)`", text, StringComparison.Ordinal);
        Assert.Contains("- `text`: The text.", text, StringComparison.Ordinal);
        Assert.Contains("- returns: Nothing.", text, StringComparison.Ordinal);
        Assert.Equal(string.Empty, ApiDocs.ToMarkdown("X", "<doc><members/></doc>"));
    }

    [Fact]
    public void Secrets_of_a_connection_string_and_an_authorization_header_are_replaced()
    {
        var text = Redactor.Redact("Server=a;Database=b;User Id=sa;Password=p@ss;Pwd=x;\"Authorization\": \"Bearer tok.en\" and Authorization: Basic abc");
        Assert.DoesNotContain("p@ss", text, StringComparison.Ordinal);
        Assert.DoesNotContain("tok.en", text, StringComparison.Ordinal);
        Assert.DoesNotContain("abc", text, StringComparison.Ordinal);
        Assert.Contains("Server=a;Database=b", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Host=x;Password=\"p;ss\";Port=1")]
    [InlineData("{\"output\": \"Host=x;Password=\\\"p;ss\\\";Port=1\"}")]
    [InlineData("Host=x;Password='p;ss';Port=1")]
    [InlineData("Host=x;Password=ab\\cdss\\ef;Port=1")]
    [InlineData("Host=x;Password=ab'cdss;Port=1")]
    [InlineData("{\"output\": \"Host=x;Password=ab\\\\cdss\\\\ef;Port=1\"}")]
    public void A_quoted_password_with_a_semicolon_is_replaced_whole(string text)
    {
        var redacted = Redactor.Redact(text);
        Assert.DoesNotContain("ss", redacted.Replace("Password", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("Port=1", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_manifest_with_a_name_that_is_not_text_does_not_stop_the_read_tools()
    {
        var other = Path.Combine(_root, "src", "Acme.Broken");
        Directory.CreateDirectory(Path.Combine(other, "Acme.Broken.Domain"));
        Directory.CreateDirectory(Path.Combine(other, "Acme.Broken.Api"));
        File.WriteAllText(Path.Combine(other, "Acme.Broken.Api", "module.json"), "{ \"name\": 5, \"operations\": [ { \"entity\": 1, \"permission\": {} } ] }");
        var (client, stop) = await ConnectAsync();
        try
        {
            Assert.Equal(2, Json(await client.CallToolAsync("list_modules"))!["modules"]!.AsArray().Count);
            Assert.NotEqual(true, (await client.CallToolAsync("get_manifest", new Dictionary<string, object?> { ["module"] = "Billing" })).IsError);
            Assert.Equal(4, Json(await client.CallToolAsync("list_operations", new Dictionary<string, object?> { ["entity"] = "Invoice" }))!["operations"]!.AsArray().Count);
        }
        finally
        {
            await stop();
        }
    }

    [Fact]
    public void A_link_in_an_llms_file_through_a_symbolic_link_to_a_folder_outside_the_root_is_not_followed()
    {
        var outside = Path.Combine(Path.GetTempPath(), "eolent-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.md"), "# Secret\n\nthe launch codes\n");
        try
        {
            var app = Path.Combine(_root, "linked");
            Directory.CreateDirectory(Path.Combine(app, "docs"));
            Directory.CreateSymbolicLink(Path.Combine(app, "docs", "out"), outside);
            File.WriteAllText(Path.Combine(app, "llms.txt"), "- [x](docs/out/secret.md)\n");
            var index = new DocIndex(app, null);
            Assert.Empty(index.Search("launch codes", 5)["results"]!.AsArray());
            Assert.Null(index.Read("docs/out/secret.md", null));
        }
        finally
        {
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public async Task A_guide_or_manifest_that_is_a_link_to_a_file_outside_the_root_is_not_read()
    {
        var outside = Path.Combine(Path.GetTempPath(), "eolent-outside-" + Guid.NewGuid().ToString("N") + ".md");
        File.WriteAllText(outside, "the launch codes");
        try
        {
            var module = Path.Combine(_root, "src", "Acme.Billing");
            File.Delete(Path.Combine(module, "AGENTS.md"));
            File.CreateSymbolicLink(Path.Combine(module, "AGENTS.md"), outside);
            var (client, stop) = await ConnectAsync();
            try
            {
                var guide = Json(await client.CallToolAsync("get_module_guide", new Dictionary<string, object?> { ["module"] = "Billing" }))!;
                Assert.Null(guide["AGENTS.md"]);
                Assert.DoesNotContain("launch codes", guide.ToJsonString(), StringComparison.Ordinal);
            }
            finally
            {
                await stop();
            }
        }
        finally
        {
            File.Delete(outside);
        }
    }

    [Fact]
    public async Task An_application_reached_through_a_link_is_read_as_usual()
    {
        var link = Path.Combine(Path.GetTempPath(), "eolent-link-" + Guid.NewGuid().ToString("N"));
        Directory.CreateSymbolicLink(link, _root);
        try
        {
            var toServer = new Pipe();
            var toClient = new Pipe();
            var transport = new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream(), "eolent");
            await using var server = McpServer.Create(transport, McpHost.Options(link, false, _runner));
            _ = server.RunAsync();
            await using var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()));
            var guide = Json(await client.CallToolAsync("get_module_guide", new Dictionary<string, object?> { ["module"] = "Billing" }))!;
            Assert.Contains("issues invoices", guide["AGENTS.md"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Equal("billing", Json(await client.CallToolAsync("get_manifest", new Dictionary<string, object?> { ["module"] = "Billing" }))!["name"]!.GetValue<string>());
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    private sealed class Recorder : IProcessRunner
    {
        public List<string> Commands { get; } = [];

        public Queue<(int, string)> Results { get; } = new();

        private (int, string) Next() => Results.Count > 0 ? Results.Dequeue() : (0, string.Empty);

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory)
        {
            Commands.Add(file + " " + string.Join(' ', arguments));
            return Task.FromResult(Next());
        }

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string> environment)
        {
            Commands.Add(string.Join(' ', environment.Select(static e => e.Key + "=" + e.Value)) + " " + file + " " + string.Join(' ', arguments));
            return Task.FromResult(Next());
        }
    }
}
