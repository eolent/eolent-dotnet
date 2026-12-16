using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Cli.Tests;

/// <summary><c>eolent client add</c>: a module made from the template (its files, taken from the template of the repository) gets a typed client of an outside service (docs/integrations.md).</summary>
public sealed class ClientAddTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eolent-client-" + Guid.NewGuid().ToString("N"));
    private readonly NoProcesses _runner = new();
    private readonly StringWriter _output = new();

    public ClientAddTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "Acme.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"), "<Project>\n  <ItemGroup>\n    <PackageVersion Include=\"Eolent.Kernel\" Version=\"$(EolentVersion)\" />\n    <PackageVersion Include=\"Eolent.Kernel.Data\" Version=\"$(EolentVersion)\" />\n  </ItemGroup>\n</Project>\n");
        var module = Path.Combine(_root, "src", "Acme.Rates");
        Directory.CreateDirectory(Path.Combine(module, "Acme.Rates.Domain"));
        Directory.CreateDirectory(Path.Combine(module, "Acme.Rates.Application"));
        Directory.CreateDirectory(Path.Combine(_root, "tests", "Acme.Rates.Tests"));
        foreach (var (layer, files) in new[] { ("Api", new[] { ("ModuleNameModule.cs", "RatesModule.cs"), ("module.json", "module.json"), ("AppPrefix.ModuleName.Api.csproj", "Acme.Rates.Api.csproj") }), ("Infrastructure", new[] { ("AppPrefix.ModuleName.Infrastructure.csproj", "Acme.Rates.Infrastructure.csproj") }) })
        {
            var folder = Path.Combine(module, "Acme.Rates." + layer);
            Directory.CreateDirectory(folder);
            foreach (var (from, to) in files)
            {
                File.WriteAllText(Path.Combine(folder, to), Template(layer, from));
            }
        }
    }

    public void Dispose() => Directory.Delete(_root, true);

    private static string Template(string layer, string file)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "templates", "eolent-module", "content", "src", "AppPrefix.ModuleName", "AppPrefix.ModuleName." + layer, file);
            if (File.Exists(path))
            {
                return File.ReadAllText(path)
                    .Replace("AppPrefix", "Acme", StringComparison.Ordinal).Replace("ModuleName", "Rates", StringComparison.Ordinal)
                    .Replace("EntityName", "Rate", StringComparison.Ordinal).Replace("EntityPlural", "Rates", StringComparison.Ordinal)
                    .Replace("entityname", "rate", StringComparison.Ordinal).Replace("entityplural", "rates", StringComparison.Ordinal)
                    .Replace("modulekey", "rates", StringComparison.Ordinal);
            }
        }

        throw new FileNotFoundException(file);
    }

    private Task<int> RunAsync(params string[] words) => new CliApp(_runner, _output).RunAsync(words, _root);

    private string Module(string path) => Path.Combine(_root, "src", "Acme.Rates", path);

    [Fact]
    public async Task A_client_with_an_api_key_gets_its_files_registration_settings_references_and_test()
    {
        var code = await RunAsync("client", "add", "Rates", "Cnb", "--base-address", "https://api.cnb.example.com/v1/", "--auth", "key", "--header", "X-Cnb-Key");

        Assert.Equal(0, code);
        Assert.Contains("public interface ICnbClient", File.ReadAllText(Module("Acme.Rates.Application/ICnbClient.cs")), StringComparison.Ordinal);
        var client = File.ReadAllText(Module("Acme.Rates.Infrastructure/CnbClient.cs"));
        Assert.Contains("public sealed class CnbClient(HttpClient http) : ICnbClient", client, StringComparison.Ordinal);
        Assert.Contains("public const string ApiKeySetting = \"Rates.Cnb.ApiKey\";", client, StringComparison.Ordinal);
        Assert.DoesNotContain("request.Headers", client, StringComparison.Ordinal);
        Assert.DoesNotContain("ISettings", client, StringComparison.Ordinal);
        var registration = File.ReadAllText(Module("Acme.Rates.Api/RatesModule.cs"));
        Assert.Contains("o.BaseAddressSetting = CnbClient.BaseAddressSetting;", registration, StringComparison.Ordinal);
        Assert.Contains("o.Authentication = OutgoingAuthentication.ApiKeyHeader(CnbClient.ApiKeySetting, \"X-Cnb-Key\");", registration, StringComparison.Ordinal);
        Assert.Contains("using Eolent.Kernel.Http;", registration, StringComparison.Ordinal);
        Assert.Contains("using Acme.Rates.Infrastructure;", registration, StringComparison.Ordinal);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Module("Acme.Rates.Api/module.json")));
        var settings = manifest.RootElement.GetProperty("settings").EnumerateArray().ToList();
        Assert.Contains(settings, static s => s.GetProperty("name").GetString() == "Rates.Cnb.BaseAddress" && s.GetProperty("default").GetString() == "https://api.cnb.example.com/v1/");
        Assert.Contains(settings, static s => s.GetProperty("name").GetString() == "Rates.Cnb.ApiKey" && s.GetProperty("valueType").GetString() == "secret" && !s.TryGetProperty("default", out _));
        var keys = manifest.RootElement.EnumerateObject().Select(static p => p.Name).ToList();
        Assert.True(keys.IndexOf("settings") < keys.IndexOf("entities"), "the settings come before the entities");
        Assert.Contains("<PackageReference Include=\"Eolent.Kernel.Http\" />", File.ReadAllText(Module("Acme.Rates.Infrastructure/Acme.Rates.Infrastructure.csproj")), StringComparison.Ordinal);
        Assert.Contains("<PackageReference Include=\"Eolent.Kernel.Http\" />", File.ReadAllText(Module("Acme.Rates.Api/Acme.Rates.Api.csproj")), StringComparison.Ordinal);
        Assert.Contains("<PackageVersion Include=\"Eolent.Kernel.Http\" Version=\"$(EolentVersion)\" />", File.ReadAllText(Path.Combine(_root, "Directory.Packages.props")), StringComparison.Ordinal);
        var test = File.ReadAllText(Path.Combine(_root, "tests", "Acme.Rates.Tests", "CnbClientTests.cs"));
        Assert.Contains("new CnbClient(http)", test, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bearer_and_basic_are_options_of_the_registration_with_their_settings()
    {
        Assert.Equal(0, await RunAsync("client", "add", "Rates", "Octo", "--base-address", "https://api.example.com/octo/", "--auth", "bearer"));
        Assert.Equal(0, await RunAsync("client", "add", "Rates", "Bank", "--base-address", "https://bank.example.com/", "--auth", "basic"));

        var registration = File.ReadAllText(Module("Acme.Rates.Api/RatesModule.cs"));
        Assert.Contains("o.Authentication = OutgoingAuthentication.Bearer(OctoClient.ApiKeySetting);", registration, StringComparison.Ordinal);
        Assert.Contains("o.Authentication = OutgoingAuthentication.Basic(BankClient.UserSetting, BankClient.PasswordSetting);", registration, StringComparison.Ordinal);
        var bank = File.ReadAllText(Module("Acme.Rates.Infrastructure/BankClient.cs"));
        Assert.Contains("public const string UserSetting = \"Rates.Bank.User\";", bank, StringComparison.Ordinal);
        Assert.Contains("public const string PasswordSetting = \"Rates.Bank.Password\";", bank, StringComparison.Ordinal);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Module("Acme.Rates.Api/module.json")));
        var settings = manifest.RootElement.GetProperty("settings").EnumerateArray().ToDictionary(static s => s.GetProperty("name").GetString()!, static s => s.GetProperty("valueType").GetString());
        Assert.Equal("secret", settings["Rates.Octo.ApiKey"]);
        Assert.Equal("string", settings["Rates.Bank.User"]);
        Assert.Equal("secret", settings["Rates.Bank.Password"]);

        // A repeat changes nothing.
        var before = File.ReadAllText(Module("Acme.Rates.Api/RatesModule.cs"));
        Assert.Equal(0, await RunAsync("client", "add", "Rates", "Octo", "--base-address", "https://api.example.com/octo/", "--auth", "bearer"));
        Assert.Equal(before, File.ReadAllText(Module("Acme.Rates.Api/RatesModule.cs")));
    }

    [Fact]
    public async Task A_repeat_changes_nothing_and_a_client_without_auth_has_no_secret()
    {
        Assert.Equal(0, await RunAsync("client", "add", "Rates", "Ecb"));
        var files = Directory.GetFiles(_root, "*", SearchOption.AllDirectories).ToDictionary(static f => f, File.ReadAllText);

        Assert.Equal(0, await RunAsync("client", "add", "Rates", "Ecb"));

        Assert.All(files, static f => Assert.Equal(f.Value, File.ReadAllText(f.Key)));
        Assert.DoesNotContain("ISettings", File.ReadAllText(Module("Acme.Rates.Infrastructure/EcbClient.cs")), StringComparison.Ordinal);
        Assert.DoesNotContain("using System.Linq;", File.ReadAllText(Path.Combine(_root, "tests", "Acme.Rates.Tests", "EcbClientTests.cs")), StringComparison.Ordinal);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Module("Acme.Rates.Api/module.json")));
        Assert.Single(manifest.RootElement.GetProperty("settings").EnumerateArray());
    }

    [Theory]
    [InlineData("client", "add", "rates", "Cnb")]
    [InlineData("client", "add", "Rates", "Cnb", "--auth", "digest")]
    [InlineData("client", "add", "Rates", "Cnb", "--auth", "bearer", "--header", "X-Key")]
    [InlineData("client", "add", "Rates", "Cnb", "--header", "X-Key")]
    [InlineData("client", "add", "Rates", "Cnb", "--base-address", "http://api.example.com/")]
    public async Task A_wrong_command_line_is_refused_before_anything_is_written(params string[] words)
    {
        Assert.Equal(2, await RunAsync(words));
        Assert.False(File.Exists(Module("Acme.Rates.Infrastructure/CnbClient.cs")));
    }

    [Fact]
    public async Task Without_a_test_project_the_test_is_reported_as_skipped_and_named_as_a_next_step()
    {
        Directory.Delete(Path.Combine(_root, "tests"), true);

        Assert.Equal(0, await RunAsync("client", "add", "Rates", "Cnb", "--json"));

        var report = _output.ToString();
        Assert.Contains("no test project", report, StringComparison.Ordinal);
        Assert.Contains("write a test of CnbClient", report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_application_without_central_package_management_is_refused_before_anything_is_written()
    {
        File.Delete(Path.Combine(_root, "Directory.Packages.props"));

        Assert.Equal(1, await RunAsync("client", "add", "Rates", "Cnb"));

        Assert.False(File.Exists(Module("Acme.Rates.Infrastructure/CnbClient.cs")));
        Assert.DoesNotContain("Eolent.Kernel.Http", File.ReadAllText(Module("Acme.Rates.Infrastructure/Acme.Rates.Infrastructure.csproj")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Central_package_management_without_an_Eolent_package_is_refused_before_anything_is_written()
    {
        File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"), "<Project>\n  <ItemGroup>\n    <PackageVersion Include=\"Other.Package\" Version=\"1.0.0\" />\n  </ItemGroup>\n</Project>\n");

        Assert.Equal(1, await RunAsync("client", "add", "Rates", "Cnb"));

        Assert.False(File.Exists(Module("Acme.Rates.Application/ICnbClient.cs")));
        Assert.False(File.Exists(Module("Acme.Rates.Infrastructure/CnbClient.cs")));
        Assert.DoesNotContain("Eolent.Kernel.Http", File.ReadAllText(Module("Acme.Rates.Infrastructure/Acme.Rates.Infrastructure.csproj")), StringComparison.Ordinal);
        Assert.Contains("names no Eolent package", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_project_without_an_ItemGroup_is_refused_before_anything_is_written()
    {
        File.WriteAllText(Module("Acme.Rates.Api/Acme.Rates.Api.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\">\n</Project>\n");

        Assert.Equal(1, await RunAsync("client", "add", "Rates", "Cnb"));

        Assert.False(File.Exists(Module("Acme.Rates.Infrastructure/CnbClient.cs")));
        Assert.DoesNotContain("Eolent.Kernel.Http", File.ReadAllText(Module("Acme.Rates.Infrastructure/Acme.Rates.Infrastructure.csproj")), StringComparison.Ordinal);
        Assert.DoesNotContain("Eolent.Kernel.Http", File.ReadAllText(Path.Combine(_root, "Directory.Packages.props")), StringComparison.Ordinal);
        Assert.Contains("no ItemGroup", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_setting_of_the_same_name_with_another_definition_stops_the_command_before_anything_is_written()
    {
        var manifest = Module("Acme.Rates.Api/module.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
        json["settings"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["name"] = "Rates.Cnb.BaseAddress", ["valueType"] = "string", ["scope"] = "global" });
        File.WriteAllText(manifest, json.ToJsonString());

        Assert.Equal(1, await RunAsync("client", "add", "Rates", "Cnb"));

        Assert.False(File.Exists(Module("Acme.Rates.Infrastructure/CnbClient.cs")));
        Assert.Contains("another definition", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_dry_run_writes_nothing()
    {
        Assert.Equal(0, await RunAsync("client", "add", "Rates", "Cnb", "--dry-run"));
        Assert.False(File.Exists(Module("Acme.Rates.Infrastructure/CnbClient.cs")));
    }

    // client add runs no process; a call would be a mistake.
    private sealed class NoProcesses : IProcessRunner
    {
        public Task<(int ExitCode, string Output)> RunAsync(string file, System.Collections.Generic.IReadOnlyList<string> arguments, string workingDirectory) => throw new InvalidOperationException(file);

        public Task<(int ExitCode, string Output)> RunAsync(string file, System.Collections.Generic.IReadOnlyList<string> arguments, string workingDirectory, System.Collections.Generic.IReadOnlyDictionary<string, string> environment) => throw new InvalidOperationException(file);
    }
}
