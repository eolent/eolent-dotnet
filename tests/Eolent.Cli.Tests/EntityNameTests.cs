using System;
using System.IO;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary>Names of an entity whose generated code does not compile in an application (warnings are errors) are refused before anything is written.</summary>
public sealed class EntityNameTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-names-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _output = new();

    public EntityNameTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "Octo.slnx"), "<Solution />");
    }

    public void Dispose() => Directory.Delete(_root, true);

    private async Task<int> RunAsync(params string[] words)
    {
        _output.GetStringBuilder().Clear();
        return await new CliApp(new GeneratorOutputTests.TemplateRunner(_root), _output).RunAsync(words, _root);
    }

    [Theory]
    [InlineData("Task", "the generated code uses a type of this name")]
    [InlineData("Guid", "the generated code uses a type of this name")]
    [InlineData("DateTime", "the generated code uses a type of this name")]
    [InlineData("Type", "the generated code uses a type of this name")]
    [InlineData("Route", "the generated code uses a type of this name")]
    [InlineData("Domain", "a namespace of the generated code")]
    [InlineData("Octo", "a namespace of the generated code")]
    [InlineData("Version", "a property that every entity has")]
    [InlineData("Case", "a keyword of a .NET language")]
    [InlineData("Step", "a keyword of a .NET language")]
    [InlineData("String", "names a type")]
    [InlineData("WorkQueue", "ends in Queue")]
    [InlineData("PriceAttribute", "ends in Attribute")]
    public async Task A_name_that_would_not_compile_is_refused_by_module_add_and_entity_add(string name, string reason)
    {
        Assert.Equal(2, await RunAsync("module", "add", "Supply", "--entity", name, "--prefix", "Octo"));
        Assert.Contains(reason, _output.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_root, "src")));

        Assert.Equal(0, await RunAsync("module", "add", "Supply", "--entity", "Supplier", "--prefix", "Octo"));
        Assert.Equal(2, await RunAsync("entity", "add", name, "--module", "Supply"));
        Assert.Contains(reason, _output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "src", "Octo.Supply", "Octo.Supply.Domain", name + ".cs")));
    }

    [Theory]
    [InlineData("Step1")]
    [InlineData("Casefile")]
    [InlineData("Stepping")]
    [InlineData("Neworder")]
    [InlineData("Index2")]
    public async Task A_name_that_only_looks_like_one_is_taken(string name)
    {
        Assert.Equal(0, await RunAsync("module", "add", "Supply", "--entity", name, "--prefix", "Octo"));
    }
}
