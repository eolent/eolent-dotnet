using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

[Collection(WebToolTests.Name)]
public sealed class CliTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-cli-" + Guid.NewGuid().ToString("N"));
    private readonly FakeRunner _runner = new();
    private readonly StringWriter _output = new();

    public CliTests()
    {
        Directory.CreateDirectory(_root);
        WebTool.Environment = static _ => null;
    }

    public void Dispose()
    {
        WebTool.Environment = Environment.GetEnvironmentVariable;
        Directory.Delete(_root, true);
    }

    private static string Npx => OperatingSystem.IsWindows() ? "npx.cmd" : "npx";

    private static string Node => (OperatingSystem.IsWindows() ? "node.exe" : "node") + " --version";

    // The command line of `@eolent/web add` for the application Acme, as this command line runs it.
    private static string WebAdd(string auth, string? version = null)
    {
        var v = version ?? WebTool.CliVersion;
        return $"{Npx} --yes --package @eolent/web@{v} eolent-web add --name Acme --eolent-version {v} --api-url http://localhost:5000 --auth {auth} --json";
    }

    private static string TemplateHost(string file)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "templates", "eolent-app", "content", "src", "AppPrefix.Host", file);
            if (File.Exists(path))
            {
                return File.ReadAllText(path);
            }
        }

        throw new FileNotFoundException(file);
    }

    private string MakeApplication()
    {
        File.WriteAllText(Path.Combine(_root, "Acme.slnx"), "<Solution />");
        var host = Path.Combine(_root, "src", "Acme.Host");
        Directory.CreateDirectory(host);
        File.WriteAllText(Path.Combine(host, "Acme.Host.csproj"), TemplateHost("AppPrefix.Host.csproj").Replace("AppPrefix", "Acme", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(host, "Program.cs"), TemplateHost("Program.cs").Replace("AppPrefix", "Acme", StringComparison.Ordinal));
        return host;
    }

    private Task<int> RunAsync(params string[] words) => new CliApp(_runner, _output).RunAsync(words, _root);

    [Fact]
    public void Options_are_values_flags_or_equals()
    {
        var args = new Args(["module", "add", "Billing", "--entity", "Invoice", "--json", "--external=false", "--dry-run"]);
        Assert.Equal(["module", "add", "Billing"], args.Positional);
        Assert.Equal("Invoice", args.Get("entity"));
        Assert.True(args.Flag("json"));
        Assert.True(args.Flag("dry-run"));
        Assert.False(args.Flag("external"));
        Assert.Equal(["json", "external", "dry-run"], args.Unknown(["entity"]));
    }

    [Fact]
    public void A_flag_before_a_word_does_not_swallow_it()
    {
        var args = new Args(["--json", "module", "add", "Billing", "--dry-run", "--entity", "Invoice"]);
        Assert.Equal(["module", "add", "Billing"], args.Positional);
        Assert.True(args.Flag("json"));
        Assert.True(args.Flag("dry-run"));
        Assert.Equal("Invoice", args.Get("entity"));
    }

    [Fact]
    public void The_lookup_flag_does_not_swallow_the_word_after_it()
    {
        var args = new Args(["entity", "add", "--lookup", "Priority", "--row", "Low"]);
        Assert.Equal(["entity", "add", "Priority"], args.Positional);
        Assert.True(args.Flag("lookup"));
        Assert.Equal(["Low"], args.GetAll("row"));
    }

    [Fact]
    public void Wiring_edits_the_template_host_and_is_idempotent()
    {
        var code = TemplateHost("Program.cs");
        var once = HostWiring.AddEndpointMapping(HostWiring.AddModuleRegistration(HostWiring.AddUsing(code, "AppPrefix.Billing.Api"), "Billing"), "Billing");
        Assert.Contains("    modules.AddModule(new BillingModule());", once, StringComparison.Ordinal);
        Assert.Contains("\napp.MapEolentBilling();", once, StringComparison.Ordinal);
        Assert.True(once.IndexOf("using AppPrefix.Billing.Api;", StringComparison.Ordinal) < once.IndexOf("using Eolent.Audit.Api;", StringComparison.Ordinal));
        Assert.Contains("// Your modules go here", once, StringComparison.Ordinal);
        var twice = HostWiring.AddEndpointMapping(HostWiring.AddModuleRegistration(HostWiring.AddUsing(once, "AppPrefix.Billing.Api"), "Billing"), "Billing");
        Assert.Equal(once, twice);
    }

    [Fact]
    public void A_second_module_goes_after_the_first()
    {
        var code = HostWiring.AddModuleRegistration(TemplateHost("Program.cs"), "Billing");
        var two = HostWiring.AddModuleRegistration(code, "Orders");
        Assert.True(two.IndexOf("new BillingModule()", StringComparison.Ordinal) < two.IndexOf("new OrdersModule()", StringComparison.Ordinal));
    }

    [Fact]
    public void Wiring_without_a_place_for_the_line_says_what_to_add()
    {
        var failure = Assert.Throws<InvalidOperationException>(() => HostWiring.AddModuleRegistration("var x = 1;", "Billing"));
        Assert.Contains("modules.AddModule(new BillingModule());", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_project_reference_goes_after_the_last_one_or_in_a_new_group()
    {
        var withOne = HostWiring.AddProjectReference("<Project>\n  <ItemGroup>\n    <ProjectReference Include=\"..\\A\\A.csproj\" />\n  </ItemGroup>\n</Project>\n", "..\\B\\B.csproj");
        Assert.Contains("A.csproj\" />\n    <ProjectReference Include=\"..\\B\\B.csproj\" />", withOne, StringComparison.Ordinal);
        var none = HostWiring.AddProjectReference("<Project>\n</Project>\n", "..\\B\\B.csproj");
        Assert.Contains("<ItemGroup>", none, StringComparison.Ordinal);
        Assert.Equal(none, HostWiring.AddProjectReference(none, "..\\B\\B.csproj"));
    }

    [Fact]
    public async Task Module_add_creates_the_module_and_wires_the_host()
    {
        var host = MakeApplication();
        MarkRestored(host);
        var exit = await RunAsync("module", "add", "Billing", "--entity", "Invoice", "--plural", "Invoices");
        Assert.Equal(0, exit);
        var command = Assert.Single(_runner.Commands);
        Assert.Equal("dotnet new eolent-module -n Billing --entity Invoice --plural Invoices --prefix Acme --external true", command);
        Assert.Contains("Acme.Billing", File.ReadAllText(Path.Combine(host, "Acme.Host.csproj")), StringComparison.Ordinal);
        Assert.Contains("new BillingModule()", File.ReadAllText(Path.Combine(host, "Program.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Module_add_a_second_time_changes_nothing()
    {
        MakeApplication();
        await RunAsync("module", "add", "Billing", "--entity", "Invoice");
        Directory.CreateDirectory(Path.Combine(_root, "src", "Acme.Billing"));
        var before = File.ReadAllText(Path.Combine(_root, "src", "Acme.Host", "Program.cs"));
        _runner.Commands.Clear();
        _output.GetStringBuilder().Clear();
        var exit = await RunAsync("module", "add", "Billing", "--entity", "Invoice", "--json");
        Assert.Equal(0, exit);
        Assert.Empty(_runner.Commands);
        Assert.Equal(before, File.ReadAllText(Path.Combine(_root, "src", "Acme.Host", "Program.cs")));
        using var report = JsonDocument.Parse(_output.ToString());
        Assert.True(report.RootElement.GetProperty("ok").GetBoolean());
        foreach (var step in report.RootElement.GetProperty("steps").EnumerateArray())
        {
            Assert.Equal("skipped", step.GetProperty("status").GetString());
        }
    }

    [Fact]
    public async Task Dry_run_changes_nothing_and_lists_the_steps()
    {
        var host = MakeApplication();
        var before = File.ReadAllText(Path.Combine(host, "Program.cs"));
        var exit = await RunAsync("module", "add", "Billing", "--entity", "Invoice", "--dry-run", "--json");
        Assert.Equal(0, exit);
        Assert.Empty(_runner.Commands);
        Assert.Equal(before, File.ReadAllText(Path.Combine(host, "Program.cs")));
        using var report = JsonDocument.Parse(_output.ToString());
        Assert.True(report.RootElement.GetProperty("dryRun").GetBoolean());
        Assert.All(report.RootElement.GetProperty("steps").EnumerateArray(), step => Assert.Equal("planned", step.GetProperty("status").GetString()));
        // The module's three steps (create, reference, register), and the eleven files of its first entity that the generator writes over the template's (so that its list searches like every later entity's),
        // with the store in memory its use-case tests share. And the module's API test host and the first entity's definition for the web project (docs/plans/web-delegation.md).
        Assert.Equal(16, report.RootElement.GetProperty("steps").GetArrayLength());
    }

    private string Billing(string path) => Path.Combine(_root, "src", "Acme.Billing", path.Replace('/', Path.DirectorySeparatorChar));

    [Fact]
    public async Task Module_add_with_fields_gives_the_first_entity_its_fields_and_a_second_run_changes_nothing()
    {
        MarkRestored(MakeApplication());
        string[] words = ["module", "add", "Billing", "--entity", "Invoice", "--plural", "Invoices", "--field", "number:string:required:20", "--field", "total:decimal:required:precision=12,2", "--field", "paid:bool"];
        Assert.Equal(0, await RunAsync(words));
        Assert.Equal("dotnet new eolent-module -n Billing --entity Invoice --plural Invoices --prefix Acme --external true", Assert.Single(_runner.Commands));
        var domain = File.ReadAllText(Billing("Acme.Billing.Domain/Invoice.cs"));
        Assert.Contains("public string Number { get; set; }", domain, StringComparison.Ordinal);
        Assert.Contains("public decimal Total { get; set; }", domain, StringComparison.Ordinal);
        Assert.Contains("public bool? Paid { get; set; }", domain, StringComparison.Ordinal);
        Assert.Contains("HasPrecision(12, 2)", File.ReadAllText(Billing("Acme.Billing.Infrastructure/InvoiceStore.cs")), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_root, "tests", "Acme.Billing.Tests", "InvoiceServiceTests.cs")));

        // The module now exists: the same command again is a no-op, and the fields of another call are refused instead of overwriting.
        _runner.Commands.Clear();
        _output.GetStringBuilder().Clear();
        Assert.Equal(0, await RunAsync([.. words, "--json"]));
        Assert.Empty(_runner.Commands);
        using (var again = JsonDocument.Parse(_output.ToString()))
        {
            Assert.All(again.RootElement.GetProperty("steps").EnumerateArray(), static step => Assert.Equal("skipped", step.GetProperty("status").GetString()));
        }

        Assert.Equal(1, await RunAsync("module", "add", "Billing", "--entity", "Invoice", "--plural", "Invoices", "--field", "other:string:required"));
        Assert.Contains("the module exists and its first entity has another definition", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Module_add_with_a_lookup_plans_its_seed_and_its_registration()
    {
        MakeApplication();
        Assert.Equal(0, await RunAsync("module", "add", "Tracker", "--entity", "Priority", "--plural", "Priorities", "--lookup", "--row", "Low", "--row", "Urgent=Very urgent", "--dry-run", "--json"));
        using var report = JsonDocument.Parse(_output.ToString());
        var targets = report.RootElement.GetProperty("steps").EnumerateArray().Select(static s => s.GetProperty("target").GetString()!).ToList();
        Assert.Contains(targets, static t => t.EndsWith("PrioritySeed.cs", StringComparison.Ordinal));
        Assert.Contains(report.RootElement.GetProperty("steps").EnumerateArray(), static s => s.GetProperty("target").GetString()!.EndsWith("TrackerModule.cs", StringComparison.Ordinal) && s.GetProperty("action").GetString() == "edit");

        _output.GetStringBuilder().Clear();
        Assert.Equal(2, await RunAsync("module", "add", "Tracker", "--entity", "Priority", "--lookup", "--field", "name:string"));
        Assert.Contains("leave out --field", _output.ToString(), StringComparison.Ordinal);

        // Rows without --lookup are refused before anything runs or is written.
        _output.GetStringBuilder().Clear();
        Assert.Equal(2, await RunAsync("module", "add", "Tracker", "--entity", "Priority", "--row", "Low"));
        Assert.Contains("--row gives a lookup its starting rows: give --lookup too", _output.ToString(), StringComparison.Ordinal);
        Assert.Empty(_runner.Commands);

        // A module class that is not there (the fake template writes none) is reported with the line to add, never passed over in silence.
        _output.GetStringBuilder().Clear();
        Assert.Equal(0, await RunAsync("module", "add", "Tracker", "--entity", "Priority", "--plural", "Priorities", "--lookup", "--json"));
        using var real = JsonDocument.Parse(_output.ToString());
        var seedStep = Assert.Single(real.RootElement.GetProperty("steps").EnumerateArray(), static s => s.GetProperty("target").GetString()!.EndsWith("TrackerModule.cs", StringComparison.Ordinal));
        Assert.Equal("skipped", seedStep.GetProperty("status").GetString());
        Assert.Contains("services.AddEolentTenantSeed<PrioritySeed>();", seedStep.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_seed_of_a_lookup_is_registered_once_with_the_using_it_needs()
    {
        const string code = "using System;\nusing Eolent.Kernel.Modules;\n\npublic sealed class TrackerModule : EolentModule\n{\n    public override void ConfigureServices(IServiceCollection services)\n    {\n        services.TryAddScoped<PriorityService>();\n    }\n}\n";
        var once = ModuleWiring.AddTenantSeed(code, "Priority");
        Assert.Contains("using Eolent.Kernel.Tenants;\n", once, StringComparison.Ordinal);
        Assert.Contains("        services.AddEolentTenantSeed<PrioritySeed>();\n    }\n}", once, StringComparison.Ordinal);
        Assert.Equal(once, ModuleWiring.AddTenantSeed(once, "Priority"));
    }

    [Fact]
    public async Task Module_add_with_fields_in_a_dry_run_plans_the_replacement_and_writes_nothing()
    {
        MakeApplication();
        Assert.Equal(0, await RunAsync("module", "add", "Billing", "--entity", "Invoice", "--field", "number:string:required", "--dry-run", "--json"));
        Assert.Empty(_runner.Commands);
        Assert.False(Directory.Exists(Billing("Acme.Billing.Domain")));
        using var report = JsonDocument.Parse(_output.ToString());
        var steps = report.RootElement.GetProperty("steps").EnumerateArray().ToList();
        Assert.Equal(1 + 11 + 1 + 1 + 2, steps.Count);
        Assert.Equal(11, steps.Count(static s => s.GetProperty("action").GetString() == "replace"));
        Assert.All(steps, static s => Assert.Equal("planned", s.GetProperty("status").GetString()));
        Assert.Contains(report.RootElement.GetProperty("next").EnumerateArray(), static n => n.GetString()!.StartsWith("dotnet test tests/Acme.Billing.Tests", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("number")]
    [InlineData("number:uuid")]
    [InlineData("total:decimal:server")]
    [InlineData("invoice:string:required")]
    public async Task Module_add_refuses_a_wrong_field_before_anything_runs(string field)
    {
        MakeApplication();
        Assert.Equal(2, await RunAsync("module", "add", "Billing", "--entity", "Invoice", "--field", field, "--json"));
        Assert.Empty(_runner.Commands);
        using var report = JsonDocument.Parse(_output.ToString());
        var error = report.RootElement.GetProperty("error").GetString()!;
        Assert.DoesNotContain('\n', error);
    }

    [Fact]
    public async Task Module_add_says_what_follows()
    {
        MakeApplication();
        Assert.Equal(0, await RunAsync("module", "add", "Billing", "--entity", "Invoice", "--json"));
        using var report = JsonDocument.Parse(_output.ToString());
        var next = report.RootElement.GetProperty("next").EnumerateArray().Select(static n => n.GetString()!).ToList();
        Assert.Contains(next, static n => n.StartsWith("eolent entity add <Entity> --module Billing", StringComparison.Ordinal));
        Assert.Contains(next, static n => n.StartsWith("eolent migrations add AddBilling", StringComparison.Ordinal));
        Assert.Contains(next, static n => n.Contains("--manifests=check", StringComparison.Ordinal));

        // A dry run says it too, and a failed run does not.
        _output.GetStringBuilder().Clear();
        Assert.Equal(0, await RunAsync("module", "add", "Reports", "--entity", "Report", "--dry-run", "--json"));
        using var dry = JsonDocument.Parse(_output.ToString());
        // The first entity is written by the generator, which this command does not build or test: the test of the module is the first thing to run.
        // And that the paths of installed add-ons were not checked: the host here was never restored.
        Assert.Contains(dry.RootElement.GetProperty("next").EnumerateArray(), static n => n.GetString()!.Contains("a dry run restores nothing", StringComparison.Ordinal));
        Assert.Equal(5, dry.RootElement.GetProperty("next").GetArrayLength());
        _output.GetStringBuilder().Clear();
        _runner.Fail = (1, "No templates found");
        Assert.Equal(1, await RunAsync("module", "add", "Sales", "--entity", "Order", "--json"));
        using var failed = JsonDocument.Parse(_output.ToString());
        Assert.False(failed.RootElement.TryGetProperty("next", out var failedNext) && failedNext.ValueKind == JsonValueKind.Array);
    }

    [Fact]
    public async Task A_module_name_with_a_capital_inside_is_refused_at_once_and_says_what_to_do()
    {
        MarkRestored(MakeApplication());
        var before = _runner.Commands.Count;
        Assert.Equal(2, await RunAsync("module", "add", "ContractRegister", "--entity", "Contract", "--json"));
        using var report = JsonDocument.Parse(_output.ToString());
        var error = report.RootElement.GetProperty("error").GetString()!;
        Assert.Contains("a module name is one word", error, StringComparison.Ordinal);
        Assert.Contains("one word", error, StringComparison.Ordinal);
        Assert.Equal(before, _runner.Commands.Count);
    }

    [Theory]
    [InlineData("ABC", true)]
    [InlineData("Module2A", true)]
    [InlineData("Module2", false)]
    [InlineData("Contracts", false)]
    public async Task The_rule_for_a_module_name_is_a_capital_only_at_the_start(string module, bool refused)
    {
        MakeApplication();
        var exit = await RunAsync("module", "add", module, "--entity", "Contract", "--json");
        Assert.Equal(refused ? 2 : 0, exit);
    }

    [Fact]
    public async Task A_module_that_exists_with_a_capital_inside_still_takes_a_second_run()
    {
        MakeApplication();
        Directory.CreateDirectory(Path.Combine(_root, "src", "Acme.ContractRegister"));
        var exit = await RunAsync("module", "add", "ContractRegister", "--entity", "Other", "--json");
        Assert.Equal(0, exit);
        // It went through the branch of a module that exists (the prefix of the fixture's host is Acme), not through a creation.
        Assert.Empty(_runner.Commands);
        using var report = JsonDocument.Parse(_output.ToString());
        Assert.Contains(report.RootElement.GetProperty("steps").EnumerateArray(), static step => step.GetProperty("status").GetString() == "skipped");
    }

    [Fact]
    public async Task A_refused_command_line_in_a_report_for_a_program_is_one_line_and_for_a_person_it_is_followed_by_the_usage()
    {
        MakeApplication();
        Assert.Equal(2, await RunAsync("entity", "add", "Customer", "--module", "Nope", "--json"));
        using (var report = JsonDocument.Parse(_output.ToString()))
        {
            var error = report.RootElement.GetProperty("error").GetString()!;
            Assert.DoesNotContain('\n', error);
            Assert.Contains("no module \"Nope\"", error, StringComparison.Ordinal);
            Assert.Contains("eolent module add Nope --entity <Entity>", error, StringComparison.Ordinal);
            Assert.DoesNotContain("eolent mcp", error, StringComparison.Ordinal);
        }

        _output.GetStringBuilder().Clear();
        Assert.Equal(2, await RunAsync("entity", "add", "Customer", "--module", "Nope"));
        Assert.Contains("eolent mcp [--root <folder>]", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_guides_of_the_templates_name_the_tool_next_to_the_command_and_the_module_guide_says_what_a_module_is()
    {
        var saas = TemplateFile("eolent-app", "content", "AGENTS.md");
        foreach (var tool in new[] { "`new_application`", "`add_module`", "`add_entity`", "`add_migration`", "`apply_migrations`", "`add_web_project`", "`sync_web_client`", "--allow-database" })
        {
            Assert.Contains(tool, saas, StringComparison.Ordinal);
        }

        Assert.Contains("outside the `Eolent.` namespace", saas, StringComparison.Ordinal);
        var module = TemplateFile("eolent-module", "content", "src", "AppPrefix.ModuleName", "AGENTS.md");
        Assert.Contains("five layer projects", module, StringComparison.Ordinal);
        Assert.Contains("outside the `Eolent.` namespace", module, StringComparison.Ordinal);
        Assert.Contains("`add_migration`", module, StringComparison.Ordinal);
        Assert.DoesNotContain("A module of Eolent (ADR 0004 layout). Say here", module, StringComparison.Ordinal);
    }

    [Fact]
    public void The_development_database_takes_its_port_from_DB_PORT_on_loopback_only()
    {
        // A fixed port let a host use another application's database when that one held the port (eolent-kotlin#143).
        var host = TemplateHost("Program.cs");
        Assert.Contains("var databasePort = builder.Configuration[\"DB_PORT\"] ?? \"5432\";", host, StringComparison.Ordinal);
        Assert.Contains("ushort.TryParse(databasePort, System.Globalization.NumberStyles.None", host, StringComparison.Ordinal);
        Assert.Contains("Port={databasePort};", host, StringComparison.Ordinal);
        Assert.DoesNotContain("Port=5432;", host, StringComparison.Ordinal);

        var runLocally = TemplateFile("eolent-app", "content", "docs", "agents", "run-locally.md");
        Assert.Equal(3, runLocally.Split("-p \"127.0.0.1:${DB_PORT:-5432}:5432\"").Length - 1);
        Assert.DoesNotContain("-p 5432:5432", runLocally, StringComparison.Ordinal);
        Assert.Contains("never point `APP_CONNECTION` at another application's database", runLocally, StringComparison.Ordinal);

        var guide = TemplateFile("eolent-app", "content", "AGENTS.md");
        Assert.Contains("Use only the database this application started, never another one, and never change rows by hand.", guide, StringComparison.Ordinal);
    }

    [Fact]
    public void The_application_guide_tells_how_to_turn_mail_on_in_development_and_in_production()
    {
        // eolent-dotnet#319: a new application had no mail relay and the three settings of a local catcher were found by hand.
        var mail = TemplateFile("eolent-app", "content", "docs", "agents", "mail.md");
        Assert.Contains("Mail__DevRelay__Host", mail, StringComparison.Ordinal);
        Assert.Contains("Mail__DevRelay__Port", mail, StringComparison.Ordinal);
        Assert.Contains("Mail.Smtp.Host", mail, StringComparison.Ordinal);
        Assert.Contains("new MailModule()", mail, StringComparison.Ordinal);
        Assert.Contains("docs/agents/mail.md", TemplateFile("eolent-app", "content", "AGENTS.md"), StringComparison.Ordinal);
        Assert.Contains("docs/agents/mail.md", TemplateFile("eolent-app", "content", "DEPLOYMENT.md"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_templates_carry_a_CLAUDE_md_that_imports_their_AGENTS_md()
    {
        // Claude Code reads CLAUDE.md, not AGENTS.md; the import keeps one set of rules for every agent (Copilot CLI then loads the guide twice, noted in the app's CLAUDE.md).
        // The first line is exactly the import (a longer name such as AGENTS.mdx would not match), and the AGENTS.md it names is in the same folder.
        foreach (var folder in new[] { new[] { "eolent-app", "content" }, new[] { "eolent-module", "content", "src", "AppPrefix.ModuleName" } })
        {
            var claude = TemplateFile([.. folder, "CLAUDE.md"]);
            Assert.Equal("@AGENTS.md", claude.Split('\n')[0].TrimEnd('\r'));
            Assert.NotEmpty(TemplateFile([.. folder, "AGENTS.md"]));
        }
    }

    private static string TemplateFile(params string[] parts)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine([directory.FullName, "templates", .. parts]);
            if (File.Exists(path))
            {
                return File.ReadAllText(path);
            }
        }

        throw new FileNotFoundException(string.Join('/', parts));
    }

    [Fact]
    public async Task A_failing_command_is_reported_with_its_output_and_a_hint()
    {
        MarkRestored(MakeApplication());
        _runner.Fail = (1, "No templates found");
        var exit = await RunAsync("module", "add", "Billing", "--entity", "Invoice", "--json");
        Assert.Equal(1, exit);
        using var report = JsonDocument.Parse(_output.ToString());
        Assert.False(report.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("dotnet new install Eolent.Templates", report.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("nonsense")]
    [InlineData("module", "add", "billing", "--entity", "Invoice")]
    [InlineData("module", "add", "Billing")]
    [InlineData("new", "Acme", "--bogus", "1")]
    public async Task A_wrong_command_line_exits_with_2_and_runs_nothing(params string[] words)
    {
        MakeApplication();
        Assert.Equal(2, await RunAsync(words));
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task A_host_that_does_not_exist_is_refused_before_anything_runs()
    {
        MakeApplication();
        Assert.Equal(2, await RunAsync("module", "add", "Billing", "--entity", "Invoice", "--host", "nowhere/Nope.Host.csproj"));
        Assert.Empty(_runner.Commands);
        Assert.Equal(1, await RunAsync("migrations", "apply", "--host", "nowhere/Nope.Host.csproj"));
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task Help_with_json_is_a_json_report()
    {
        Assert.Equal(2, await RunAsync("--json"));
        using var report = JsonDocument.Parse(_output.ToString());
        Assert.False(report.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task New_runs_the_template_and_an_existing_application_is_skipped()
    {
        Assert.Equal(0, await RunAsync("new", "Acme", "--eolentVersion", "0.1.0-alpha.1"));
        Assert.Equal("dotnet new eolent-app -n Acme --eolentVersion 0.1.0-alpha.1", Assert.Single(_runner.Commands));
        Directory.CreateDirectory(Path.Combine(_root, "Acme"));
        File.WriteAllText(Path.Combine(_root, "Acme", "Acme.slnx"), "<Solution />");
        _runner.Commands.Clear();
        Assert.Equal(0, await RunAsync("new", "Acme"));
        Assert.Empty(_runner.Commands);
        Directory.CreateDirectory(Path.Combine(_root, "Other"));
        Assert.Equal(1, await RunAsync("new", "Other"));
    }

    [Fact]
    public async Task New_here_makes_the_application_in_the_working_directory_and_a_hidden_file_does_not_matter()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        File.WriteAllText(Path.Combine(_root, ".gitignore"), "bin/\n");
        Assert.Equal(0, await RunAsync("new", "Acme", "--here", "--eolentVersion", "0.1.0-alpha.1"));
        Assert.Equal("dotnet new eolent-app -n Acme -o . --eolentVersion 0.1.0-alpha.1", Assert.Single(_runner.Commands));
    }

    [Fact]
    public async Task New_here_with_a_flag_before_the_name_still_takes_the_name()
    {
        Assert.Equal(0, await RunAsync("new", "--here", "Acme"));
        Assert.Equal("dotnet new eolent-app -n Acme -o .", Assert.Single(_runner.Commands));
    }

    [Fact]
    public async Task New_here_refuses_a_folder_that_holds_another_file_and_names_the_first_one()
    {
        File.WriteAllText(Path.Combine(_root, "zebra.txt"), "z");
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "n");
        Assert.Equal(1, await RunAsync("new", "Acme", "--here", "--json"));
        Assert.Empty(_runner.Commands);
        using var report = System.Text.Json.JsonDocument.Parse(_output.ToString());
        var error = report.RootElement.GetProperty("error").GetString();
        Assert.Contains("\"notes.txt\"", error, StringComparison.Ordinal);
        Assert.DoesNotContain("zebra.txt", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task New_here_allows_the_files_of_a_repository_and_keeps_the_readme_it_finds()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        foreach (var name in new[] { "LICENSE", "LICENCE.txt", "COPYING", "NOTICE.md", "CODE_OF_CONDUCT.md", "CONTRIBUTING.md", "SECURITY.md", "README.rst" })
        {
            File.WriteAllText(Path.Combine(_root, name), "mine " + name);
        }

        File.WriteAllText(Path.Combine(_root, "README.md"), "mine");
        Assert.Equal(0, await RunAsync("new", "Acme", "--here", "--json"));
        Assert.Equal("dotnet new eolent-app -n Acme -o . --readme false", Assert.Single(_runner.Commands));
        using var report = System.Text.Json.JsonDocument.Parse(_output.ToString());
        var kept = report.RootElement.GetProperty("steps").EnumerateArray().Single(static s => s.GetProperty("action").GetString() == "keep");
        Assert.EndsWith("README.md", kept.GetProperty("target").GetString(), StringComparison.Ordinal);
        Assert.Equal("skipped", kept.GetProperty("status").GetString());
        Assert.Equal("mine", File.ReadAllText(Path.Combine(_root, "README.md")));
    }

    [Fact]
    public async Task New_here_without_a_readme_leaves_the_template_to_write_its_own()
    {
        File.WriteAllText(Path.Combine(_root, "LICENSE"), "mine");
        Assert.Equal(0, await RunAsync("new", "Acme", "--here"));
        Assert.Equal("dotnet new eolent-app -n Acme -o .", Assert.Single(_runner.Commands));
    }

    [Fact]
    public async Task New_here_does_not_take_a_folder_named_like_a_repository_file_and_a_dry_run_reports_the_kept_readme()
    {
        Directory.CreateDirectory(Path.Combine(_root, "LICENSES"));
        Assert.Equal(1, await RunAsync("new", "Acme", "--here"));
        Assert.Empty(_runner.Commands);
        Directory.Delete(Path.Combine(_root, "LICENSES"));
        File.WriteAllText(Path.Combine(_root, "README.md"), "mine");
        _output.GetStringBuilder().Clear();
        Assert.Equal(0, await RunAsync("new", "Acme", "--here", "--dry-run"));
        Assert.Empty(_runner.Commands);
        Assert.Contains("README.md", _output.ToString(), StringComparison.Ordinal);
        Assert.Contains("--readme false", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task New_here_that_the_template_stops_on_a_hidden_file_says_what_to_do()
    {
        _runner.FailOn = "eolent-app";
        Assert.Equal(1, await RunAsync("new", "Acme", "--here"));
        Assert.Contains("is not overwritten", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task New_here_in_a_folder_that_already_holds_the_application_does_nothing()
    {
        File.WriteAllText(Path.Combine(_root, "Acme.slnx"), "<Solution />");
        Assert.Equal(0, await RunAsync("new", "Acme", "--here"));
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task New_here_with_web_makes_the_web_project_in_the_working_directory_and_says_where_to_run_npm()
    {
        Assert.Equal(0, await RunAsync("new", "Acme", "--here", "--web"));
        Assert.Equal([Node, "dotnet new eolent-app -n Acme -o .", WebAdd("oidc")], _runner.Commands);
        Assert.Contains("cd web && npm install", _output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("cd Acme/web", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task New_here_in_a_dry_run_lists_the_step_and_changes_nothing()
    {
        Assert.Equal(0, await RunAsync("new", "Acme", "--here", "--dry-run"));
        Assert.Empty(_runner.Commands);
        Assert.Contains("-o .", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task New_with_auth_own_asks_the_template_for_a_host_with_its_own_tokens()
    {
        Assert.Equal(0, await RunAsync("new", "Acme", "--auth", "own"));
        Assert.Equal("dotnet new eolent-app -n Acme --auth own", Assert.Single(_runner.Commands));
        _runner.Commands.Clear();
        Assert.Equal(0, await RunAsync("new", "Other", "--auth", "oidc"));
        Assert.Equal("dotnet new eolent-app -n Other", Assert.Single(_runner.Commands));
    }

    [Fact]
    public async Task New_passes_the_tenancy_only_when_it_is_asked_for()
    {
        Assert.Equal(0, await RunAsync("new", "Acme", "--tenancy", "multi"));
        Assert.Equal("dotnet new eolent-app -n Acme --tenancy multi", Assert.Single(_runner.Commands));
        _runner.Commands.Clear();
        Assert.Equal(0, await RunAsync("new", "Other", "--auth", "own", "--tenancy", "single"));
        Assert.Equal("dotnet new eolent-app -n Other --auth own --tenancy single", Assert.Single(_runner.Commands));
        _runner.Commands.Clear();

        // Without --tenancy the template's default (single) decides.
        Assert.Equal(0, await RunAsync("new", "Third"));
        Assert.Equal("dotnet new eolent-app -n Third", Assert.Single(_runner.Commands));
    }

    [Fact]
    public async Task New_refuses_an_unknown_tenancy_before_anything_runs()
    {
        Assert.Equal(2, await RunAsync("new", "Acme", "--tenancy", "shared"));
        Assert.Empty(_runner.Commands);
        Assert.Contains("--tenancy is single", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_former_template_name_is_the_same_template_with_multi_as_the_default()
    {
        // eolent-saas is kept for one release (plan single-mode-tenancy, question 1): its template.json must stay eolent-app's, apart from its name, its default mode and where its files are.
        var app = JsonNode.Parse(TemplateFile("eolent-app", ".template.config", "template.json"))!.AsObject();
        var saas = JsonNode.Parse(TemplateFile("eolent-saas", ".template.config", "template.json"))!.AsObject();
        Assert.Equal("eolent-saas", (string?)saas["shortName"]);
        Assert.Equal("multi", (string?)saas["symbols"]!["tenancy"]!["defaultValue"]);
        Assert.Equal("single", (string?)app["symbols"]!["tenancy"]!["defaultValue"]);
        Assert.Equal("../eolent-app/content/", (string?)saas["sources"]![0]!["source"]);
        Assert.Contains("former name", saas["postActions"]![0]!["manualInstructions"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        foreach (var node in new[] { app, saas })
        {
            foreach (var key in new[] { "identity", "name", "shortName", "description", "postActions" })
            {
                node.Remove(key);
            }

            node["symbols"]!["tenancy"]!.AsObject().Remove("defaultValue");
            node["sources"]![0]!.AsObject().Remove("source");
        }

        Assert.True(JsonNode.DeepEquals(app, saas), "templates/eolent-saas/.template.config/template.json differs from eolent-app's beyond its name, its default tenancy and its source folder: copy the change.");
    }

    [Fact]
    public async Task New_refuses_an_unknown_auth_before_anything_runs()
    {
        Assert.Equal(2, await RunAsync("new", "Acme", "--auth", "none"));
        Assert.Empty(_runner.Commands);
        Assert.Contains("--auth is oidc", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task New_with_auth_own_and_web_asks_both_templates_for_the_own_variant_and_says_what_is_yours_to_write()
    {
        Assert.Equal(0, await RunAsync("new", "Acme", "--auth", "own", "--web"));
        Assert.Equal([Node, "dotnet new eolent-app -n Acme --auth own", WebAdd("own")], _runner.Commands);
        var said = _output.ToString();
        Assert.Contains("eolent web sync", said, StringComparison.Ordinal);
        Assert.Contains("POST /api/v1/login", said, StringComparison.Ordinal);
        Assert.DoesNotContain(".env.local", said, StringComparison.Ordinal);
    }

    [Fact]
    public async Task New_with_auth_proxy_and_web_makes_the_host_of_oidc_and_a_web_project_behind_the_proxy()
    {
        Assert.Equal(0, await RunAsync("new", "Acme", "--auth", "proxy", "--eolentVersion", "0.2.0-alpha.7", "--web"));
        Assert.Equal([Node, "dotnet new eolent-app -n Acme --eolentVersion 0.2.0-alpha.7", WebAdd("proxy", "0.2.0-alpha.7")], _runner.Commands);
        var said = _output.ToString();
        Assert.Contains("Authentication:Authority", said, StringComparison.Ordinal);
        Assert.Contains("/login", said, StringComparison.Ordinal);
        Assert.DoesNotContain(".env.local", said, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Web_add_with_auth_proxy_writes_the_web_project_behind_the_proxy_and_refuses_another_value()
    {
        MakeApplication();
        Assert.Equal(2, await RunAsync("web", "add", "--auth", "own"));
        Assert.Empty(_runner.Commands);
        Assert.Equal(0, await RunAsync("web", "add", "--auth", "proxy", "--eolentVersion", "0.2.0-alpha.7"));
        Assert.Equal([Node, WebAdd("proxy", "0.2.0-alpha.7")], _runner.Commands);
    }

    [Fact]
    public async Task Auth_proxy_with_a_web_tool_that_has_no_proxy_variant_is_refused_before_anything_is_written()
    {
        Assert.Equal(1, await RunAsync("new", "Acme", "--auth", "proxy", "--eolentVersion", "0.2.0-alpha.6", "--web"));
        Assert.Empty(_runner.Commands);
        Assert.Contains("0.2.0-alpha.7", _output.ToString(), StringComparison.Ordinal);
        MakeApplication();
        Assert.Equal(1, await RunAsync("web", "add", "--auth", "proxy", "--eolentVersion", "0.2.0-alpha.6"));
        Assert.Empty(_runner.Commands);
        // Without --web the host is the one of oidc and needs no @eolent/web.
        Assert.Equal(0, await RunAsync("new", "Other", "--auth", "proxy", "--eolentVersion", "0.2.0-alpha.6"));
    }

    [Fact]
    public async Task Web_add_with_an_auth_in_a_host_that_issues_its_own_tokens_is_refused()
    {
        MakeApplication();
        var host = Path.Combine(_root, "src", "Acme.Host");
        Directory.CreateDirectory(host);
        File.WriteAllText(Path.Combine(host, "Program.cs"), "builder.AddEolentOwnTokens(options => options.Issuer = \"Acme\");\n");
        Assert.Equal(1, await RunAsync("web", "add", "--auth", "proxy"));
        Assert.Equal(1, await RunAsync("web", "add", "--auth", "oidc"));
        Assert.DoesNotContain(_runner.Commands, static c => c.Contains("eolent-web add", StringComparison.Ordinal));
    }

    [Fact]
    public async Task New_with_auth_proxy_and_no_web_project_still_says_the_host_needs_the_proxy_s_issuer()
    {
        Assert.Equal(0, await RunAsync("new", "Acme", "--auth", "proxy"));
        Assert.Equal("dotnet new eolent-app -n Acme", Assert.Single(_runner.Commands));
        Assert.Contains("Authentication:Authority", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Web_add_in_a_host_that_issues_its_own_tokens_asks_for_the_own_variant()
    {
        MakeApplication();
        var host = Path.Combine(_root, "src", "Acme.Host");
        Directory.CreateDirectory(host);
        File.WriteAllText(Path.Combine(host, "Program.cs"), "builder.AddEolentOwnTokens(options => options.Issuer = \"Acme\");\n");
        Assert.Equal(0, await RunAsync("web", "add"));
        Assert.Equal([Node, WebAdd("own")], _runner.Commands);
        Assert.Contains("MapEolentAccess", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_first_module_of_a_host_with_its_own_tokens_maps_the_access_endpoint_once()
    {
        var host = MakeApplication();
        var program = Path.Combine(host, "Program.cs");
        File.WriteAllText(program, "builder.AddEolentOwnTokens(options => options.Issuer = \"Acme\");\nbuilder.AddEolent(modules =>\n{\n    // Your modules go here\n});\n// Your modules' operations go here\n");
        var api = Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Api");
        Directory.CreateDirectory(api);
        var manifest = Path.Combine(api, "module.json");
        File.WriteAllText(manifest, "{\n  \"name\": \"billing\",\n  \"operations\": []\n}\n");

        Assert.True(await RunAsync("module", "add", "Billing", "--entity", "Invoice") == 0, _output.ToString());
        Assert.Equal(0, await RunAsync("module", "add", "Billing", "--entity", "Invoice"));

        Assert.Equal(1, File.ReadAllText(program).Split("app.MapEolentAccess(\"billing\");").Length - 1);
        Assert.Equal(1, File.ReadAllText(manifest).Split("billingMeAccessGet").Length - 1);
    }

    [Fact]
    public async Task An_access_endpoint_that_the_host_maps_in_another_file_is_not_mapped_again()
    {
        var host = MakeApplication();
        var program = Path.Combine(host, "Program.cs");
        File.WriteAllText(program, "builder.AddEolentOwnTokens(options => options.Issuer = \"Acme\");\nbuilder.AddEolent(modules =>\n{\n    // Your modules go here\n});\n// Your modules' operations go here\n");
        Directory.CreateDirectory(Path.Combine(host, "Endpoints"));
        File.WriteAllText(Path.Combine(host, "Endpoints", "SignIn.cs"), "endpoints.MapEolentAccess(\"shop\");\n");

        Assert.True(await RunAsync("module", "add", "Billing", "--entity", "Invoice") == 0, _output.ToString());

        Assert.DoesNotContain("MapEolentAccess", File.ReadAllText(program), StringComparison.Ordinal);
    }

    [Fact]
    public async Task New_with_web_also_creates_the_web_project_and_says_what_to_do_next()
    {
        Assert.Equal(0, await RunAsync("new", "Acme", "--web"));
        Assert.Equal([Node, "dotnet new eolent-app -n Acme", WebAdd("oidc")], _runner.Commands);
        Assert.Contains("eolent web sync", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task New_with_web_says_nothing_about_next_steps_when_the_web_project_failed()
    {
        _runner.FailOn = "eolent-web add";
        Assert.Equal(1, await RunAsync("new", "Acme", "--web"));
        Assert.DoesNotContain("npm install", _output.ToString(), StringComparison.Ordinal);
        Assert.Contains("the folder web is not empty", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task New_with_web_and_an_old_node_creates_nothing_and_says_which_node_is_needed()
    {
        _runner.NodeVersion = "v20.11.0";
        Assert.Equal(1, await RunAsync("new", "Acme", "--web"));
        Assert.Equal([Node], _runner.Commands);
        Assert.Contains("Node.js 22.18 or newer; node is v20.11.0", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Web_add_creates_the_web_project_of_the_application_once()
    {
        MakeApplication();
        Assert.Equal(0, await RunAsync("web", "add", "--eolentVersion", "0.2.0-alpha.6"));
        Assert.Equal([Node, WebAdd("oidc", "0.2.0-alpha.6")], _runner.Commands);

        Directory.CreateDirectory(Path.Combine(_root, "web"));
        File.WriteAllText(Path.Combine(_root, "web", "package.json"), "{}");
        _runner.Commands.Clear();
        Assert.Equal(0, await RunAsync("web", "add"));
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task Web_add_refuses_a_folder_that_is_not_a_web_project()
    {
        MakeApplication();
        Directory.CreateDirectory(Path.Combine(_root, "web"));
        File.WriteAllText(Path.Combine(_root, "web", "notes.txt"), "mine");
        Assert.Equal(1, await RunAsync("web", "add"));
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task Web_sync_needs_a_web_project_and_its_installed_dependencies_and_says_which_is_missing()
    {
        MakeApplication();
        Assert.Equal(1, await RunAsync("web", "sync", "--json"));
        Assert.Contains("eolent web add", _output.ToString(), StringComparison.Ordinal);
        Assert.Empty(_runner.Commands);

        Directory.CreateDirectory(Path.Combine(_root, "web"));
        File.WriteAllText(Path.Combine(_root, "web", "package.json"), "{}");
        _output.GetStringBuilder().Clear();
        Assert.Equal(1, await RunAsync("web", "sync"));
        Assert.Contains("npm install", _output.ToString(), StringComparison.Ordinal);
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task Web_sync_has_the_host_write_its_description_and_generates_the_client()
    {
        var host = MakeApplication();
        Directory.CreateDirectory(Path.Combine(_root, "web", "node_modules", "openapi-typescript"));
        File.WriteAllText(Path.Combine(_root, "web", "package.json"), "{}");
        Assert.Equal(0, await RunAsync("web", "sync"));
        Assert.Equal(
            [Node, $"dotnet run --project {Path.Combine(host, "Acme.Host.csproj")} -- --openapi={Path.Combine(_root, "obj", "eolent", "openapi.v1.json")}", WebSync()],
            _runner.Commands);
    }

    private string WebSync()
        => $"{Npx} --yes --package @eolent/web@{WebTool.CliVersion} eolent-web sync --openapi {Path.Combine(_root, "obj", "eolent", "openapi.v1.json")} --web {Path.Combine(_root, "web")} --json";

    [Fact]
    public async Task Web_sync_asks_a_host_with_its_own_tokens_for_its_description_in_development()
    {
        var host = MakeApplication();
        File.WriteAllText(Path.Combine(host, "Program.cs"), "builder.AddEolentOwnTokens(options => options.Issuer = \"Acme\");\n");
        Directory.CreateDirectory(Path.Combine(_root, "web", "node_modules", "openapi-typescript"));
        File.WriteAllText(Path.Combine(_root, "web", "package.json"), "{}");
        Assert.Equal(0, await RunAsync("web", "sync"));
        Assert.Equal(
            [Node, $"ASPNETCORE_ENVIRONMENT=Development dotnet run --project {Path.Combine(host, "Acme.Host.csproj")} -- --openapi={Path.Combine(_root, "obj", "eolent", "openapi.v1.json")}", WebSync()],
            _runner.Commands);
    }

    [Fact]
    public async Task Migrations_run_dotnet_ef_in_the_host_with_a_folder_per_provider()
    {
        var host = MakeApplication();
        Directory.CreateDirectory(Path.Combine(host, "obj"));
        File.WriteAllText(Path.Combine(host, "obj", "project.assets.json"), "{}");
        Assert.Equal(0, await RunAsync("migrations", "add", "Initial", "--provider", "sqlserver"));
        var hostFile = Path.Combine(host, "Acme.Host.csproj");
        Assert.Equal($"dotnet ef migrations add Initial --project {hostFile} --startup-project {hostFile} --output-dir Migrations/SqlServer", _runner.Commands[0]);
        Assert.Equal(0, await RunAsync("migrations", "apply"));
        Assert.StartsWith("dotnet ef database update", _runner.Commands[1], StringComparison.Ordinal);
        Assert.Equal(2, await RunAsync("migrations", "add", "Initial", "--provider", "oracle"));

        // A migration that exists is skipped.
        Directory.CreateDirectory(Path.Combine(host, "Migrations", "SqlServer"));
        File.WriteAllText(Path.Combine(host, "Migrations", "SqlServer", "20261124000000_Initial.cs"), "// migration");
        _runner.Commands.Clear();
        Assert.Equal(0, await RunAsync("migrations", "add", "Initial", "--provider", "sqlserver"));
        Assert.Empty(_runner.Commands);
    }

    // A host whose restore is current, so that no command restores it first.
    private static void MarkRestored(string host)
    {
        Directory.CreateDirectory(Path.Combine(host, "obj"));
        File.WriteAllText(Path.Combine(host, "obj", "project.assets.json"), "{}");
    }

    [Fact]
    public async Task Migrations_restore_a_host_that_was_never_restored_and_stop_when_the_restore_fails()
    {
        var host = MakeApplication();
        var hostFile = Path.Combine(host, "Acme.Host.csproj");
        Assert.Equal(0, await RunAsync("migrations", "add", "Initial"));
        Assert.Equal([$"dotnet restore {hostFile}", $"dotnet ef migrations add Initial --project {hostFile} --startup-project {hostFile} --output-dir Migrations/PostgreSql"], _runner.Commands);

        _runner.Commands.Clear();
        Assert.Equal(0, await RunAsync("migrations", "apply"));
        Assert.Equal($"dotnet restore {hostFile}", _runner.Commands[0]);
        Assert.StartsWith("dotnet ef database update", _runner.Commands[1], StringComparison.Ordinal);

        // Restored, and the project file not changed since: no restore.
        var assets = Path.Combine(host, "obj", "project.assets.json");
        Directory.CreateDirectory(Path.GetDirectoryName(assets)!);
        File.WriteAllText(assets, "{}");
        File.SetLastWriteTimeUtc(hostFile, DateTime.UtcNow.AddMinutes(-5));
        File.SetLastWriteTimeUtc(assets, DateTime.UtcNow.AddMinutes(-1));
        _runner.Commands.Clear();
        Assert.Equal(0, await RunAsync("migrations", "add", "Third"));
        Assert.StartsWith("dotnet ef migrations add Third", _runner.Commands[0], StringComparison.Ordinal);

        // A module was wired in since the restore (the project file is newer): restore again.
        File.SetLastWriteTimeUtc(hostFile, DateTime.UtcNow);
        _runner.Commands.Clear();
        Assert.Equal(0, await RunAsync("migrations", "add", "Fourth"));
        Assert.Equal($"dotnet restore {hostFile}", _runner.Commands[0]);

        File.Delete(assets);
        _runner.Commands.Clear();
        _runner.FailOn = "dotnet restore";
        Assert.NotEqual(0, await RunAsync("migrations", "add", "Second"));
        Assert.Equal([$"dotnet restore {hostFile}"], _runner.Commands);
    }

    private sealed class FakeRunner : IProcessRunner
    {
        public List<string> Commands { get; } = [];

        public (int, string) Fail { get; set; } = (0, string.Empty);

        /// <summary>When set, a command line that contains it fails.</summary>
        public string? FailOn { get; set; }

        /// <summary>What <c>node --version</c> answers.</summary>
        public string NodeVersion { get; set; } = "v24.13.1";

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory)
        {
            Commands.Add(file + " " + string.Join(' ', arguments));
            var failed = FailOn is not null && Commands[^1].Contains(FailOn, StringComparison.Ordinal);
            if (file.StartsWith("node", StringComparison.Ordinal))
            {
                return Task.FromResult((0, NodeVersion));
            }

            // @eolent/web answers with its JSON report on stdout (and npx may add warnings on stderr, after it).
            if (file.StartsWith("npx", StringComparison.Ordinal))
            {
                return Task.FromResult(failed
                    ? (1, "{\n  \"ok\": false,\n  \"steps\": [],\n  \"error\": \"the folder web is not empty\"\n}\nnpm warn exec")
                    : (0, "{\n  \"ok\": true,\n  \"steps\": [{ \"action\": \"edit\", \"target\": \"web\", \"status\": \"done\" }]\n}\n"));
            }

            return Task.FromResult(failed ? (1, "the template is not installed") : Fail);
        }

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string> environment)
        {
            Commands.Add(string.Join(' ', environment.Select(static e => e.Key + "=" + e.Value)) + " " + file + " " + string.Join(' ', arguments));
            return Task.FromResult(Fail);
        }
    }
}
