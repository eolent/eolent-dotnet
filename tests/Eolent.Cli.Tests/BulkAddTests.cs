using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary>
/// The operations over many records of a generated entity (hub ADR 0051, spec/many-rows.md): <c>entity add --bulk</c> and <c>bulk add</c>, in an application made of the files of the repository's templates. What
/// the generated code does is proven by the kernel's contract tests and the conformance suite.
/// </summary>
public sealed class BulkAddTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-bulk-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _output = new();

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private async Task<int> RunAsync(string root, params string[] words)
    {
        _output.GetStringBuilder().Clear();
        return await new CliApp(new GeneratorOutputTests.TemplateRunner(root), _output).RunAsync(words, root);
    }

    private async Task<string> ShopAsync()
    {
        var root = Path.Combine(_root, "a");
        var app = Path.Combine(GeneratorOutputTests.Templates(), "eolent-app", "content");
        Directory.CreateDirectory(Path.Combine(root, "src", "Octo.Host"));
        File.WriteAllText(Path.Combine(root, "Octo.slnx"), "<Solution />");
        File.Copy(Path.Combine(app, "Directory.Packages.props"), Path.Combine(root, "Directory.Packages.props"));
        foreach (var (from, to) in new[] { ("AppPrefix.Host.csproj", "Octo.Host.csproj"), ("Program.cs", "Program.cs") })
        {
            File.WriteAllText(Path.Combine(root, "src", "Octo.Host", to), File.ReadAllText(Path.Combine(app, "src", "AppPrefix.Host", from)).Replace("AppPrefix", "Octo", StringComparison.Ordinal));
        }

        Assert.Equal(0, await RunAsync(root, "module", "add", "Shop", "--entity", "Partner", "--plural", "Partners", "--field", "name:string:required"));
        return root;
    }

    private static string Read(string root, string path) => File.ReadAllText(Path.Combine(root, "src", "Octo.Shop", path));

    private static Dictionary<string, string> Snapshot(string root)
        => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(root, f), File.ReadAllText, StringComparer.Ordinal);

    private static readonly string[] Order = ["entity", "add", "Order", "--module", "Shop", "--field", "number:string:required:20", "--field", "note:string", "--field", "amount:decimal", "--field", "apiToken:secret", "--key", "number", "--delete", "--bulk"];

    [Fact]
    public async Task A_new_entity_gets_delete_change_and_restore_without_its_key_and_secrets()
    {
        var root = await ShopAsync();
        var exit = await RunAsync(root, Order);
        Assert.True(exit == 0, _output.ToString());

        var bulk = Read(root, "Octo.Shop.Api/OrderBulk.cs");
        Assert.Contains("return endpoints.MapBulk(new BulkActions", bulk, StringComparison.Ordinal);
        Assert.Contains("ManyPermission = \"Shop.Orders.DeleteMany\",", bulk, StringComparison.Ordinal);
        Assert.Contains("ManyPermission = \"Shop.Orders.ChangeMany\",", bulk, StringComparison.Ordinal);
        Assert.Contains("Restore = new BulkRestore", bulk, StringComparison.Ordinal);
        Assert.Contains("Excluded = [\"number\", \"apiToken\"],", bulk, StringComparison.Ordinal);
        Assert.Contains("Amount = BulkSet.Value<decimal>(set, \"amount\", cleared),", bulk, StringComparison.Ordinal);
        Assert.DoesNotContain("Number =", bulk, StringComparison.Ordinal);
        Assert.Contains("endpoints.MapOrderBulk();", Read(root, "Octo.Shop.Api/ShopEndpoints.cs"), StringComparison.Ordinal);
        var manifest = Read(root, "Octo.Shop.Api/module.json");
        Assert.Contains("\"bulk\": true", manifest, StringComparison.Ordinal);
        Assert.Contains("Shop.Orders.DeleteMany", manifest, StringComparison.Ordinal);
        Assert.Contains("Shop.Orders.ChangeMany", manifest, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(root, "tests", "Octo.Shop.Tests", "OrderBulkTests.cs")));

        Assert.Equal(["note", "amount"], WebDefinition.BulkOf(Path.Combine(root, "src", "Octo.Shop", "entities", "Order.json")));

        // A repeat of either command changes nothing, and one without --bulk keeps what the definition says.
        var before = Snapshot(root);
        Assert.Equal(0, await RunAsync(root, "bulk", "add", "Shop", "Order"));
        Assert.Equal(before, Snapshot(root));
        Assert.Equal(0, await RunAsync(root, Order));
        Assert.Equal(before, Snapshot(root));
        Assert.Equal(0, await RunAsync(root, Order[..^1]));
        Assert.Equal(before, Snapshot(root));
    }

    [Fact]
    public async Task An_entity_that_exists_gets_change_many_only_when_it_has_no_delete()
    {
        var root = await ShopAsync();
        Assert.True(await RunAsync(root, "bulk", "add", "Shop", "Partner") == 0, _output.ToString());

        var bulk = Read(root, "Octo.Shop.Api/PartnerBulk.cs");
        Assert.Contains("Change = new BulkChange", bulk, StringComparison.Ordinal);
        Assert.DoesNotContain("BulkDelete", bulk, StringComparison.Ordinal);
        Assert.Equal(["name"], WebDefinition.BulkOf(Path.Combine(root, "src", "Octo.Shop", "entities", "Partner.json")));
        Assert.DoesNotContain("DeleteMany", Read(root, "Octo.Shop.Api/module.json"), StringComparison.Ordinal);
        Assert.Contains("/actions/change-many", Read(root, "../../tests/Octo.Shop.Tests/PartnerBulkTests.cs"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("has neither a delete nor an update", "entity", "add", "Mirror", "--module", "Shop", "--field", "code:string:required", "--no-create", "--no-update", "--key", "code", "--bulk")]
    [InlineData("has no entity Missing", "bulk", "add", "Shop", "Missing")]
    [InlineData("--bulk does not fit --lines-of", "entity", "add", "Line", "--module", "Shop", "--lines-of", "Partner", "--field", "x:int", "--bulk")]
    public async Task What_cannot_have_them_is_refused_before_anything_is_written(string why, params string[] words)
    {
        var root = await ShopAsync();
        var before = Snapshot(root);

        Assert.NotEqual(0, await RunAsync(root, words));

        Assert.Contains(why, _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(root));
    }

    [Fact]
    public async Task A_dry_run_lists_the_steps_and_writes_nothing()
    {
        var root = await ShopAsync();
        var before = Snapshot(root);

        Assert.True(await RunAsync(root, [.. Order, "--dry-run"]) == 0, _output.ToString());

        Assert.Contains("OrderBulk.cs", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(root));
    }
}
