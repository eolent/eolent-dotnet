using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Cli.Hosting;

namespace Eolent.Cli.Tests;

/// <summary>B8a, slice 2: signing in at a Console with the device flow, keeping the sign-in, renewing it, leaving it.</summary>
public sealed class LoginTests : IDisposable
{
    private const string Server = "https://console.example.test";
    private const string Authority = "https://login.example.test/tenant/v2.0";

    private readonly string _home = Path.Combine(Path.GetTempPath(), "eolent-login-" + Guid.NewGuid().ToString("N"));
    private readonly FakeNetwork _network = new();
    private readonly StringWriter _prompt = new();
    private readonly List<TimeSpan> _waits = [];
    private readonly Dictionary<string, string?> _variables = [];
    private DateTimeOffset _now = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    public void Dispose()
    {
        if (Directory.Exists(_home))
        {
            Directory.Delete(_home, recursive: true);
        }
    }

    private HostingEnvironment Environment() => new()
    {
        Http = new HttpClient(_network),
        HomeFolder = _home,
        Now = () => _now,
        Delay = (span, _) =>
        {
            _waits.Add(span);
            _now += span;
            return Task.CompletedTask;
        },
        Prompt = _prompt,
        Variable = name => _variables.GetValueOrDefault(name),
    };

    private void Provider(bool device = true)
    {
        _network.Json(Server + "/api/v1/cli/configuration", """{"authority":"https://login.example.test/tenant/v2.0","audience":"api-audience","clientId":"cli-client","scope":"openid offline_access"}""");
        _network.Json(Authority + "/.well-known/openid-configuration", device
            ? """{"token_endpoint":"https://login.example.test/token","device_authorization_endpoint":"https://login.example.test/device"}"""
            : """{"token_endpoint":"https://login.example.test/token"}""");
        _network.Json("https://login.example.test/device", """{"device_code":"dc","user_code":"ABCD-1234","verification_uri":"https://login.example.test/activate","expires_in":900,"interval":5}""");
    }

    private static string Tokens(string access = "access-1", string? refresh = "refresh-1") => JsonSerializer.Serialize(new Dictionary<string, object?> { ["access_token"] = access, ["refresh_token"] = refresh, ["expires_in"] = 3600 });

