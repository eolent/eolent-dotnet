using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary><c>eolent entity add --lines-of</c>: what it writes beside the record, what it refuses, and that a repeat changes nothing.</summary>
public sealed class LinesAddTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-lines-" + Guid.NewGuid().ToString("N"));
    private readonly Recorder _runner = new();
    private readonly StringWriter _output = new();

    public LinesAddTests()
    {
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

    public void Dispose() => Directory.Delete(_root, true);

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

        var before = Snapshot();
        Assert.Equal(0, await RunAsync(Lines));
        Assert.Equal(before, Snapshot());
    }

    [Theory]
    [InlineData("--delete")]
    [InlineData("--ui")]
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
