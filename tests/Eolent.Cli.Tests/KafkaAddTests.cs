using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary><c>eolent add kafka</c>: the host of an application made from the template (its files taken from the template of the repository) gets the Kafka module.</summary>
public sealed class KafkaAddTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-kafka-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _output = new();

    public KafkaAddTests()
    {
        var module = Path.Combine(_root, "src", "Acme.Rates", "Acme.Rates.Api");
        Directory.CreateDirectory(module);
        Directory.CreateDirectory(Path.Combine(_root, "src", "Acme.Host"));
        File.WriteAllText(Path.Combine(_root, "Acme.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(module, "module.json"), """{ "name": "rates" }""");
        File.Copy(Template("src/AppPrefix.Host/AppPrefix.Host.csproj"), Host("Acme.Host.csproj"));
        File.WriteAllText(Host("Program.cs"), File.ReadAllText(Template("src/AppPrefix.Host/Program.cs")).Replace("AppPrefix", "Acme", StringComparison.Ordinal));
        File.WriteAllText(Host("appsettings.Development.json"), """{ "Identity": { "AutoProvision": true } }""");
        foreach (var file in new[] { "Directory.Packages.props", "THIRD-PARTY.md", "Dockerfile" })
        {
            File.Copy(Template(file), Path.Combine(_root, file));
        }
    }

    public void Dispose() => Directory.Delete(_root, true);

    private static string Template(string file)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "templates", "eolent-app", "content", file);
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new FileNotFoundException(file);
    }

    private Task<int> RunAsync() => new CliApp(new NoProcesses(), _output).RunAsync(["add", "kafka"], _root);

    private string Host(string file) => Path.Combine(_root, "src", "Acme.Host", file);

    private string Root(string file) => File.ReadAllText(Path.Combine(_root, file));

    [Fact]
    public async Task The_host_gets_the_module_the_jobs_it_needs_and_a_development_broker_and_a_repeat_changes_nothing()
    {
        Assert.Equal(0, await RunAsync());

        var program = File.ReadAllText(Host("Program.cs"));
        Assert.Contains("modules.AddModule(new KafkaModule(builder.Configuration));", program, StringComparison.Ordinal);
        Assert.Contains("using Eolent.Kafka;", program, StringComparison.Ordinal);
        Assert.Contains("builder.Services.AddEolentJobs();", program, StringComparison.Ordinal);
        Assert.Contains("<PackageReference Include=\"Eolent.Kafka\" />", File.ReadAllText(Host("Acme.Host.csproj")), StringComparison.Ordinal);
        Assert.Contains("<PackageVersion Include=\"Eolent.Kafka\" Version=\"$(EolentVersion)\" />", Root("Directory.Packages.props"), StringComparison.Ordinal);
        Assert.Contains("| Eolent.Kafka | Apache-2.0 |", Root("THIRD-PARTY.md"), StringComparison.Ordinal);
        Assert.Contains("RUN apk add --no-cache libsasl", Root("Dockerfile"), StringComparison.Ordinal);
        Assert.Contains("127.0.0.1:9092:9092", Root("compose.dev.yaml"), StringComparison.Ordinal);
        using var settings = JsonDocument.Parse(File.ReadAllText(Host("appsettings.Development.json")));
        var kafka = settings.RootElement.GetProperty("Eolent").GetProperty("Kafka");
        Assert.Equal(("localhost:9092", "events", "rates.*"), (kafka.GetProperty("Brokers").GetString(), kafka.GetProperty("TopicOut").GetString(), kafka.GetProperty("EventTypes")[0].GetString()));
        Assert.True(settings.RootElement.GetProperty("Identity").GetProperty("AutoProvision").GetBoolean());

        var after = program + Root("Dockerfile") + Root("THIRD-PARTY.md") + File.ReadAllText(Host("appsettings.Development.json"));
        Assert.Equal(0, await RunAsync());
        Assert.Equal(after, File.ReadAllText(Host("Program.cs")) + Root("Dockerfile") + Root("THIRD-PARTY.md") + File.ReadAllText(Host("appsettings.Development.json")));
    }

    [Fact]
    public async Task Settings_with_comments_are_not_rewritten()
    {
        const string Commented = "{\n  // ours\n  \"Identity\": {}\n}\n";
        File.WriteAllText(Host("appsettings.Development.json"), Commented);

        Assert.Equal(0, await RunAsync());

        Assert.Equal(Commented, File.ReadAllText(Host("appsettings.Development.json")));
    }

    // add kafka runs no process; a call would be a mistake.
    private sealed class NoProcesses : IProcessRunner
    {
        public Task<(int ExitCode, string Output)> RunAsync(string file, System.Collections.Generic.IReadOnlyList<string> arguments, string workingDirectory) => throw new InvalidOperationException(file);

        public Task<(int ExitCode, string Output)> RunAsync(string file, System.Collections.Generic.IReadOnlyList<string> arguments, string workingDirectory, System.Collections.Generic.IReadOnlyDictionary<string, string> environment) => throw new InvalidOperationException(file);
    }
}
