using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary><c>eolent entity add --lines-of</c>: what it writes beside the record, what it refuses, and that a repeat changes nothing.</summary>
[Collection(WebToolTests.Name)]
public sealed class LinesAddTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-lines-" + Guid.NewGuid().ToString("N"));
    private readonly Recorder _runner = new();
    private readonly StringWriter _output = new();
    private string? _webPackage = "web.tgz";

    public LinesAddTests()
    {
        WebTool.Environment = name => name == "EOLENT_WEB_PACKAGE" ? _webPackage : null;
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

    private Task<int> RunAsync(params string[] words) => new CliApp(_runner, _output).RunAsync(words, _root);

    private string Read(string path) => File.ReadAllText(Path.Combine(_root, "src", "Acme.Billing", path));

    private Dictionary<string, string> Snapshot() => Directory.GetFiles(_root, "*", SearchOption.AllDirectories).ToDictionary(static p => p, File.ReadAllText);

    private static readonly string[] Lines = ["entity", "add", "InvoiceLine", "--module", "Billing", "--lines-of", "Invoice", "--field", "description:string:required", "--field", "quantity:decimal:required", "--field", "unitPrice:decimal:required", "--total", "total=quantity*unitPrice"];

    [Fact]
    public async Task Lines_are_written_with_their_record_and_a_repeat_changes_nothing()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Invoice", "--module", "Billing", "--field", "title:string:required", "--delete"));
        Assert.Equal(0, await RunAsync("action", "add", "Billing", "Invoice", "approve", "--response", "entity"));
        Assert.Equal(0, await RunAsync(Lines));

        Assert.Contains("public sealed class InvoiceLine : ITenantScoped, IRecordLine", Read("Acme.Billing.Domain/InvoiceLine.cs"), StringComparison.Ordinal);
        Assert.Contains("billing_invoicelines", Read("Acme.Billing.Infrastructure/InvoiceLineStore.cs"), StringComparison.Ordinal);
        var endpoints = Read("Acme.Billing.Api/InvoiceEndpoints.cs");
        // The record answers with its lines; the items of a list have none, in the description too.
        Assert.Contains("public IReadOnlyList<InvoiceLineResponse>? Lines { get; init; }", endpoints, StringComparison.Ordinal);
        Assert.Contains("public sealed record InvoiceListResponse(IReadOnlyList<InvoiceListItem> Items", endpoints, StringComparison.Ordinal);
        Assert.DoesNotContain(".Select(Show)", endpoints, StringComparison.Ordinal);
        Assert.Contains("decimal Total", endpoints, StringComparison.Ordinal);
        // An action the record had already, and one added afterwards, answer it with its lines.
        Assert.Contains("InvoiceEndpoints.DocumentAsync(context, entity)", Read("Acme.Billing.Api/InvoiceApproveEndpoints.cs"), StringComparison.Ordinal);
        Assert.Equal(0, await RunAsync("action", "add", "Billing", "Invoice", "send", "--response", "entity"));
        Assert.Contains("InvoiceEndpoints.DocumentAsync(context, entity)", Read("Acme.Billing.Api/InvoiceSendEndpoints.cs"), StringComparison.Ordinal);

        using var manifest = JsonDocument.Parse(Read("Acme.Billing.Api/module.json"));
        Assert.Contains(manifest.RootElement.GetProperty("entities").EnumerateArray(), static e => e.GetProperty("name").GetString() == "InvoiceLine" && e.GetProperty("linesOf").GetString() == "Billing.Invoice");
        using var definition = JsonDocument.Parse(Read("entities/Invoice.json"));
        var lines = definition.RootElement.GetProperty("lines");
        Assert.Equal("invoiceId", lines.GetProperty("parentProperty").GetString());
        Assert.Equal("billingInvoiceLines", lines.GetProperty("operationPrefix").GetString());
        Assert.Equal("total", lines.GetProperty("totals")[0].GetProperty("name").GetString());

        // A load writes a line by an operation of its own, which the API does not reach.
        var loading = Read("Acme.Billing.Application/InvoiceLineService.cs");
        Assert.Contains("public sealed record LoadInvoiceLine(Guid InvoiceId, ", loading, StringComparison.Ordinal);
        Assert.Contains("int? Position = null)", loading, StringComparison.Ordinal);
        Assert.Contains("public static class InvoiceLineBusinessRules", loading, StringComparison.Ordinal);
        Assert.Contains("services.TryAddScoped<InvoiceLineService>();", Read("Acme.Billing.Api/BillingModule.cs"), StringComparison.Ordinal);

        var before = Snapshot();
        Assert.Equal(0, await RunAsync(Lines));
        Assert.Equal(before, Snapshot());

        // Lines that were generated before they had a loading operation get it by the same command.
        var module = Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Api", "BillingModule.cs");
        File.Delete(Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Application", "InvoiceLineService.cs"));
        File.WriteAllText(module, File.ReadAllText(module).Replace("services.TryAddScoped<InvoiceLineService>();", string.Empty, StringComparison.Ordinal));
        Assert.Equal(0, await RunAsync(Lines));
        Assert.Contains("services.TryAddScoped<InvoiceLineService>();", File.ReadAllText(module), StringComparison.Ordinal);
        Assert.Equal(loading, Read("Acme.Billing.Application/InvoiceLineService.cs"));
    }

    [Fact]
    public async Task Lines_cannot_take_the_name_of_the_files_that_save_them()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Invoice", "--module", "Billing"));
        var before = Snapshot();
        Assert.NotEqual(0, await RunAsync("entity", "add", "InvoiceLines", "--module", "Billing", "--lines-of", "Invoice", "--field", "description:string:required"));
        Assert.Equal(before, Snapshot());
    }

    [Theory]
    [InlineData("--delete")]
    [InlineData("--attachments")]
    [InlineData("--no-create")]
    public async Task Lines_take_no_option_that_is_the_records(string option)
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Invoice", "--module", "Billing"));
        var before = Snapshot();
        Assert.NotEqual(0, await RunAsync("entity", "add", "InvoiceLine", "--module", "Billing", "--lines-of", "Invoice", "--field", "description:string:required", option));
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public async Task Lines_of_one_reference_have_no_rule_and_are_written()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Partner", "--module", "Billing"));
        Assert.Equal(0, await RunAsync("entity", "add", "Invoice", "--module", "Billing"));
        Assert.Equal(0, await RunAsync("entity", "add", "InvoicePartner", "--module", "Billing", "--lines-of", "Invoice", "--field", "partnerId:guid:ref=Partner"));
        Assert.Contains("public InvoicePartnerValidator()", Read("Acme.Billing.Application/InvoicePartnerRules.cs"), StringComparison.Ordinal);
    }

    private void WebProject()
    {
        var modules = Path.Combine(_root, "web", "src", "modules");
        Directory.CreateDirectory(modules);
        File.WriteAllText(Path.Combine(_root, "web", "package.json"), "{}");
        File.WriteAllText(Path.Combine(modules, "index.ts"), string.Empty);
    }

    private Task<int> RunLinesWithScreensAsync()
    {
        _runner.Commands.Clear();
        return RunAsync([.. Lines, "--ui"]);
    }

    [Fact]
    public async Task With_ui_the_screens_of_a_record_without_a_page_are_written_with_its_lines()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Invoice", "--module", "Billing", "--field", "title:string:required"));
        WebProject();
        Assert.Equal(0, await RunLinesWithScreensAsync());
        Assert.Contains(_runner.Commands, static c => c.Contains("screens --definition", StringComparison.Ordinal) && c.Contains("Invoice.json", StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_ui_a_page_that_exists_is_kept_and_the_report_says_what_to_delete()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Invoice", "--module", "Billing", "--field", "title:string:required"));
        WebProject();
        var pages = Path.Combine(_root, "web", "src", "modules", "billing");
        Directory.CreateDirectory(pages);
        File.WriteAllText(Path.Combine(pages, "invoice.tsx"), "export function InvoicePage() {}");
        Assert.Equal(0, await RunLinesWithScreensAsync());
        Assert.DoesNotContain(_runner.Commands, static c => c.Contains("screens --definition", StringComparison.Ordinal));
        Assert.Contains("delete web/src/modules/billing/invoice.tsx, web/src/modules/billing/invoice.messages.ts, web/src/modules/billing/invoice.test.tsx", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal("export function InvoicePage() {}", File.ReadAllText(Path.Combine(pages, "invoice.tsx")));

        // What the message asks for: the files are gone and the same command writes them.
        File.Delete(Path.Combine(pages, "invoice.tsx"));
        Assert.Equal(0, await RunLinesWithScreensAsync());
        Assert.Contains(_runner.Commands, static c => c.Contains("screens --definition", StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_ui_an_older_web_kit_and_a_missing_web_project_stop_before_anything_is_written()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Invoice", "--module", "Billing"));
        var before = Snapshot();
        Assert.NotEqual(0, await RunAsync([.. Lines, "--ui"]));
        Assert.Contains("web project", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, Snapshot());

        WebProject();
        File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"), "<Project><PropertyGroup><EolentVersion>0.2.0-alpha.20</EolentVersion></PropertyGroup></Project>");
        _webPackage = null;
        before = Snapshot();
        Assert.NotEqual(0, await RunAsync([.. Lines, "--ui"]));
        Assert.Contains(WebTool.FirstLinesWebVersion, _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public async Task Lines_of_lines_a_second_kind_and_a_total_without_lines_are_refused_and_a_record_with_lines_is_not_converted()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Invoice", "--module", "Billing", "--field", "title:string:required", "--delete", "--hard-delete"));
        Assert.NotEqual(0, await RunAsync("entity", "add", "Note", "--module", "Billing", "--total", "total=a*b"));
        Assert.Equal(0, await RunAsync(Lines));
        var before = Snapshot();
        Assert.NotEqual(0, await RunAsync("entity", "add", "Detail", "--module", "Billing", "--lines-of", "InvoiceLine", "--field", "description:string:required"));
        Assert.NotEqual(0, await RunAsync("entity", "add", "Fee", "--module", "Billing", "--lines-of", "Invoice", "--field", "description:string:required"));
        Assert.NotEqual(0, await RunAsync("entity", "soft-delete", "Billing", "Invoice"));
        Assert.Contains("has lines", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public async Task A_repeat_that_changes_nothing_of_the_backend_writes_the_page_before_the_tests()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Invoice", "--module", "Billing", "--field", "title:string:required"));
        WebProject();
        var tests = Path.Combine(_root, "tests", "Acme.Billing.Tests");
        Directory.CreateDirectory(tests);
        File.WriteAllText(Path.Combine(tests, "Acme.Billing.Tests.csproj"), "<Project><ItemGroup></ItemGroup></Project>");
        Assert.Equal(0, await RunLinesWithScreensAsync());
        Assert.Contains(_runner.Commands, static c => c.Contains("dotnet test ", StringComparison.Ordinal));

        // The tests are faked here, so the manifest gets the operation that their run writes by hand. Before it has it, a repeat runs them.
        Assert.Equal(0, await RunLinesWithScreensAsync());
        Assert.Contains(_runner.Commands, static c => c.Contains("dotnet test ", StringComparison.Ordinal));
        var manifest = Path.Combine(_root, "src", "Acme.Billing", "Acme.Billing.Api", "module.json");
        var json = JsonNode.Parse(File.ReadAllText(manifest))!;
        json["operations"]!.AsArray().Add(new JsonObject { ["operationId"] = "billingInvoicesPreview" });
        File.WriteAllText(manifest, json.ToJsonString());

        Assert.Equal(0, await RunLinesWithScreensAsync());
        var screens = _runner.Commands.FindIndex(static c => c.Contains("screens --definition", StringComparison.Ordinal));
        Assert.InRange(screens, 0, _runner.Commands.FindIndex(static c => c.Contains("dotnet test ", StringComparison.Ordinal)) - 1);

        // Tests that fail then are said to fail, and the screens are written all the same.
        _runner.Results.Enqueue((1, "a test failed"));
        Assert.NotEqual(0, await RunLinesWithScreensAsync());
        Assert.Contains(_runner.Commands, static c => c.Contains("screens --definition", StringComparison.Ordinal));
        Assert.Contains("what fails was there before", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_field_that_names_an_add_ons_record_is_a_plain_guid_that_the_definition_names()
    {
        Assert.Equal(0, await RunAsync("entity", "add", "Invoice", "--module", "Billing", "--field", "title:string:required", "--field", "companyId:guid:required:ref=Parties.Company"));
        Assert.Equal(0, await RunAsync("entity", "add", "InvoiceLine", "--module", "Billing", "--lines-of", "Invoice", "--field", "productId:guid:ref=Invoicing.Product"));

        Assert.DoesNotContain("ICompanyLookup", Read("Acme.Billing.Application/InvoiceService.cs"), StringComparison.Ordinal);
        using var definition = JsonDocument.Parse(Read("entities/Invoice.json"));
        var company = definition.RootElement.GetProperty("references").GetProperty("companyId");
        Assert.Equal("Company", company.GetProperty("entity").GetString());
        Assert.Equal("Parties", company.GetProperty("module").GetString());
        var product = definition.RootElement.GetProperty("lines").GetProperty("references").GetProperty("productId");
        Assert.Equal("Invoicing.Catalog.Read", product.GetProperty("readPermission").GetString());
        Assert.False(product.GetProperty("page").GetBoolean());
        Assert.True(product.GetProperty("whole").GetBoolean());
    }

    [Theory]
    [InlineData("companyId:guid:ref=Parties.Nobody")]
    [InlineData("companyId:string:ref=Parties.Company")]
    [InlineData("companyId:guid:server:ref=Parties.Company")]
    public async Task A_reference_to_an_add_on_that_cannot_work_is_refused(string field)
    {
        var before = Snapshot();
        Assert.NotEqual(0, await RunAsync("entity", "add", "Invoice", "--module", "Billing", "--field", "title:string:required", "--field", field));
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public async Task With_ui_an_add_ons_record_needs_the_add_on_in_the_host()
    {
        WebProject();
        var before = Snapshot();
        Assert.NotEqual(0, await RunAsync("entity", "add", "Invoice", "--module", "Billing", "--field", "companyId:guid:ref=Parties.Company", "--ui"));
        Assert.Contains("the host does not register", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, Snapshot());
    }

    private sealed class Recorder : IProcessRunner
    {
        public List<string> Commands { get; } = [];

        public Queue<(int, string)> Results { get; } = new();

        private (int, string) Next() => Results.Count > 0 ? Results.Dequeue() : (0, string.Empty);

        // Node and @eolent/web answer the commands of --ui.
        private static (int, string)? Web(string file)
            => file.StartsWith("node", StringComparison.Ordinal) ? (0, "v22.18.0")
                : file.StartsWith("npx", StringComparison.Ordinal) ? (0, "{ \"ok\": true, \"steps\": [] }") : null;

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory)
        {
            Commands.Add(file + " " + string.Join(' ', arguments));
            return Task.FromResult(Web(file) ?? Next());
        }

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string> environment)
        {
            Commands.Add(string.Join(' ', environment.Select(static e => e.Key + "=" + e.Value)) + " " + file + " " + string.Join(' ', arguments));
            return Task.FromResult(Next());
        }
    }
}
