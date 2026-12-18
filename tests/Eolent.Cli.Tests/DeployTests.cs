using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Cli.Hosting;

namespace Eolent.Cli.Tests;

/// <summary>B8a, slice 3: packing a folder and putting it online at a Console, against a Console that answers from memory.</summary>
public sealed class DeployTests : IDisposable
{
    private const string Server = "https://console.example.test";
    private const string AppId = "0192f000-0000-7000-8000-000000000001";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "eolent-deploy-" + Guid.NewGuid().ToString("N"), "shop");
    private readonly FakeConsole _console = new();
    private readonly StringWriter _prompt = new();
    private readonly Dictionary<string, string?> _variables = new() { ["EOLENT_TOKEN"] = "token-1", ["EOLENT_SERVER"] = Server };
    private DateTimeOffset _now = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    public DeployTests()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "src", "Shop.Host"));
        File.WriteAllText(Path.Combine(_folder, "eolent.json"), """{"stack":"dotnet","eolentVersion":"0.2.0-alpha.12","name":"Shop","database":"postgresql"}""");
        File.WriteAllText(Path.Combine(_folder, "src", "Shop.Host", "Program.cs"), "// host");
    }

    public void Dispose() => Directory.Delete(Path.GetDirectoryName(_folder)!, recursive: true);

    private HostingEnvironment Environment() => new()
    {
        Http = new HttpClient(_console),
        HomeFolder = Path.Combine(Path.GetDirectoryName(_folder)!, "home"),
        Now = () => _now,
        Delay = (span, _) =>
        {
            _now += span;
            return Task.CompletedTask;
        },
        Prompt = _prompt,
        Variable = name => _variables.GetValueOrDefault(name),
        ReadSecret = _ => null,
    };

    private Task<(Report Report, int ExitCode)> Run(Action<DeployOptionsBuilder>? change = null)
    {
        var builder = new DeployOptionsBuilder { Folder = _folder };
        change?.Invoke(builder);
        return new DeployCommand(Environment()).RunAsync(builder.Build(), CancellationToken.None);
    }

    private void NewApplicationAndBuild(params string[] states)
    {
        _console.On("GET", "/api/v1/applications", HttpStatusCode.OK, """{"items":[],"nextCursor":null}""");
        _console.On("POST", "/api/v1/applications", HttpStatusCode.Created, $$"""{"id":"{{AppId}}","slug":"shop"}""");
        _console.On("POST", $"/api/v1/applications/{AppId}/uploads", HttpStatusCode.Created, """{"id":"up-1","unusedFiles":[]}""");
        _console.On("POST", $"/api/v1/applications/{AppId}/deployments", HttpStatusCode.Created, """{"id":"dep-1","release":1,"state":"Running"}""");
        if (states.Length > 0)
        {
            _console.Sequence("GET", $"/api/v1/applications/{AppId}/deployments/dep-1", [.. states.Select(static s => (HttpStatusCode.OK, s))]);
        }
    }

    private static string Running(string step) => $$"""{"state":"Running","step":"{{step}}","steps":[{"step":"{{step}}"}]}""";

    [Fact]
    public async Task A_new_application_is_created_its_source_uploaded_and_the_deployment_followed_until_it_is_online()
    {
        NewApplicationAndBuild(Running("build"), Running("migrate"), """{"state":"Succeeded","steps":[{"step":"build"},{"step":"migrate"},{"step":"start"}],"address":"https://shop.apps.example.test"}""");

        var (report, exit) = await Run();

        Assert.Equal(0, exit);
        Assert.True(report.Ok, report.Error);
        Assert.Equal("https://shop.apps.example.test", report.Data!["address"]);
        Assert.Contains(report.Steps, static s => s.Detail == "online at https://shop.apps.example.test");
        Assert.All(_console.Requests, static r => Assert.Equal("Bearer token-1", r.Authorization));

        var create = JsonNode.Parse(_console.Body("POST", "/api/v1/applications"))!;
        Assert.Equal(("shop", "Shop"), ((string?)create["slug"], (string?)create["name"]));
        Assert.NotNull(_console.Find("POST", "/api/v1/applications")!.IdempotencyKey);

        var upload = _console.Find("POST", $"/api/v1/applications/{AppId}/uploads")!;
        Assert.Equal("application/gzip", upload.ContentType);
        Assert.Equal(["eolent.json", "src/Shop.Host/Program.cs"], TarNames(upload.Bytes));

        var start = _console.Find("POST", $"/api/v1/applications/{AppId}/deployments")!;
        Assert.NotNull(start.IdempotencyKey);
        var body = JsonNode.Parse(start.Text)!;
        Assert.Equal(("up-1", false), ((string?)body["uploadId"], (bool?)body["confirmMigrations"]));

        Assert.Contains("build", _prompt.ToString(), StringComparison.Ordinal);
        Assert.Equal("shop", JsonNode.Parse(File.ReadAllText(Path.Combine(_folder, "eolent.json")))!["hosting"]!["application"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_existing_application_is_not_created_again_and_settings_and_secrets_are_added_or_changed_with_the_version_they_read()
    {
        NewApplicationAndBuild("""{"state":"Succeeded","steps":[]}""");
        _console.On("GET", "/api/v1/applications", HttpStatusCode.OK, $$"""{"items":[{"id":"{{AppId}}","slug":"shop"},{"id":"x","slug":"shop2"}]}""");
        var root = $"/api/v1/applications/{AppId}";
        _console.On("GET", root + "/settings", HttpStatusCode.OK, """{"items":[{"id":"s1","name":"Shop.Currency","value":"CZK","version":"v7"},{"id":"s2","name":"Shop.Same","value":"x","version":"v1"}]}""");
        _console.On("GET", root + "/secrets", HttpStatusCode.OK, """{"items":[{"id":"k1","name":"Shop.ApiKey","version":"v3"}]}""");
        _console.On("POST", root + "/settings", HttpStatusCode.Created, "{}");
        _console.On("PATCH", root + "/settings/s1", HttpStatusCode.OK, "{}");
        _console.On("PATCH", root + "/secrets/k1", HttpStatusCode.OK, "{}");
        _console.On("POST", root + "/secrets", HttpStatusCode.Created, "{}");
        _variables["Shop.ApiKey"] = "rotated";
        _variables["Shop.Other"] = "fresh";

        var (report, exit) = await Run(o =>
        {
            o.Settings = ["Shop.Currency=EUR", "Shop.New=1", "Shop.Same=x"];
            o.Secrets = ["Shop.ApiKey", "Shop.Other"];
        });

        Assert.True(report.Ok, report.Error);
        Assert.Equal(0, exit);
        Assert.Null(_console.Find("POST", "/api/v1/applications"));
        Assert.Equal("\"v7\"", _console.Find("PATCH", root + "/settings/s1")!.IfMatch);
        Assert.Equal("EUR", (string?)JsonNode.Parse(_console.Body("PATCH", root + "/settings/s1"))!["value"]);
        Assert.Equal("application/merge-patch+json", _console.Find("PATCH", root + "/settings/s1")!.ContentType);
        Assert.Equal("\"v3\"", _console.Find("PATCH", root + "/secrets/k1")!.IfMatch);
        Assert.Equal("Shop.New", (string?)JsonNode.Parse(_console.Body("POST", root + "/settings"))!["name"]);
        Assert.Equal("fresh", (string?)JsonNode.Parse(_console.Body("POST", root + "/secrets"))!["value"]);
        Assert.Contains(report.Steps, static s => s.Target == "setting Shop.Same" && s.Status == "skipped");
        Assert.DoesNotContain("rotated", System.Text.Json.JsonSerializer.Serialize(report), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Settings_the_application_needs_are_named_and_the_command_says_how_to_give_them()
    {
        NewApplicationAndBuild();
        _console.On("POST", $"/api/v1/applications/{AppId}/deployments", HttpStatusCode.Conflict, """{"code":"Applications.Deployments.SettingsMissing","title":"Settings are missing","names":"Shop.Currency, Shop.Region"}""");

        var (report, exit) = await Run();

        Assert.Equal(1, exit);
        Assert.False(report.Ok);
        Assert.Contains("Shop.Currency, Shop.Region", report.Error, StringComparison.Ordinal);
        Assert.Contains("--set NAME=value", report.Error, StringComparison.Ordinal);
        Assert.Equal("Applications.Deployments.SettingsMissing", report.Data!["failureCode"]);
    }

    [Fact]
    public async Task A_failed_build_reports_the_step_the_code_and_the_end_of_the_log_for_an_agent_to_read()
    {
        NewApplicationAndBuild(Running("build"), """{"state":"Failed","step":"build","failureCode":"Operator.Build.Failed","logTail":"error CS1002: ; expected","restoredPrevious":false,"steps":[{"step":"build"}]}""");

        var (report, exit) = await Run();

        Assert.Equal(1, exit);
        Assert.False(report.Ok);
        Assert.Equal(("build", "Operator.Build.Failed", "error CS1002: ; expected"), (report.Data!["step"], report.Data["failureCode"], report.Data["logTail"]));
        Assert.Contains("error CS1002", report.Steps[^1].Detail, StringComparison.Ordinal);
        Assert.Contains("run `eolent deploy` again", report.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_deployment_that_restores_the_previous_release_says_so()
    {
        NewApplicationAndBuild("""{"state":"Failed","step":"health","failureCode":"Operator.Health.Failed","restoredPrevious":true,"steps":[]}""");
        var (report, _) = await Run();
        Assert.Contains("the previous release is running again", report.Steps[^1].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_deployment_that_takes_longer_than_the_time_allowed_is_left_running_and_the_command_says_so()
    {
        NewApplicationAndBuild(Running("build"));
        var (report, exit) = await Run(o => o.Timeout = TimeSpan.FromMinutes(1));
        Assert.Equal(1, exit);
        Assert.Contains("not stopped", report.Error, StringComparison.Ordinal);
        Assert.Equal("dep-1", report.Data!["deploymentId"]);
    }

    [Fact]
    public async Task No_wait_ends_with_the_deployments_id()
    {
        NewApplicationAndBuild();
        var (report, exit) = await Run(o => o.NoWait = true);
        Assert.Equal(0, exit);
        Assert.Equal("dep-1", report.Data!["deploymentId"]);
        Assert.Null(_console.Find("GET", $"/api/v1/applications/{AppId}/deployments/dep-1"));
    }

    [Fact]
    public async Task The_application_is_not_created_when_the_person_said_not_to()
    {
        NewApplicationAndBuild();
        var (report, exit) = await Run(o => o.NoCreate = true);
        Assert.Equal(1, exit);
        Assert.Contains("--no-create", report.Error, StringComparison.Ordinal);
        Assert.Null(_console.Find("POST", "/api/v1/applications"));
    }

    [Fact]
    public async Task The_name_of_an_application_is_never_made_up()
    {
        var bad = Path.Combine(Path.GetDirectoryName(_folder)!, "My Shop 2");
        Directory.CreateDirectory(bad);
        File.WriteAllText(Path.Combine(bad, "eolent.json"), "{}");
        var (report, exit) = await new DeployCommand(Environment()).RunAsync(new DeployOptions { Folder = bad }, CancellationToken.None);
        Assert.Equal(2, exit);
        Assert.Contains("--app", report.Error, StringComparison.Ordinal);
        Assert.Empty(_console.Requests);

        foreach (var app in new[] { "Shop", "1shop", "shop-", "console", "xn--shop", "a" })
        {
            Assert.Equal(2, (await Run(o => o.App = app)).ExitCode);
        }

        // eolent.json's own entry is used before the folder.
        File.WriteAllText(Path.Combine(_folder, "eolent.json"), """{"stack":"dotnet","hosting":{"application":"named"}}""");
        NewApplicationAndBuild("""{"state":"Succeeded","steps":[]}""");
        await Run();
        Assert.Equal("named", (string?)JsonNode.Parse(_console.Body("POST", "/api/v1/applications"))!["slug"]);
    }

    [Fact]
    public async Task Without_a_sign_in_or_with_a_refused_token_the_exit_code_is_three()
    {
        _variables.Remove("EOLENT_TOKEN");
        _variables.Remove("EOLENT_SERVER");
        var (none, noneExit) = await Run();
        Assert.Equal(3, noneExit);
        Assert.Contains("eolent login", none.Error, StringComparison.Ordinal);

        _variables["EOLENT_TOKEN"] = "bad";
        Assert.Equal(2, (await Run()).ExitCode);

        _variables["EOLENT_SERVER"] = Server;
        _console.On("GET", "/api/v1/applications", HttpStatusCode.Unauthorized, """{"code":"Eolent.Unauthenticated"}""");
        Assert.Equal(3, (await Run()).ExitCode);
        _console.On("GET", "/api/v1/applications", HttpStatusCode.Forbidden, """{"code":"Eolent.Forbidden"}""");
        Assert.Equal(3, (await Run()).ExitCode);
    }

    [Fact]
    public async Task A_token_goes_only_over_https()
    {
        _variables["EOLENT_SERVER"] = "http://console.example.test";
        var (report, exit) = await Run();
        Assert.Equal(2, exit);
        Assert.Contains("https", report.Error, StringComparison.Ordinal);
        Assert.Empty(_console.Requests);
    }

    [Fact]
    public async Task A_dry_run_packs_and_names_what_is_left_out_but_asks_the_console_nothing()
    {
        File.WriteAllText(Path.Combine(_folder, ".env"), "SECRET=1");
        Directory.CreateDirectory(Path.Combine(_folder, "node_modules", "x"));
        File.WriteAllText(Path.Combine(_folder, "node_modules", "x", "i.js"), "1");
        var (report, exit) = await Run(o => o.DryRun = true);
        Assert.Equal(0, exit);
        Assert.True(report.DryRun);
        Assert.Empty(_console.Requests);
        var pack = report.Steps[0].Detail!;
        Assert.Contains(".env: an environment file", pack, StringComparison.Ordinal);
        Assert.Contains("node_modules/", pack, StringComparison.Ordinal);
    }

    [Fact]
    public void The_packer_leaves_out_secrets_and_what_is_built_and_packs_the_same_bytes_every_time()
    {
        foreach (var path in new[] { ".git/config", "bin/x.dll", "obj/y.dll", ".vs/a", ".idea/b", "web/dist/app.js", "deploy/.env", "deploy/backups/d.sql", "k.pem", "k.key", "a.sqlite", "a.db", "run.log", "Shop.csproj.user", "._Program.cs", ".DS_Store", ".env.local", "web/package.json", "deploy/.env.example" })
        {
            Directory.CreateDirectory(Path.Combine(_folder, Path.GetDirectoryName(path)!));
            File.WriteAllText(Path.Combine(_folder, path), "x");
        }

        var big = Path.Combine(_folder, "data.bin");
        File.WriteAllBytes(big, new byte[(21 * 1024 * 1024)]);

        var first = SourcePacker.Pack(_folder, includeLarge: false);
        Assert.Equal(["deploy/.env.example", "eolent.json", "src/Shop.Host/Program.cs", "web/package.json"], TarNames(first.Archive));
        Assert.Equal(4, first.Files);
        Assert.Contains(first.Left, static l => l.StartsWith("data.bin: larger than 20 MB", StringComparison.Ordinal));
        Assert.Contains(first.Left, static l => l.StartsWith("web/dist/", StringComparison.Ordinal));
        Assert.Equal(first.Archive, SourcePacker.Pack(_folder, includeLarge: false).Archive);

        // The extended header of a Pax entry has the time of the run unless it is fixed: a repeat a second later must give the same bytes too.
        Thread.Sleep(1100);
        Assert.Equal(first.Archive, SourcePacker.Pack(_folder, includeLarge: false).Archive);

        // A header named after the process (PaxHeaders.<process id>) is what made two runs of the command differ.
        Assert.DoesNotContain("PaxHeaders", System.Text.Encoding.Latin1.GetString(Gunzip(first.Archive)), StringComparison.Ordinal);

        // A long path still has its name whole.
        var deep = string.Join('/', Enumerable.Repeat("a-long-folder-name", 8)) + "/File.cs";
        Directory.CreateDirectory(Path.Combine(_folder, Path.GetDirectoryName(deep)!));
        File.WriteAllText(Path.Combine(_folder, deep), "x");
        Assert.Contains(deep, TarNames(SourcePacker.Pack(_folder, includeLarge: false).Archive));
        Assert.Contains("data.bin", TarNames(SourcePacker.Pack(_folder, includeLarge: true).Archive));
    }

    [Fact]
    public void An_answer_of_the_Console_reads_with_its_title_unless_the_detail_says_it_already()
    {
        var plain = new ConsoleAnswer(HttpStatusCode.BadRequest, JsonDocument.Parse("""{"title":"The application has no migration","detail":"Add one with 'eolent migrations add Initial'."}""").RootElement);
        Assert.Equal("The application has no migration: Add one with 'eolent migrations add Initial'. (400)", plain.Message);
        var repeated = new ConsoleAnswer(HttpStatusCode.BadRequest, JsonDocument.Parse("""{"title":"Not supported","detail":"Not supported here."}""").RootElement);
        Assert.Equal("Not supported here. (400)", repeated.Message);
        Assert.Equal("The title (404)", new ConsoleAnswer(HttpStatusCode.NotFound, JsonDocument.Parse("""{"title":"The title"}""").RootElement).Message);
    }

    private static byte[] Gunzip(byte[] archive)
    {
        using var gzip = new GZipStream(new MemoryStream(archive), CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    [Fact]
    public async Task The_command_line_runs_deploy_with_its_options_and_one_json_report_and_refuses_a_wrong_one()
    {
        NewApplicationAndBuild("""{"state":"Succeeded","steps":[],"address":"https://shop.apps.example.test"}""");
        var output = new StringWriter();
        var exit = await new CliApp(new NoRunner(), output, Environment()).RunAsync(["deploy", "--json", "--timeout", "5"], _folder);
        Assert.Equal(0, exit);
        Assert.Equal("https://shop.apps.example.test", JsonDocument.Parse(output.ToString()).RootElement.GetProperty("data").GetProperty("address").GetString());

        Assert.Equal(2, await new CliApp(new NoRunner(), new StringWriter(), Environment()).RunAsync(["deploy", "--bogus"], _folder));
        Assert.Equal(2, await new CliApp(new NoRunner(), new StringWriter(), Environment()).RunAsync(["deploy", "--timeout", "soon"], _folder));
        Assert.Equal(2, await new CliApp(new NoRunner(), new StringWriter(), Environment()).RunAsync(["deploy", "one", "two"], _folder));
    }

    private static string[] TarNames(byte[] archive)
    {
        using var gzip = new GZipStream(new MemoryStream(archive), CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        var names = new List<string>();
        while (tar.GetNextEntry() is { } entry)
        {
            names.Add(entry.Name);
        }

        return [.. names];
    }

    private sealed class DeployOptionsBuilder
    {
        public required string Folder { get; init; }

        public string? App { get; set; }

        public IReadOnlyList<string> Settings { get; set; } = [];

        public IReadOnlyList<string> Secrets { get; set; } = [];

        public bool NoWait { get; set; }

        public bool NoCreate { get; set; }

        public bool DryRun { get; set; }

        public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(30);

        public DeployOptions Build() => new() { Folder = Folder, App = App, Settings = Settings, Secrets = Secrets, NoWait = NoWait, NoCreate = NoCreate, DryRun = DryRun, Timeout = Timeout };
    }

    private sealed class NoRunner : IProcessRunner
    {
        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string>? environment = null)
            => throw new InvalidOperationException("The deploy command starts no program.");

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory)
        {
            throw new NotImplementedException();
        }
    }

    private sealed record Seen(string Method, string Path, string Authorization, string? IdempotencyKey, string? IfMatch, string? ContentType, byte[] Bytes)
    {
        public string Text => System.Text.Encoding.UTF8.GetString(Bytes);
    }

    private sealed class FakeConsole : HttpMessageHandler
    {
        private readonly Dictionary<string, Queue<(HttpStatusCode, string)>> _answers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (HttpStatusCode, string)> _last = new(StringComparer.Ordinal);
        private readonly List<Seen> _seen = [];

        public IReadOnlyList<Seen> Requests => _seen;

        public void On(string method, string path, HttpStatusCode status, string body) => Sequence(method, path, [(status, body)]);

        public void Sequence(string method, string path, params (HttpStatusCode, string)[] answers)
        {
            _answers[method + " " + path] = new Queue<(HttpStatusCode, string)>(answers);
            _last[method + " " + path] = answers[^1];
        }

        public Seen? Find(string method, string path) => _seen.FirstOrDefault(r => r.Method == method && r.Path == path);

        public string Body(string method, string path) => Find(method, path)!.Text;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var bytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            _seen.Add(new Seen(request.Method.Method, path, request.Headers.Authorization?.ToString() ?? string.Empty, request.Headers.TryGetValues("Idempotency-Key", out var key) ? key.Single() : null, request.Headers.TryGetValues("If-Match", out var match) ? match.Single() : null, request.Content?.Headers.ContentType?.MediaType, bytes));
            var id = request.Method.Method + " " + path;
            if (!_answers.TryGetValue(id, out var queue))
            {
                throw new HttpRequestException("No answer is made for " + id);
            }

            var (status, body) = queue.Count > 1 ? queue.Dequeue() : _last[id];
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }
}
