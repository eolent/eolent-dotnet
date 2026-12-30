using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary>The plural that <c>module add</c> and <c>entity add</c> give an entity when <c>--plural</c> names none.</summary>
public sealed class PluralTests : IDisposable
{
    private static readonly string[] Entities = ["Category", "VATClass", "Day", "Quiz", "Box"];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-plural-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _output = new();

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public async Task A_new_entity_gets_an_English_plural_and_one_that_is_there_keeps_its_own()
    {
        Application();
        await RunAsync("module", "add", "Tracker", "--entity", "Category");
        await RunAsync("entity", "add", "VATClass", "--module", "Tracker");
        await RunAsync("entity", "add", "Day", "--module", "Tracker");
        await RunAsync("entity", "add", "Quiz", "--module", "Tracker");
        await RunAsync("entity", "add", "Box", "--module", "Tracker", "--plural", "Boxs");
        await RunAsync("entity", "add", "Person", "--module", "Tracker", "--plural", "People");
        var written = Snapshot();

        await RunAsync("entity", "add", "Box", "--module", "Tracker");

        Assert.Equal(written, Snapshot());
        var plurals = Entities.Select(PluralOf);
        Assert.Equal("Categories VATClasses Days Quizzes Boxs", string.Join(' ', plurals));

        // It is read from the endpoints where the definition is gone.
        foreach (var entity in new[] { "Box", "Person" })
        {
            File.Delete(Path.Combine(_root, "src", "Octo.Tracker", "entities", entity + ".json"));
            await RunAsync("entity", "add", entity, "--module", "Tracker");
            Assert.Equal(written, Snapshot());
        }
    }

    private void Application()
    {
        var app = Path.Combine(GeneratorOutputTests.Templates(), "eolent-app", "content");
        Directory.CreateDirectory(Path.Combine(_root, "src", "Octo.Host"));
        File.WriteAllText(Path.Combine(_root, "Octo.slnx"), "<Solution />");
        File.Copy(Path.Combine(app, "Directory.Packages.props"), Path.Combine(_root, "Directory.Packages.props"));
        foreach (var (from, to) in new[] { ("AppPrefix.Host.csproj", "Octo.Host.csproj"), ("Program.cs", "Program.cs") })
        {
            File.WriteAllText(Path.Combine(_root, "src", "Octo.Host", to), File.ReadAllText(Path.Combine(app, "src", "AppPrefix.Host", from)).Replace("AppPrefix", "Octo", StringComparison.Ordinal));
        }
    }

    private async Task RunAsync(params string[] words)
    {
        _output.GetStringBuilder().Clear();
        var exit = await new CliApp(new GeneratorOutputTests.TemplateRunner(_root), _output).RunAsync(words, _root);
        Assert.True(exit == 0, _output.ToString());
    }

    private string? PluralOf(string entity)
    {
        using var definition = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, "src", "Octo.Tracker", "entities", entity + ".json")));
        return definition.RootElement.GetProperty("plural").GetString();
    }

    private Dictionary<string, string> Snapshot()
        => Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(_root, f), File.ReadAllText, StringComparer.Ordinal);
}
