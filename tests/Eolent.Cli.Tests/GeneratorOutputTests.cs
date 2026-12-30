using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary>
/// What the generator writes into an application of your own (hub plan client-of-an-outside-service, decisions 1, 2, 3, 6, 7 and 9): an application named Octo, a prefix that sorts after Microsoft, made of the
/// files of the repository's templates (a <c>dotnet new eolent-module</c> is played by copying the template). Every file the commands write or edit passes <c>dotnet format whitespace --verify-no-changes</c>
/// (which also sorts the usings), after module add, entity add, action add, attachments add, import add, job add and client add.
/// </summary>
public sealed class GeneratorOutputTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-output-" + Guid.NewGuid().ToString("N"));
    private readonly TemplateRunner _runner;
    private readonly StringWriter _output = new();

    public GeneratorOutputTests()
    {
        Directory.CreateDirectory(_root);
        _runner = new TemplateRunner(_root);
        var app = Path.Combine(Templates(), "eolent-app", "content");
        File.WriteAllText(Path.Combine(_root, "Octo.slnx"), "<Solution />");
        File.Copy(Path.Combine(app, ".editorconfig"), Path.Combine(_root, ".editorconfig"));
        File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"), File.ReadAllText(Path.Combine(app, "Directory.Packages.props")));
        File.WriteAllText(Path.Combine(_root, "THIRD-PARTY.md"), File.ReadAllText(Path.Combine(app, "THIRD-PARTY.md")).Replace("AppPrefix", "Octo", StringComparison.Ordinal));
        var host = Path.Combine(_root, "src", "Octo.Host");
        Directory.CreateDirectory(host);
        foreach (var (from, to) in new[] { ("AppPrefix.Host.csproj", "Octo.Host.csproj"), ("Program.cs", "Program.cs") })
        {
            File.WriteAllText(Path.Combine(host, to), File.ReadAllText(Path.Combine(app, "src", "AppPrefix.Host", from)).Replace("AppPrefix", "Octo", StringComparison.Ordinal));
        }
    }

    public void Dispose() => Directory.Delete(_root, true);

    internal static string Templates()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "templates");
            if (Directory.Exists(Path.Combine(path, "eolent-module")))
            {
                return path;
            }
        }

        throw new DirectoryNotFoundException("templates");
    }

    private async Task<int> RunAsync(params string[] words)
    {
        _output.GetStringBuilder().Clear();
        return await new CliApp(_runner, _output).RunAsync(words, _root);
    }

    private string Module(string path) => Path.Combine(_root, "src", "Octo.Supply", path);

    private string Tests(string path) => Path.Combine(_root, "tests", "Octo.Supply.Tests", path);

    // dotnet format on the C# files of the module and its tests, with the application's .editorconfig: whitespace, and the order of the usings (IDE0055 of the style pass, which needs a project:
    // the folder mode does not sort usings). The project only gathers the files; it references nothing, so the check is about layout, not about what compiles (the CI's check-generator-output.sh builds).
    // The project names the files itself (an --include path is read from the current folder of dotnet format, which a test does not set).
    private async Task<(int Exit, string Output)> FormatAsync()
    {
        var project = Path.Combine(_root, "Format.csproj");
        if (!File.Exists(project))
        {
            File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>\n    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>\n  </PropertyGroup>\n  <ItemGroup>\n    <Compile Include=\"*.cs;src/Octo.Supply/**/*.cs;tests/Octo.Supply.Tests/**/*.cs\" Exclude=\"**/obj/**;**/bin/**\" />\n  </ItemGroup>\n</Project>\n");
            var (restored, restoreOutput) = await new ProcessRunner().RunAsync("dotnet", ["restore", project], _root);
            Assert.True(restored == 0, restoreOutput);
        }

        var (whitespace, whitespaceOutput) = await new ProcessRunner().RunAsync("dotnet", ["format", "whitespace", project, "--verify-no-changes"], _root);
        if (whitespace != 0)
        {
            return (whitespace, whitespaceOutput);
        }

        return await new ProcessRunner().RunAsync("dotnet", ["format", "style", project, "--verify-no-changes", "--no-restore", "--diagnostics", "IDE0055"], _root);
    }

    private async Task AssertFormattedAsync(string after)
    {
        var (exit, output) = await FormatAsync();
        Assert.True(exit == 0, $"after {after}, dotnet format would change what the generator wrote:\n{output}");
    }

    [Fact]
    public async Task Dotnet_format_finds_nothing_to_change_after_module_add_entity_add_action_add_job_add_and_client_add()
    {
        // The check itself sees usings out of order (a file it would change), so a pass below means something.
        var probe = Path.Combine(_root, "Probe.cs");
        File.WriteAllText(probe, "using Octo.Supply;\nusing System;\n\nnamespace Octo;\n\ninternal static class Probe\n{\n}\n");
        var (unsorted, unsortedOutput) = await FormatAsync();
        Assert.True(unsorted != 0, "dotnet format did not see usings out of order: " + unsortedOutput);
        File.Delete(probe);

        Assert.Equal(0, await RunAsync("module", "add", "Supply", "--entity", "Supplier", "--plural", "Suppliers", "--field", "code:string:required", "--field", "name:string:required",
            "--field", "status:string:server:values=Pending|Confirmed:default=Pending", "--field", "lastError:string:300:server", "--key", "code", "--no-create", "--no-update"));
        await AssertFormattedAsync("module add");

        Assert.Equal(0, await RunAsync("entity", "add", "Offer", "--module", "Supply", "--plural", "Offers", "--field", "supplierId:guid:required:ref=Supplier", "--field", "sku:string:required",
            "--field", "syncedAt:datetime", "--server", "syncedAt", "--key", "sku", "--key-within", "supplierId", "--no-create", "--no-update", "--delete"));
        await AssertFormattedAsync("entity add");

        Assert.Equal(0, await RunAsync("action", "add", "Supply", "Supplier", "refresh", "--request", "note:string,force:bool"));
        Assert.Equal(0, await RunAsync("action", "add", "Supply", "Offer", "re-price", "--response", "RepriceResult"));
        Assert.Equal(0, await RunAsync("action", "add", "Supply", "Offer", "sync", "--collection", "--request", "note:string,force:bool", "--response", "SyncResult"));
        Assert.Equal(0, await RunAsync("action", "add", "Supply", "Supplier", "reload-all", "--collection", "--response", "ReloadResult"));
        await AssertFormattedAsync("action add");

        Assert.Equal(0, await RunAsync("entity", "add", "Contract", "--module", "Supply", "--field", "name:string:required", "--delete", "--attachments"));
        await AssertFormattedAsync("entity add --attachments");
        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Supply", "--field", "number:string:required"));
        Assert.Equal(0, await RunAsync("attachments", "add", "Supply", "Order"));
        await AssertFormattedAsync("attachments add");

        Assert.Equal(0, await RunAsync("entity", "add", "Invoice", "--module", "Supply", "--field", "number:int:required", "--field", "orderId:guid:required:ref=Order", "--field", "supplierId:guid:ref=Supplier",
            "--field", "creditsId:guid:ref=Invoice", "--field", "accessToken:secret", "--key", "number", "--import"));
        Assert.Equal(0, await RunAsync("import", "add", "--entity", "Order", "--module", "Supply"));
        await AssertFormattedAsync("entity add --import and import add");

        Assert.Equal(0, await RunAsync("job", "add", "Supply", "Offers.Refresh", "--cron", "0 * * * *"));
        await AssertFormattedAsync("job add");
        Assert.Equal(0, await RunAsync("job", "add", "Supply", "Offers.Send", "--queue"));
        await AssertFormattedAsync("job add --queue");

        Assert.Equal(0, await RunAsync("client", "add", "Supply", "Catalog", "--base-address", "https://catalog.example.com", "--auth", "key"));
        await AssertFormattedAsync("client add");

        // The client checks an answer with the kernel's helper, and its test asserts the kind of the failure.
        Assert.Contains("await response.EnsureSuccessOrThrowAsync(cancellationToken).ConfigureAwait(false);", File.ReadAllText(Module("Octo.Supply.Infrastructure/CatalogClient.cs")), StringComparison.Ordinal);
        Assert.DoesNotContain("EnsureSuccessStatusCode", File.ReadAllText(Module("Octo.Supply.Infrastructure/CatalogClient.cs")), StringComparison.Ordinal);
        Assert.Contains("Assert.Equal(OutgoingCallFailureKind.Refused, failure.Kind);", File.ReadAllText(Tests("CatalogClientTests.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_key_gets_a_unique_index_and_the_store_finds_and_removes_by_it_and_a_mirror_is_named_in_the_guide()
    {
        Assert.Equal(0, await RunAsync("module", "add", "Supply", "--entity", "Supplier", "--plural", "Suppliers", "--field", "code:string:required", "--field", "name:string:required", "--key", "code", "--no-create", "--no-update"));
        Assert.Equal(0, await RunAsync("entity", "add", "Offer", "--module", "Supply", "--plural", "Offers", "--field", "supplierId:guid:required:ref=Supplier", "--field", "sku:string:required",
            "--key", "sku", "--key-within", "supplierId"));

        var supplier = File.ReadAllText(Module("Octo.Supply.Infrastructure/SupplierStore.cs"));
        Assert.Contains("entity.HasIndex(static e => new { e.TenantId, e.Code }).IsUnique();", supplier, StringComparison.Ordinal);
        Assert.Contains("FindByKeyAsync(string code, CancellationToken cancellationToken)", supplier, StringComparison.Ordinal);
        Assert.Contains("public Task RemoveAsync(Supplier entity, CancellationToken cancellationToken)", supplier, StringComparison.Ordinal);

        // Unique within the parent: the index starts with the parent, which then needs no index of its own.
        var offer = File.ReadAllText(Module("Octo.Supply.Infrastructure/OfferStore.cs"));
        Assert.Contains("entity.HasIndex(static e => new { e.TenantId, e.SupplierId, e.Sku }).IsUnique();", offer, StringComparison.Ordinal);
        Assert.DoesNotContain("entity.HasIndex(static e => new { e.TenantId, e.SupplierId });", offer, StringComparison.Ordinal);
        Assert.Contains("Task<Offer?> FindByKeyAsync(Guid supplierId, string sku, CancellationToken cancellationToken);", File.ReadAllText(Module("Octo.Supply.Application/OfferStore.cs")), StringComparison.Ordinal);
        Assert.Contains("A_row_is_found_by_its_key_in_its_tenant_only_and_removed_with_the_save", File.ReadAllText(Tests("OfferStoreTests.cs")), StringComparison.Ordinal);

        // A mirror (a key, no native create or update) is named in the generated block of the guide; an entity with its create and update is not.
        var guide = File.ReadAllText(Module("AGENTS.md"));
        Assert.Contains("`Supplier` is a mirror of the other side (key `code`)", guide, StringComparison.Ordinal);
        Assert.DoesNotContain("`Offer` is a mirror", guide, StringComparison.Ordinal);
        Assert.True(guide.IndexOf("is a mirror", StringComparison.Ordinal) < guide.IndexOf(EolentGuideEnd, StringComparison.Ordinal));
    }

    private const string EolentGuideEnd = "<!-- eolent:end -->";

    [Fact]
    public async Task An_entity_with_no_text_field_is_named_by_its_key_and_else_by_a_short_id()
    {
        Assert.Equal(0, await RunAsync("module", "add", "Supply", "--entity", "OrderLine", "--plural", "OrderLines", "--field", "quantity:int:required", "--field", "price:decimal:required", "--field", "due:date"));
        Assert.Equal(0, await RunAsync("entity", "add", "Movement", "--module", "Supply", "--field", "number:int:required", "--field", "moved:decimal", "--key", "number", "--delete"));
        Assert.Equal(0, await RunAsync("entity", "add", "Allocation", "--module", "Supply", "--field", "orderLineId:guid:required:ref=OrderLine", "--field", "movementId:guid:required:ref=Movement", "--delete", "--hard-delete"));
        await AssertFormattedAsync("entity add without a text field");

        // A short id: the last eight hexadecimal digits of the id, the label is put before it by the screens in the person's language.
        var line = File.ReadAllText(Module("Octo.Supply.Application/OrderLineService.cs"));
        Assert.Contains("new(entity.Id, entity.Id.ToString(\"N\")[^8..])", line, StringComparison.Ordinal);
        var lineStore = File.ReadAllText(Module("Octo.Supply.Infrastructure/OrderLineStore.cs"));
        Assert.Contains("e.Id.ToString().ToLower().Substring(28).Contains(needle)", lineStore, StringComparison.Ordinal);
        Assert.Contains("needle.Length is > 0 and < 4", lineStore, StringComparison.Ordinal);
        Assert.Contains("OrderByDescending(static e => e.CreatedAt)", lineStore, StringComparison.Ordinal);
        // No column for the name and no index on it.
        Assert.DoesNotContain("e.TenantId, e.Id", lineStore, StringComparison.Ordinal);
        Assert.Contains("\"display\": \"id\"", Definition("OrderLine"), StringComparison.Ordinal);

        // A key that is not text names the row, written culture-invariant.
        var movement = File.ReadAllText(Module("Octo.Supply.Application/MovementService.cs"));
        Assert.Contains("new(entity.Id, entity.Number.ToString(CultureInfo.InvariantCulture))", movement, StringComparison.Ordinal);
        Assert.Contains("e.Number.ToString().ToLower().Contains(needle)", File.ReadAllText(Module("Octo.Supply.Infrastructure/MovementStore.cs")), StringComparison.Ordinal);
        Assert.Contains("\"display\": \"number\"", Definition("Movement"), StringComparison.Ordinal);

        // A guid key says nothing to a person: the short id names the row, and the key keeps its unique index.
        Assert.Equal(0, await RunAsync("entity", "add", "Stock", "--module", "Supply", "--field", "movementId:guid:required:ref=Movement", "--field", "level:int:required", "--key", "movementId"));
        Assert.Contains("new(entity.Id, entity.Id.ToString(\"N\")[^8..])", File.ReadAllText(Module("Octo.Supply.Application/StockService.cs")), StringComparison.Ordinal);
        Assert.Contains("e.TenantId, e.MovementId", File.ReadAllText(Module("Octo.Supply.Infrastructure/StockStore.cs")), StringComparison.Ordinal);
        Assert.Contains("\"display\": \"id\"", Definition("Stock"), StringComparison.Ordinal);
        Assert.Contains("A_search_finds_the_short_id_from_four_characters", File.ReadAllText(Tests("StockStoreTests.cs")), StringComparison.Ordinal);

        // A reference to such an entity says in the definition how its rows are named.
        var allocation = Definition("Allocation");
        Assert.Contains("\"display\": \"id\"", allocation, StringComparison.Ordinal);
        Assert.Contains("\"display\": \"number\"", allocation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_server_text_field_does_not_name_a_row_and_an_entity_no_client_writes_is_refused()
    {
        Assert.Equal(0, await RunAsync("module", "add", "Supply", "--entity", "Supplier", "--plural", "Suppliers"));
        Assert.Equal(0, await RunAsync("entity", "add", "Booking", "--module", "Supply", "--field", "reference:string:server", "--field", "seats:int:required"));
        Assert.Contains("entity.Id.ToString(\"N\")[^8..]", File.ReadAllText(Module("Octo.Supply.Application/BookingService.cs")), StringComparison.Ordinal);
        Assert.Equal(2, await RunAsync("entity", "add", "Ledger", "--module", "Supply", "--field", "total:decimal:server"));
        Assert.Contains("at least one field a client writes", _output.ToString(), StringComparison.Ordinal);
    }

    private string Definition(string entity) => File.ReadAllText(Module("entities/" + entity + ".json"));

    [Theory]
    [InlineData("--key nope", "names no field")]
    [InlineData("--key-within supplierId", "give --key too")]
    [InlineData("--key name --server name", "not server")]
    [InlineData("--key note", "must be a required")]
    public async Task A_key_that_cannot_work_is_refused_with_the_reason(string options, string reason)
    {
        Assert.Equal(0, await RunAsync("module", "add", "Supply", "--entity", "Supplier", "--plural", "Suppliers"));
        Assert.Equal(2, await RunAsync(["entity", "add", "Offer", "--module", "Supply", "--field", "name:string:required", "--field", "note:string", "--field", "supplierId:guid:required", .. options.Split(' ')]));
        Assert.Contains(reason, _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_server_field_is_in_the_answer_and_in_no_request_validator_sample_body_or_web_definition()
    {
        Assert.Equal(0, await RunAsync("module", "add", "Supply", "--entity", "Supplier", "--plural", "Suppliers"));
        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Supply", "--plural", "Orders", "--field", "number:string:required",
            "--field", "state:string:server:values=Draft|Sent:default=Draft", "--field", "remoteId:string:server"));

        var endpoints = File.ReadAllText(Module("Octo.Supply.Api/OrderEndpoints.cs"));
        Assert.Contains("string? RemoteId", endpoints[endpoints.IndexOf("record OrderResponse", StringComparison.Ordinal)..], StringComparison.Ordinal);
        var rules = File.ReadAllText(Module("Octo.Supply.Application/OrderRules.cs"));
        // Its length and values stay (the model's column uses them); no request record has it and no rule checks it.
        Assert.DoesNotContain("r.RemoteId", rules, StringComparison.Ordinal);
        Assert.DoesNotContain("r.State", rules, StringComparison.Ordinal);
        Assert.DoesNotContain("string? RemoteId", rules, StringComparison.Ordinal);
        // A new row starts at the default of the server field; nothing of a request sets it.
        Assert.Contains("State = CreateOrderValidator.StateDefault", File.ReadAllText(Module("Octo.Supply.Application/OrderService.cs")), StringComparison.Ordinal);
        Assert.DoesNotContain("remoteId", File.ReadAllText(Tests("OrderApiTests.cs")), StringComparison.Ordinal);
        using var definition = JsonDocument.Parse(File.ReadAllText(Module("entities/Order.json")));
        Assert.Equal(["number"], definition.RootElement.GetProperty("fields").EnumerateArray().Select(static f => f.GetProperty("name").GetString()!).ToArray());
    }

    [Fact]
    public async Task The_use_case_tests_of_every_entity_share_one_store_in_memory_written_with_it()
    {
        Assert.Equal(0, await RunAsync("module", "add", "Supply", "--entity", "Supplier", "--plural", "Suppliers", "--field", "name:string:required"));
        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Supply", "--field", "number:string:required", "--delete"));

        var store = File.ReadAllText(Tests("MemoryOrderStore.cs"));
        Assert.Contains("internal sealed partial class MemoryOrderStore : IOrderStore", store, StringComparison.Ordinal);
        Assert.Contains("public void Remove(Order entity)", store, StringComparison.Ordinal);
        var tests = File.ReadAllText(Tests("OrderServiceTests.cs"));
        Assert.Contains("new MemoryOrderStore()", tests, StringComparison.Ordinal);
        Assert.DoesNotContain("class MemoryStore", tests, StringComparison.Ordinal);
        Assert.True(File.Exists(Tests("MemorySupplierStore.cs")));
    }

    [Fact]
    public async Task An_action_gets_its_endpoint_permission_after_its_entitys_use_case_registration_and_tests()
    {
        Assert.Equal(0, await RunAsync("module", "add", "Supply", "--entity", "Supplier", "--plural", "Suppliers", "--field", "name:string:required"));
        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Supply", "--field", "number:string:required"));
        Assert.Equal(0, await RunAsync("action", "add", "Supply", "Supplier", "refresh-availability", "--request", "note:string:required,count:int"));

        var endpoints = File.ReadAllText(Module("Octo.Supply.Api/SupplierRefreshAvailabilityEndpoints.cs"));
        Assert.Contains("MapPost(\"/api/v1/suppliers/{supplierId}/actions/refresh-availability\"", endpoints, StringComparison.Ordinal);
        Assert.Contains(".RequirePermission(\"Supply.Suppliers.RefreshAvailability\")", endpoints, StringComparison.Ordinal);
        Assert.Contains("SupplierEndpoints.Show(entity)", endpoints, StringComparison.Ordinal);
        Assert.Contains("internal static SupplierResponse Show(Supplier entity)", File.ReadAllText(Module("Octo.Supply.Api/SupplierEndpoints.cs")), StringComparison.Ordinal);
        var action = File.ReadAllText(Module("Octo.Supply.Application/SupplierRefreshAvailabilityAction.cs"));
        Assert.Contains("public sealed record SupplierRefreshAvailabilityRequest(string Note, int? Count);", action, StringComparison.Ordinal);
        Assert.Contains("public async Task<Supplier> RunAsync(Supplier entity, SupplierRefreshAvailabilityRequest request, CancellationToken cancellationToken)", action, StringComparison.Ordinal);
        Assert.Contains("services.TryAddScoped<SupplierRefreshAvailabilityAction>();", File.ReadAllText(Module("Octo.Supply.Api/SupplyModule.cs")), StringComparison.Ordinal);
        Assert.Contains("endpoints.MapSupplierRefreshAvailabilityAction();", File.ReadAllText(Module("Octo.Supply.Api/SupplyEndpoints.cs")), StringComparison.Ordinal);
        var test = File.ReadAllText(Tests("SupplierRefreshAvailabilityActionTests.cs"));
        Assert.Contains("HttpStatusCode.Forbidden", test, StringComparison.Ordinal);
        Assert.Contains("SupplyApiHost.AdminA", test, StringComparison.Ordinal);

        // The permission comes right after the entity's own, before the next entity's.
        using var manifest = JsonDocument.Parse(File.ReadAllText(Module("Octo.Supply.Api/module.json")));
        var names = manifest.RootElement.GetProperty("permissions").EnumerateArray().Select(static p => p.GetProperty("name").GetString()!).ToList();
        var at = names.IndexOf("Supply.Suppliers.RefreshAvailability");
        Assert.StartsWith("Supply.Suppliers", names[at - 1], StringComparison.Ordinal);
        Assert.StartsWith("Supply.Orders", names[at + 1], StringComparison.Ordinal);

        // The manifest operation is written by the module's test run, as for an entity.
        Assert.Contains(_runner.Commands, static c => c.StartsWith("EOLENT_UPDATE_MANIFESTS=1 dotnet test", StringComparison.Ordinal));

        // A record of its own as the answer, and a verb that is an entity's own permission is refused.
        Assert.Equal(0, await RunAsync("action", "add", "Supply", "Order", "confirm", "--response", "ConfirmResult"));
        Assert.Contains("public sealed record ConfirmResult(Guid Id);", File.ReadAllText(Module("Octo.Supply.Application/OrderConfirmAction.cs")), StringComparison.Ordinal);
        Assert.Equal(2, await RunAsync("action", "add", "Supply", "Order", "delete"));
        Assert.Equal(2, await RunAsync("action", "add", "Supply", "Missing", "confirm"));
    }

    [Fact]
    public async Task A_collection_action_is_a_literal_path_on_the_collection_with_its_permission_use_case_and_tests_and_answers_a_record()
    {
        Assert.Equal(0, await RunAsync("module", "add", "Supply", "--entity", "Supplier", "--plural", "Suppliers", "--field", "name:string:required"));
        Assert.Equal(0, await RunAsync("entity", "add", "Order", "--module", "Supply", "--field", "number:string:required"));
        Assert.Equal(0, await RunAsync("action", "add", "Supply", "Supplier", "sync", "--collection", "--request", "force:bool", "--response", "SyncResult"));

        var endpoints = File.ReadAllText(Module("Octo.Supply.Api/SupplierSyncEndpoints.cs"));
        Assert.Contains("MapPost(\"/api/v1/suppliers/actions/sync\"", endpoints, StringComparison.Ordinal);
        Assert.DoesNotContain("{supplierId}", endpoints, StringComparison.Ordinal);
        Assert.Contains(".RequirePermission(\"Supply.Suppliers.Sync\")", endpoints, StringComparison.Ordinal);
        Assert.Contains(".Produces<SyncResult>(StatusCodes.Status200OK)", endpoints, StringComparison.Ordinal);
        Assert.DoesNotContain("EmitsETag", endpoints, StringComparison.Ordinal);
        var action = File.ReadAllText(Module("Octo.Supply.Application/SupplierSyncAction.cs"));
        Assert.Contains("public sealed record SyncResult(int Processed);", action, StringComparison.Ordinal);
        Assert.Contains("public async Task<SyncResult> RunAsync(SupplierSyncRequest request, CancellationToken cancellationToken)", action, StringComparison.Ordinal);
        Assert.Contains("services.TryAddScoped<SupplierSyncAction>();", File.ReadAllText(Module("Octo.Supply.Api/SupplyModule.cs")), StringComparison.Ordinal);
        Assert.Contains("endpoints.MapSupplierSyncAction();", File.ReadAllText(Module("Octo.Supply.Api/SupplyEndpoints.cs")), StringComparison.Ordinal);
        // The entity's own answer stays private: a collection action never shows one row.
        Assert.DoesNotContain("internal static SupplierResponse Show", File.ReadAllText(Module("Octo.Supply.Api/SupplierEndpoints.cs")), StringComparison.Ordinal);
        var test = File.ReadAllText(Tests("SupplierSyncActionTests.cs"));
        Assert.Contains("/api/v1/suppliers/actions/sync", test, StringComparison.Ordinal);
        Assert.Contains("HttpStatusCode.Forbidden", test, StringComparison.Ordinal);

        // The permission sits after the entity's own, before the next entity's.
        using var manifest = JsonDocument.Parse(File.ReadAllText(Module("Octo.Supply.Api/module.json")));
        var names = manifest.RootElement.GetProperty("permissions").EnumerateArray().Select(static p => p.GetProperty("name").GetString()!).ToList();
        var at = names.IndexOf("Supply.Suppliers.Sync");
        Assert.StartsWith("Supply.Suppliers", names[at - 1], StringComparison.Ordinal);
        Assert.StartsWith("Supply.Orders", names[at + 1], StringComparison.Ordinal);

        // There is no one row to answer with: a record of its own is required, and entity is refused.
        Assert.Equal(2, await RunAsync("action", "add", "Supply", "Order", "sync", "--collection"));
        Assert.Contains("--collection needs --response", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, await RunAsync("action", "add", "Supply", "Order", "sync", "--collection", "--response", "entity"));
        Assert.Contains("--response entity is refused for a collection action", _output.ToString(), StringComparison.Ordinal);

        // One verb is a row action or a collection action of an entity, never both.
        Assert.Equal(2, await RunAsync("action", "add", "Supply", "Supplier", "sync"));
        Assert.Contains("already a collection action", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, await RunAsync("action", "add", "Supply", "Order", "confirm"));
        Assert.Equal(2, await RunAsync("action", "add", "Supply", "Order", "confirm", "--collection", "--response", "ConfirmResult"));
        Assert.Contains("already a row action", _output.ToString(), StringComparison.Ordinal);

        // A repeat keeps what is there.
        Assert.Equal(0, await RunAsync("action", "add", "Supply", "Supplier", "sync", "--collection", "--request", "force:bool", "--response", "SyncResult"));
    }

    [Fact]
    public async Task The_first_job_wires_the_jobs_module_into_the_host_and_its_answer_names_the_run_and_its_reading()
    {
        Assert.Equal(0, await RunAsync("module", "add", "Supply", "--entity", "Supplier", "--plural", "Suppliers"));
        Assert.Equal(0, await RunAsync("job", "add", "Supply", "Offers.Refresh", "--json"));

        var program = File.ReadAllText(Path.Combine(_root, "src", "Octo.Host", "Program.cs"));
        Assert.Contains("modules.AddModule(new JobsModule());", program, StringComparison.Ordinal);
        Assert.Contains("builder.Services.AddEolentJobs();", program, StringComparison.Ordinal);
        Assert.Contains("app.MapEolentJobs();", program, StringComparison.Ordinal);
        Assert.Contains("using Eolent.Jobs.Api;", program, StringComparison.Ordinal);
        Assert.Contains("using Eolent.Kernel.Jobs;", program, StringComparison.Ordinal);
        Assert.Contains("<PackageReference Include=\"Eolent.Jobs\" />", File.ReadAllText(Path.Combine(_root, "src", "Octo.Host", "Octo.Host.csproj")), StringComparison.Ordinal);
        Assert.Contains("<PackageVersion Include=\"Eolent.Jobs\" Version=\"$(EolentVersion)\" />", File.ReadAllText(Path.Combine(_root, "Directory.Packages.props")), StringComparison.Ordinal);
        Assert.Contains("| Eolent.Jobs | Apache-2.0 |", File.ReadAllText(Path.Combine(_root, "THIRD-PARTY.md")), StringComparison.Ordinal);
        var report = _output.ToString();
        Assert.Contains("Idempotency-Key", report, StringComparison.Ordinal);
        Assert.Contains("GET /api/v1/job-runs/{jobRunId}", report, StringComparison.Ordinal);
        Assert.Contains("eolent migrations add AddJobs", report, StringComparison.Ordinal);

        // The body goes on past a failed item and fails the run at the end; the test builds a JobContext.
        var job = File.ReadAllText(Module("Octo.Supply.Application/OffersRefreshJob.cs"));
        Assert.Contains("failures.Add(exception);", job, StringComparison.Ordinal);
        Assert.Contains("throw new AggregateException(", job, StringComparison.Ordinal);
        Assert.Contains("new(OffersRefreshJob.Name, Guid.CreateVersion7(),", File.ReadAllText(Tests("OffersRefreshJobTests.cs")), StringComparison.Ordinal);

        // A second job leaves the host as it is.
        Assert.Equal(0, await RunAsync("job", "add", "Supply", "Offers.Prune", "--json"));
        Assert.Equal(program, File.ReadAllText(Path.Combine(_root, "src", "Octo.Host", "Program.cs")));
        Assert.DoesNotContain("migrations add AddJobs", _output.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Plays <c>dotnet new eolent-module</c> by copying the template's files with its names replaced; every other command succeeds and is recorded.</summary>
    internal sealed class TemplateRunner(string root) : IProcessRunner
    {
        public List<string> Commands { get; } = [];

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory)
        {
            Commands.Add(file + " " + string.Join(' ', arguments));
            if (arguments is ["new", "eolent-module", ..])
            {
                Create(arguments);
            }

            return Task.FromResult((0, string.Empty));
        }

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string> environment)
        {
            Commands.Add(string.Join(' ', environment.Select(static e => e.Key + "=" + e.Value)) + " " + file + " " + string.Join(' ', arguments));
            return Task.FromResult((0, string.Empty));
        }

        private void Create(IReadOnlyList<string> arguments)
        {
            string Option(string name) => arguments[arguments.ToList().IndexOf(name) + 1];
            var module = Option("-n");
            var entity = Option("--entity");
            var plural = Option("--plural");
            var prefix = Option("--prefix");
            // The symbols of the template that make the path and the id of a record: template.json has the same expression as ApiRoute.
            var first = System.Text.RegularExpressions.Regex.Split(entity, "(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])(?![A-Z]s(?![a-z]))")[0];
            string Replace(string text) => text.Replace("entitypath", ApiRoute.SegmentOf(plural), StringComparison.Ordinal)
                .Replace("idhead", first.ToLowerInvariant(), StringComparison.Ordinal).Replace("idtail", entity[first.Length..], StringComparison.Ordinal)
                .Replace("AppPrefix", prefix, StringComparison.Ordinal).Replace("ModuleName", module, StringComparison.Ordinal)
                .Replace("EntityName", entity, StringComparison.Ordinal).Replace("EntityPlural", plural, StringComparison.Ordinal)
                .Replace("entityname", entity.ToLowerInvariant(), StringComparison.Ordinal).Replace("entityplural", plural.ToLowerInvariant(), StringComparison.Ordinal)
                .Replace("modulekey", module.ToLowerInvariant(), StringComparison.Ordinal);
            var content = Path.Combine(Templates(), "eolent-module", "content");
            foreach (var source in Directory.EnumerateFiles(content, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(root, Replace(Path.GetRelativePath(content, source)));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllText(target, Replace(File.ReadAllText(source)));
            }
        }
    }
}
