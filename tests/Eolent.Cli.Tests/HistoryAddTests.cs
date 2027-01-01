using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary>
/// The history of a generated entity (hub spec/history.md): <c>entity add --history</c> and <c>history add</c>, in an application made of the files of the repository's templates. What the generated code does over
/// HTTP is proven by the generated tests themselves.
/// </summary>
public sealed class HistoryAddTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-history-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _output = new();

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private async Task<int> RunAsync(params string[] words)
    {
        _output.GetStringBuilder().Clear();
        return await new CliApp(new GeneratorOutputTests.TemplateRunner(_root), _output).RunAsync(words, _root);
    }

    private async Task ShopAsync()
    {
        var app = Path.Combine(GeneratorOutputTests.Templates(), "eolent-app", "content");
        Directory.CreateDirectory(Path.Combine(_root, "src", "Octo.Host"));
        File.WriteAllText(Path.Combine(_root, "Octo.slnx"), "<Solution />");
        File.Copy(Path.Combine(app, "Directory.Packages.props"), Path.Combine(_root, "Directory.Packages.props"));
        foreach (var (from, to) in new[] { ("AppPrefix.Host.csproj", "Octo.Host.csproj"), ("Program.cs", "Program.cs") })
        {
            File.WriteAllText(Path.Combine(_root, "src", "Octo.Host", to), File.ReadAllText(Path.Combine(app, "src", "AppPrefix.Host", from)).Replace("AppPrefix", "Octo", StringComparison.Ordinal));
        }

        Assert.Equal(0, await RunAsync("module", "add", "Shop", "--entity", "Partner", "--plural", "Partners", "--field", "name:string:required"));
    }

    private string Read(string path) => File.ReadAllText(Path.Combine(_root, "src", "Octo.Shop", path));

    private Dictionary<string, string> Snapshot()
        => Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(_root, f), File.ReadAllText, StringComparer.Ordinal);

    private static readonly string[] Order = ["entity", "add", "Order", "--module", "Shop", "--field", "title:string:required", "--field", "partnerId:guid:ref=Partner", "--delete"];

    private const string Endpoints = "Octo.Shop.Api/OrderHistoryEndpoints.cs";

    [Fact]
    public async Task Entity_add_with_history_maps_it_with_its_permission_manifest_dependency_and_tests()
    {
        await ShopAsync();
        var exit = await RunAsync([.. Order, "--history"]);
        Assert.True(exit == 0, _output.ToString());

        var code = Read(Endpoints);
        Assert.Contains("MapRecordHistory(", code, StringComparison.Ordinal);
        Assert.Contains("HistoryPermission = \"Shop.Orders.ReadHistory\"", code, StringComparison.Ordinal);
        Assert.Contains("Property = \"partnerId\"", code, StringComparison.Ordinal);
        Assert.Contains("RecordNamesAsync<Partner>", code, StringComparison.Ordinal);
        Assert.Contains("endpoints.MapOrderHistory();", Read("Octo.Shop.Api/ShopEndpoints.cs"), StringComparison.Ordinal);

        using var manifest = JsonDocument.Parse(Read("Octo.Shop.Api/module.json"));
        var entity = manifest.RootElement.GetProperty("entities").EnumerateArray().Single(static e => e.GetProperty("name").GetString() == "Order");
        Assert.True(entity.GetProperty("history").GetBoolean());
        Assert.Contains(manifest.RootElement.GetProperty("permissions").EnumerateArray(), static p => p.GetProperty("name").GetString() == "Shop.Orders.ReadHistory");
        Assert.Contains(manifest.RootElement.GetProperty("dependencies").EnumerateArray(), static d => d.GetProperty("name").GetString() == "audit");

        var tests = Path.Combine(_root, "tests", "Octo.Shop.Tests");
        Assert.True(File.Exists(Path.Combine(tests, "OrderHistoryTests.cs")));
        var host = File.ReadAllText(Path.Combine(tests, "ShopApiHost.cs"));
        Assert.Contains("new AuditModule()", host, StringComparison.Ordinal);
        Assert.Contains("AddEolentOutbox()", host, StringComparison.Ordinal);
        Assert.Contains("app.MapEolentAudit();", File.ReadAllText(Path.Combine(tests, "ManifestOperationsTests.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task History_add_gives_an_entity_that_exists_the_same_history_and_a_repeat_changes_nothing()
    {
        await ShopAsync();
        Assert.Equal(0, await RunAsync(Order));
        var exit = await RunAsync("history", "add", "Shop", "Order");
        Assert.True(exit == 0, _output.ToString());
        var code = Read(Endpoints);
        Assert.Contains("RecordNamesAsync<Partner>", code, StringComparison.Ordinal);

        var before = Snapshot();
        Assert.Equal(0, await RunAsync("history", "add", "Shop", "Order"));
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public async Task Lines_added_to_a_record_with_history_add_their_linked_names_to_it_and_have_no_history_of_their_own()
    {
        await ShopAsync();
        Assert.Equal(0, await RunAsync([.. Order, "--history"]));
        var exit = await RunAsync("entity", "add", "OrderLine", "--module", "Shop", "--lines-of", "Order", "--field", "text:string:required", "--field", "partnerId:guid:ref=Partner");
        Assert.True(exit == 0, _output.ToString());
        Assert.Contains("Entity = \"OrderLine\"", Read(Endpoints), StringComparison.Ordinal);

        var refused = await RunAsync("history", "add", "Shop", "OrderLine");
        Assert.NotEqual(0, refused);
        Assert.NotEqual(0, await RunAsync("entity", "add", "Extra", "--module", "Shop", "--lines-of", "Partner", "--field", "note:string", "--history"));
    }

    [Fact]
    public async Task A_host_without_the_audit_module_is_refused_before_anything_is_written()
    {
        await ShopAsync();
        Assert.Equal(0, await RunAsync(Order));
        var program = Path.Combine(_root, "src", "Octo.Host", "Program.cs");
        File.WriteAllText(program, File.ReadAllText(program).Replace("new AuditModule(", "new NoModule(", StringComparison.Ordinal));
        var before = Snapshot();
        Assert.NotEqual(0, await RunAsync("history", "add", "Shop", "Order"));
        Assert.Contains("audit", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, Snapshot());
    }
}
