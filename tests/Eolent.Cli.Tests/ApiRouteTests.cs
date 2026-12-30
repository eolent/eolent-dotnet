using System;
using System.IO;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary>A new entity of two words has a hyphenated path (spec/api-conventions.md section 2); an entity that an earlier release made keeps the path its endpoints have.</summary>
public sealed class ApiRouteTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-route-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _output = new();

    public ApiRouteTests()
    {
        Directory.CreateDirectory(_root);
        var app = Path.Combine(GeneratorOutputTests.Templates(), "eolent-app", "content");
        File.WriteAllText(Path.Combine(_root, "Octo.slnx"), "<Solution />");
        foreach (var (from, to) in new[]
        {
            ("Directory.Packages.props", "Directory.Packages.props"), ("THIRD-PARTY.md", "THIRD-PARTY.md"),
            ("src/AppPrefix.Host/AppPrefix.Host.csproj", "src/Octo.Host/Octo.Host.csproj"), ("src/AppPrefix.Host/Program.cs", "src/Octo.Host/Program.cs"), ("deploy/compose.yaml", "deploy/compose.yaml"),
        })
        {
            var target = Path.Combine(_root, to);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, File.ReadAllText(Path.Combine(app, from)).Replace("AppPrefix", "Octo", StringComparison.Ordinal));
        }
    }

    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData("Customer", "Customers", "customers", "customerId")]
    [InlineData("WorkItem", "WorkItems", "work-items", "workItemId")]
    [InlineData("VATRate", "VATRates", "vat-rates", "vatRateId")]
    [InlineData("API", "APIs", "apis", "apiId")]
    [InlineData("URLsList", "URLsLists", "urls-lists", "urlsListId")]
    [InlineData("ITIssue", "ITIssues", "it-issues", "itIssueId")]
    [InlineData("Sha256Hash", "Sha256Hashes", "sha256-hashes", "sha256HashId")]
    public void A_path_is_the_words_of_the_plural_and_the_id_is_in_camel_case(string entity, string plural, string segment, string id)
    {
        Assert.Equal(segment, ApiRoute.SegmentOf(plural));
        Assert.Equal(id, ApiRoute.IdParamOf(entity));
    }

    // An entity that has a list and no call for one record: the id is written as the release that wrote the path would have.
    [Theory]
    [InlineData("party-customers", "partyCustomerId")]
    [InlineData("partycustomers", "partycustomerId")]
    public void An_entity_without_a_call_for_one_record_gets_the_id_of_its_own_path(string segment, string id)
    {
        var route = ApiRoute.Read($"endpoints.MapGet(\"/api/v1/{segment}\", ListAsync);", "PartyCustomer", "PartyCustomers");

        Assert.Equal((segment, id), (route.Segment, route.IdParam));
    }

    private const string Api = "src/Octo.Supply/Octo.Supply.Api/";

    private async Task RunAsync(params string[] words)
    {
        _output.GetStringBuilder().Clear();
        var code = await new CliApp(new GeneratorOutputTests.TemplateRunner(_root), _output).RunAsync(words, _root);
        Assert.True(code == 0, _output.ToString());
    }

    private string Text(string path) => File.ReadAllText(Path.Combine(_root, path));

    private async Task ModuleAsync()
    {
        await RunAsync("module", "add", "Supply", "--entity", "Supplier", "--plural", "Suppliers");
        await RunAsync("entity", "add", "PartyCustomer", "--module", "Supply", "--plural", "PartyCustomers", "--field", "name:string:required", "--delete", "--hard-delete");
    }

    // What an earlier release wrote: the same entity under the lower-case plural, in the endpoints, the tests of the API and the manifest.
    private void MadeByAnEarlierRelease()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            var old = text.Replace("/api/v1/party-customers", "/api/v1/partycustomers", StringComparison.Ordinal).Replace("partyCustomerId", "partycustomerId", StringComparison.Ordinal);
            if (old != text)
            {
                File.WriteAllText(file, old);
            }
        }
    }

    private void NothingHasTheNewPath()
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(_root, "src"), "*", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            Assert.False(text.Contains("party-customers", StringComparison.Ordinal) || text.Contains("partyCustomerId", StringComparison.Ordinal), file);
        }
    }

    [Fact]
    public async Task A_new_entity_of_two_words_has_a_hyphenated_path_and_every_command_on_it_uses_it()
    {
        await ModuleAsync();
        await RunAsync("action", "add", "Supply", "PartyCustomer", "approve");
        await RunAsync("attachments", "add", "Supply", "PartyCustomer");

        Assert.Contains("MapGet(\"/api/v1/party-customers/{partyCustomerId}\"", Text(Api + "PartyCustomerEndpoints.cs"), StringComparison.Ordinal);
        Assert.Contains("/api/v1/party-customers/{partyCustomerId}/actions/approve", Text(Api + "PartyCustomerApproveEndpoints.cs"), StringComparison.Ordinal);
        Assert.Contains("/api/v1/party-customers/{partyCustomerId}", Text(Api + "PartyCustomerFilesEndpoints.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_entity_of_an_earlier_release_keeps_its_path_in_every_command()
    {
        await ModuleAsync();
        MadeByAnEarlierRelease();

        // The same entity add again changes nothing.
        var endpoints = Text(Api + "PartyCustomerEndpoints.cs");
        await RunAsync("entity", "add", "PartyCustomer", "--module", "Supply", "--plural", "PartyCustomers", "--field", "name:string:required", "--delete", "--hard-delete");
        Assert.Equal(endpoints, Text(Api + "PartyCustomerEndpoints.cs"));

        await RunAsync("action", "add", "Supply", "PartyCustomer", "approve");
        await RunAsync("action", "add", "Supply", "PartyCustomer", "recount", "--collection", "--response", "Count");
        await RunAsync("import", "add", "--entity", "PartyCustomer", "--module", "Supply");
        await RunAsync("entity", "soft-delete", "Supply", "PartyCustomer");
        await RunAsync("attachments", "add", "Supply", "PartyCustomer");

        Assert.Contains("/api/v1/partycustomers/{partycustomerId}/actions/approve", Text(Api + "PartyCustomerApproveEndpoints.cs"), StringComparison.Ordinal);
        Assert.Contains("/api/v1/partycustomers/actions/recount", Text(Api + "PartyCustomerRecountEndpoints.cs"), StringComparison.Ordinal);
        Assert.Contains("\"/api/v1/partycustomers\"", Text(Api + "PartyCustomerImport.cs"), StringComparison.Ordinal);
        Assert.Contains("RecordPath = \"/api/v1/partycustomers/{partycustomerId}\"", Text(Api + "PartyCustomerEndpoints.cs"), StringComparison.Ordinal);
        Assert.Contains("/api/v1/partycustomers/{partycustomerId}", Text(Api + "PartyCustomerFilesEndpoints.cs"), StringComparison.Ordinal);
        NothingHasTheNewPath();
    }
}
