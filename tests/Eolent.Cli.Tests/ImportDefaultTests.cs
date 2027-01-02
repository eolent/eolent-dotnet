using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary>A new entity with screens (<c>--ui</c>) and a create has an import unless the command line says <c>--no-import</c>.</summary>
public sealed class ImportDefaultTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-import-default-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _output = new();

    public ImportDefaultTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "web", "src", "modules"));
        File.WriteAllText(Path.Combine(_root, "web", "package.json"), "{}");
        File.WriteAllText(Path.Combine(_root, "web", "src", "modules", "index.ts"), "// the web project's module registry\n");
        File.WriteAllText(Path.Combine(_root, "Octo.slnx"), "<Solution />");
    }

    public void Dispose() => Directory.Delete(_root, true);

    // The module template as dotnet new writes it, and a Node that the web tool accepts.
    private sealed class Runner(string root) : IProcessRunner
    {
        private readonly GeneratorOutputTests.TemplateRunner _templates = new(root);

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory)
            => arguments is ["--version"] ? Task.FromResult((0, "v24.0.0"))
            : file.StartsWith("npx", StringComparison.Ordinal) ? Task.FromResult((0, "{\"ok\":true,\"steps\":[]}"))
            : _templates.RunAsync(file, arguments, workingDirectory);

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string> environment)
            => _templates.RunAsync(file, arguments, workingDirectory, environment);
    }

    private async Task<int> RunAsync(params string[] words)
    {
        _output.GetStringBuilder().Clear();
        return await new CliApp(new Runner(_root), _output).RunAsync(words, _root);
    }

    private async Task ShopAsync(params string[] more)
    {
        var exit = await RunAsync(["module", "add", "Shop", "--entity", "Partner", "--field", "name:string:required", "--prefix", "Octo", .. more]);
        Assert.True(exit == 0, _output.ToString());
    }

    private bool HasImport(string entity)
    {
        var module = Path.Combine(_root, "src", "Octo.Shop");
        var file = File.Exists(Path.Combine(module, "Octo.Shop.Api", entity + "Import.cs"));
        Assert.Equal(file, File.ReadAllText(Path.Combine(module, "entities", entity + ".json")).Contains("\"import\": true", StringComparison.Ordinal));
        return file;
    }

    private Task<int> OrderAsync(params string[] more) => RunAsync(["entity", "add", "Order", "--module", "Shop", "--field", "title:string:required", .. more]);

    [Theory]
    [InlineData(new[] { "--import" }, true)]
    [InlineData(new string[0], false)]
    public async Task Module_add_has_the_manifest_rewritten_only_when_it_wrote_an_import(string[] words, bool expected)
    {
        await ShopAsync(words);
        Assert.Equal(expected, _output.ToString().Contains("EOLENT_UPDATE_MANIFESTS=1", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(new[] { "--ui" }, true)]
    [InlineData(new[] { "--ui", "--import" }, true)]
    [InlineData(new[] { "--import" }, true)]
    [InlineData(new[] { "--ui", "--no-import" }, false)]
    [InlineData(new string[0], false)]
    public async Task Entity_add_gives_an_import_by_default_to_an_entity_with_screens(string[] words, bool expected)
    {
        await ShopAsync();
        var exit = await OrderAsync(words);
        Assert.True(exit == 0, _output.ToString());
        Assert.Equal(expected, HasImport("Order"));
    }

    [Theory]
    [InlineData(new[] { "--ui" }, true)]
    [InlineData(new[] { "--ui", "--no-import" }, false)]
    [InlineData(new string[0], false)]
    public async Task Module_add_gives_its_first_entity_an_import_by_the_same_rule(string[] words, bool expected)
    {
        await ShopAsync(words);
        Assert.Equal(expected, HasImport("Partner"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repeat_does_not_give_an_entity_that_exists_the_default(bool saidNo)
    {
        await ShopAsync();
        Assert.Equal(0, await OrderAsync(saidNo ? ["--no-import"] : []));
        Assert.Equal(0, await OrderAsync("--ui"));
        Assert.False(HasImport("Order"));
    }

    [Fact]
    public async Task Where_the_default_cannot_be_met_the_import_is_left_out_with_a_note_and_an_explicit_import_refuses()
    {
        await ShopAsync();
        Assert.Equal(2, await OrderAsync("--ui", "--no-create", "--import"));
        Assert.Contains("has no create operation", _output.ToString(), StringComparison.Ordinal);

        var exit = await OrderAsync("--ui", "--no-create");
        Assert.True(exit == 0, _output.ToString());
        Assert.Contains("the import of Order", _output.ToString(), StringComparison.Ordinal);
        Assert.Single(_output.ToString().Split('\n'), static l => l.Contains("left out: Order has no create operation", StringComparison.Ordinal));
        Assert.False(HasImport("Order"));
    }

    [Fact]
    public async Task Import_and_no_import_together_are_refused()
    {
        await ShopAsync();
        Assert.Equal(2, await OrderAsync("--import", "--no-import"));
        Assert.Contains("not both", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_field_that_refers_to_its_own_entity_is_still_refused_with_screens()
    {
        await ShopAsync();
        Assert.Equal(2, await RunAsync("entity", "add", "Category", "--module", "Shop", "--field", "name:string:required", "--field", "parentId:guid:ref=Category", "--ui"));
        Assert.Contains("cannot pick from its own list yet", _output.ToString(), StringComparison.Ordinal);
    }
}