    [Fact]
    public async Task A_person_signs_in_after_two_pending_answers_and_the_sign_in_is_kept_for_them_alone()
    {
        Provider();
        _network.Sequence("https://login.example.test/token", (HttpStatusCode.BadRequest, """{"error":"authorization_pending"}"""), (HttpStatusCode.BadRequest, """{"error":"authorization_pending"}"""), (HttpStatusCode.OK, Tokens()));

        var report = await new LoginCommands(Environment()).LoginAsync(Server + "/", dryRun: false, CancellationToken.None);

        Assert.True(report.Ok, report.Error);
        Assert.Contains("ABCD-1234", _prompt.ToString(), StringComparison.Ordinal);
        Assert.Contains("https://login.example.test/activate", _prompt.ToString(), StringComparison.Ordinal);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)], _waits);
        var stored = new CredentialStore(Environment()).Find(Server)!;
        Assert.Equal(("access-1", "refresh-1", "cli-client"), (stored.AccessToken, stored.RefreshToken, stored.ClientId));
        Assert.Equal(_now.AddSeconds(3600), stored.ExpiresAt);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_home, "credentials.json")));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_home));
        }

        // The device request carries the client and the scope from the Console; the poll names the grant.
        Assert.Contains("client_id=cli-client", _network.Bodies("https://login.example.test/device").Single(), StringComparison.Ordinal);
        Assert.Contains("scope=openid+offline_access", _network.Bodies("https://login.example.test/device").Single(), StringComparison.Ordinal);
        Assert.All(_network.Bodies("https://login.example.test/token"), static b => Assert.Contains("device_code=dc", b, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_provider_may_ask_for_slower_polling_and_the_polling_slows_down()
    {
        Provider();
        _network.Sequence("https://login.example.test/token", (HttpStatusCode.BadRequest, """{"error":"slow_down"}"""), (HttpStatusCode.OK, Tokens()));
        var report = await new LoginCommands(Environment()).LoginAsync(Server, false, CancellationToken.None);
        Assert.True(report.Ok, report.Error);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)], _waits);
    }

    [Theory]
    [InlineData("access_denied", "refused")]
    [InlineData("expired_token", "ended")]
    [InlineData("invalid_client", "refused the sign-in: invalid_client")]
    public async Task A_refusal_or_an_ended_code_fails_with_what_to_do_and_stores_nothing(string error, string expected)
    {
        Provider();
        _network.Sequence("https://login.example.test/token", (HttpStatusCode.BadRequest, $$"""{"error":"{{error}}"}"""));
        var report = await new LoginCommands(Environment()).LoginAsync(Server, false, CancellationToken.None);
        Assert.False(report.Ok);
        Assert.Contains(expected, report.Error, StringComparison.Ordinal);
        Assert.Empty(new CredentialStore(Environment()).All());
        Assert.False(File.Exists(Path.Combine(_home, "credentials.json")));
    }

    [Fact]
    public async Task A_code_that_is_not_used_before_it_ends_fails_without_asking_the_provider_forever()
    {
        Provider();
        _network.Json("https://login.example.test/device", """{"device_code":"dc","user_code":"X","verification_uri":"https://login.example.test/a","expires_in":30,"interval":10}""");
        _network.Sequence("https://login.example.test/token", (HttpStatusCode.BadRequest, """{"error":"authorization_pending"}"""));
        var report = await new LoginCommands(Environment()).LoginAsync(Server, false, CancellationToken.None);
        Assert.Contains("ended", report.Error, StringComparison.Ordinal);
        Assert.True(_network.Bodies("https://login.example.test/token").Count <= 3);
    }

    [Fact]
    public async Task An_installation_that_has_not_set_the_client_and_a_provider_without_the_device_flow_each_say_so()
    {
        _network.Status(Server + "/api/v1/cli/configuration", HttpStatusCode.NotFound);
        var notYet = await new LoginCommands(Environment()).LoginAsync(Server, false, CancellationToken.None);
        Assert.Contains("does not allow the command line yet", notYet.Error, StringComparison.Ordinal);

        Provider(device: false);
        var noDevice = await new LoginCommands(Environment()).LoginAsync(Server, false, CancellationToken.None);
        Assert.Contains("device", noDevice.Error, StringComparison.Ordinal);
        Assert.Contains("EOLENT_TOKEN", noDevice.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://console.example.test")]
    [InlineData("ftp://console.example.test")]
    [InlineData("console.example.test")]
    public async Task A_token_goes_only_over_https_and_nothing_is_asked_of_another_address(string server)
    {
        var report = await new LoginCommands(Environment()).LoginAsync(server, false, CancellationToken.None);
        Assert.False(report.Ok);
        Assert.Contains("https", report.Error, StringComparison.Ordinal);
        Assert.Empty(_network.Requests);
    }

    [Fact]
    public async Task A_console_on_this_computer_may_use_http_and_a_provider_that_points_to_plain_http_is_refused()
    {
        _network.Json("http://localhost:5000/api/v1/cli/configuration", """{"authority":"http://login.example.test","audience":"a","clientId":"c","scope":"s"}""");
        var report = await new LoginCommands(Environment()).LoginAsync("http://localhost:5000", false, CancellationToken.None);
        Assert.Contains("https", report.Error, StringComparison.Ordinal);
        Assert.Single(_network.Requests);
    }

    [Fact]
    public async Task A_dry_run_asks_nobody_and_writes_nothing()
    {
        var report = await new LoginCommands(Environment()).LoginAsync(Server, dryRun: true, CancellationToken.None);
        Assert.True(report.Ok);
        Assert.All(report.Steps, static s => Assert.Equal("planned", s.Status));
        Assert.Empty(_network.Requests);
        Assert.False(Directory.Exists(_home));
    }

    [Fact]
    public async Task An_access_token_that_ends_within_a_minute_is_renewed_and_the_new_one_is_kept()
    {
        var store = new CredentialStore(Environment());
        store.Save(new StoredLogin { Server = Server, TokenEndpoint = "https://login.example.test/token", ClientId = "cli-client", AccessToken = "old", RefreshToken = "refresh-1", ExpiresAt = _now.AddSeconds(30), Scope = "openid" });
        _network.Sequence("https://login.example.test/token", (HttpStatusCode.OK, Tokens("access-2", refresh: null)));

        Assert.Equal("access-2", await store.TokenAsync(Server, CancellationToken.None));
        var kept = store.Find(Server)!;
        Assert.Equal(("access-2", "refresh-1"), (kept.AccessToken, kept.RefreshToken));
        Assert.Contains("grant_type=refresh_token", _network.Bodies("https://login.example.test/token").Single(), StringComparison.Ordinal);

        // A token that is good is used as it is, without a call.
        Assert.Equal("access-2", await store.TokenAsync(Server, CancellationToken.None));
        Assert.Single(_network.Bodies("https://login.example.test/token"));
    }

    [Fact]
    public async Task A_renewal_the_provider_refuses_and_a_missing_refresh_token_tell_the_person_to_sign_in_again()
    {
        var store = new CredentialStore(Environment());
        store.Save(new StoredLogin { Server = Server, TokenEndpoint = "https://login.example.test/token", ClientId = "c", AccessToken = "old", RefreshToken = "r", ExpiresAt = _now.AddSeconds(-5), Scope = "s" });
        _network.Sequence("https://login.example.test/token", (HttpStatusCode.BadRequest, """{"error":"invalid_grant"}"""));
        var refused = await Assert.ThrowsAsync<LoginException>(() => store.TokenAsync(Server, CancellationToken.None));
        Assert.Contains("eolent login " + Server, refused.Message, StringComparison.Ordinal);

        store.Save(new StoredLogin { Server = Server, TokenEndpoint = "https://login.example.test/token", ClientId = "c", AccessToken = "old", RefreshToken = null, ExpiresAt = _now.AddSeconds(-5), Scope = "s" });
        var none = await Assert.ThrowsAsync<LoginException>(() => store.TokenAsync(Server, CancellationToken.None));
        Assert.Contains("no refresh token", none.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_token_in_the_environment_is_used_instead_of_any_stored_sign_in_and_with_none_there_is_no_token()
    {
        var store = new CredentialStore(Environment());
        Assert.Null(await store.TokenAsync(Server, CancellationToken.None));
        _variables["EOLENT_TOKEN"] = "from-the-build-server";
        Assert.Equal("from-the-build-server", await store.TokenAsync(Server, CancellationToken.None));
        Assert.Empty(_network.Requests);
    }

    [Fact]
    public void Status_lists_the_sign_ins_and_logout_forgets_one()
    {
        var commands = new LoginCommands(Environment());
        Assert.Contains("Not signed in", commands.Status().Error, StringComparison.Ordinal);

        var store = new CredentialStore(Environment());
        store.Save(new StoredLogin { Server = Server, TokenEndpoint = "t", ClientId = "c", AccessToken = "secret-access-token", RefreshToken = "secret-refresh-token", ExpiresAt = _now.AddHours(1), Scope = "s" });
        var status = commands.Status();
        Assert.True(status.Ok);
        Assert.Equal(Server, Assert.Single(status.Steps).Target);
        Assert.DoesNotContain("secret-", JsonSerializer.Serialize(status), StringComparison.Ordinal);

        Assert.True(commands.Logout(null, dryRun: true).Ok);
        Assert.NotNull(store.Find(Server));
        Assert.True(commands.Logout(null, dryRun: false).Ok);
        Assert.Null(store.Find(Server));
        Assert.Equal("skipped", commands.Logout(Server, false).Steps.Single().Status);
    }

    [Fact]
    public void Logout_without_an_address_needs_exactly_one_sign_in()
    {
        var commands = new LoginCommands(Environment());
        Assert.Contains("Not signed in anywhere", commands.Logout(null, false).Error, StringComparison.Ordinal);
        var store = new CredentialStore(Environment());
        foreach (var server in new[] { "https://a.example.test", "https://b.example.test" })
        {
            store.Save(new StoredLogin { Server = server, ExpiresAt = _now });
        }

        var several = commands.Logout(null, false);
        Assert.False(several.Ok);
        Assert.Contains("https://a.example.test", several.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_command_line_reports_a_login_as_one_json_document_and_the_code_goes_to_the_prompt()
    {
        Provider();
        _network.Sequence("https://login.example.test/token", (HttpStatusCode.OK, Tokens()));
        var output = new StringWriter();
        var exit = await new CliApp(new NoRunner(), output, Environment()).RunAsync(["login", Server, "--json"], _home);
        Assert.Equal(0, exit);
        var report = JsonDocument.Parse(output.ToString()).RootElement;
        Assert.True(report.GetProperty("ok").GetBoolean());
        Assert.DoesNotContain("access-1", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("ABCD-1234", _prompt.ToString(), StringComparison.Ordinal);

        Assert.Equal(0, await new CliApp(new NoRunner(), new StringWriter(), Environment()).RunAsync(["login", "status", "--json"], _home));
        Assert.Equal(2, await new CliApp(new NoRunner(), new StringWriter(), Environment()).RunAsync(["login"], _home));
        Assert.Equal(0, await new CliApp(new NoRunner(), new StringWriter(), Environment()).RunAsync(["logout"], _home));
    }

    private sealed class NoRunner : IProcessRunner
    {
        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string>? environment = null)
            => throw new InvalidOperationException("The login commands start no program.");

        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory)
        {
            throw new NotImplementedException();
        }
    }

    private sealed class FakeNetwork : HttpMessageHandler
    {
        private readonly Dictionary<string, Queue<(HttpStatusCode Status, string Body)>> _answers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _last = new(StringComparer.Ordinal);
        private readonly List<(string Url, string Body)> _requests = [];

        public IReadOnlyList<(string Url, string Body)> Requests => _requests;

        public void Json(string url, string body) => Sequence(url, (HttpStatusCode.OK, body));

        public void Status(string url, HttpStatusCode status) => Sequence(url, (status, string.Empty));

        public void Sequence(string url, params (HttpStatusCode Status, string Body)[] answers)
        {
            _answers[url] = new Queue<(HttpStatusCode, string)>(answers);
            _last[url] = answers[^1];
        }

        public IReadOnlyList<string> Bodies(string url) => [.. _requests.Where(r => r.Url == url).Select(static r => r.Body)];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            _requests.Add((url, request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
            if (!_answers.TryGetValue(url, out var queue))
            {
                throw new HttpRequestException("No answer is made for " + url);
            }

            var answer = queue.Count > 1 ? queue.Dequeue() : _last[url];
            return new HttpResponseMessage(answer.Status) { Content = new StringContent(answer.Body) };
        }
    }
}
