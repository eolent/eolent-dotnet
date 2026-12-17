using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outgoing;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace Eolent.Kernel.Http.Tests;

/// <summary>
/// The four kinds of an outgoing failure, the caller's own cancellation, and the optional and conditional headers, against a stub server on loopback: the real connection, the real pipeline and
/// the real headers on the wire.
/// </summary>
public sealed class OutgoingFailureTests
{
    private static readonly Guid TenantA = Guid.Parse("0c7d2e4f-0000-4000-8000-00000000000a");
    private static readonly Guid TenantB = Guid.Parse("0c7d2e4f-0000-4000-8000-00000000000b");

    /// <summary>
    /// A stub HTTP/1.1 server on loopback: it reads the head of each request, records it and answers with the script's text. The script returns <see cref="Close"/> to close the connection
    /// without answering, <see cref="Hang"/> to answer never. With <c>waitForClose</c> it keeps the connection after an answer until the client closes it, and records when
    /// (<see cref="Closed"/>).
    /// </summary>
    private sealed class StubServer : IAsyncDisposable
    {
        public const string Close = "close";
        public const string Hang = "hang";

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Func<string, string> _answer;
        private readonly Task _loop;
        private readonly bool _waitForClose;

        public StubServer(Func<string, string> answer, bool waitForClose = false)
        {
            _answer = answer;
            _waitForClose = waitForClose;
            _listener.Start();
            _loop = Task.Run(AcceptAsync);
        }

        public ConcurrentQueue<string> Requests { get; } = new();

        public ConcurrentQueue<long> Arrived { get; } = new();

        public ConcurrentQueue<long> Closed { get; } = new();

        public string Address => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/supplier";

        public static string Status(int status, string body = "")
            => $"HTTP/1.1 {status} Status\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";

        // The value of a header in the head of a recorded request, null when the request did not carry it.
        public static string? Header(string request, string name)
            => request.Split("\r\n").Skip(1).Select(static l => l.Split(':', 2)).Where(p => p.Length == 2 && p[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)).Select(static p => p[1].Trim()).FirstOrDefault();

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                Socket socket;
                try
                {
                    socket = await _listener.AcceptSocketAsync(_stop.Token);
                }
                catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }

                _ = Task.Run(() => ServeAsync(socket));
            }
        }

        private async Task ServeAsync(Socket socket)
        {
            using (socket)
            {
                try
                {
                    var head = new StringBuilder();
                    var buffer = new byte[4096];
                    while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await socket.ReceiveAsync(buffer, SocketFlags.None, _stop.Token);
                        if (read == 0)
                        {
                            return;
                        }

                        head.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }

                    var request = head.ToString();
                    Requests.Enqueue(request);
                    Arrived.Enqueue(System.Diagnostics.Stopwatch.GetTimestamp());
                    var answer = _answer(request);
                    if (answer == Hang)
                    {
                        await Task.Delay(Timeout.Infinite, _stop.Token);
                    }
                    else if (answer != Close)
                    {
                        await socket.SendAsync(Encoding.UTF8.GetBytes(answer), SocketFlags.None, _stop.Token);
                        if (_waitForClose)
                        {
                            try
                            {
                                while (await socket.ReceiveAsync(buffer, SocketFlags.None, _stop.Token) > 0)
                                {
                                }
                            }
                            catch (SocketException)
                            {
                                // a reset
                            }

                            Closed.Enqueue(System.Diagnostics.Stopwatch.GetTimestamp());
                        }
                    }
                }
                catch (Exception exception) when (exception is OperationCanceledException or SocketException)
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _stop.Dispose();
        }
    }

    private sealed class Supplier : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(
            """
            { "manifestVersion": "0.2", "name": "supplier", "version": "0.1.0", "settings": [
              { "name": "Supplier.Api.BaseAddress", "valueType": "string", "scope": "tenant" },
              { "name": "Supplier.Api.Token", "valueType": "string", "scope": "tenant" },
              { "name": "Supplier.Api.Capabilities", "valueType": "string", "scope": "tenant" },
              { "name": "Supplier.Api.TestMode", "valueType": "boolean", "scope": "tenant", "default": false }
            ] }
            """,
            "supplier",
            options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    /// <summary>A settings store whose reads fail with the exception the test gives.</summary>
    private sealed class FailingStore(Func<Exception> failure) : ISettingStore
    {
        public Task<System.Text.Json.JsonElement?> GetAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, CancellationToken cancellationToken) => throw failure();

        public Task SetAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, System.Text.Json.JsonElement value, CancellationToken cancellationToken) => throw failure();

        public Task RemoveAsync(string name, SettingLevel level, Guid? tenantId, Guid? userId, CancellationToken cancellationToken) => throw failure();
    }

    private static ServiceProvider Host(Action<EolentHttpClientOptions> configure, ISettingStore? store = null, bool clientFirst = false)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(new EolentHttpClientTests.Environment(Environments.Development));
        void Client() => services.AddEolentHttpClient<EolentHttpClientTests.IRates, EolentHttpClientTests.Rates>("Supplier.Api", o =>
        {
            o.BaseAddressSetting = "Supplier.Api.BaseAddress";
            o.MaxRetries = 0;
            configure(o);
        });

        if (clientFirst)
        {
            Client();
        }

        services.AddEolent(b => b.AddModule(new Supplier()));
        services.AddSingleton(store ?? new InMemorySettingStore());
        services.AddSingleton<ITenantContext, AmbientTenantContext>();
        services.AddEolentSettings();
        if (!clientFirst)
        {
            Client();
        }

        return services.BuildServiceProvider();
    }

    private static async Task SetAsync(ServiceProvider provider, string name, object value, Guid? tenant = null)
    {
        await using var scope = provider.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettings>();
        await (tenant is { } id
            ? settings.SetAsync(name, SettingLevel.Tenant, value, new SettingContext(id, null))
            : settings.SetAsync(name, SettingLevel.Global, value, SettingContext.Global));
    }

    private static HttpClient Client(ServiceProvider provider) => provider.GetRequiredService<EolentHttpClientTests.IRates>().Http;

    private static async Task<HttpStatusCode> GetAsync(ServiceProvider provider, Guid? tenant = null, CancellationToken cancellationToken = default)
    {
        using var _ = AmbientTenantContext.Use(tenant);
        using var response = await Client(provider).GetAsync("products", cancellationToken);
        return response.StatusCode;
    }

    [Fact]
    public async Task Without_a_base_address_or_a_credential_the_kind_is_NotConfigured_and_nothing_is_sent()
    {
        await using var server = new StubServer(static _ => StubServer.Status(200));
        await using var provider = Host(static o => o.Authentication = OutgoingAuthentication.Bearer("Supplier.Api.Token"));

        var noAddress = await Assert.ThrowsAsync<OutgoingCallException>(() => GetAsync(provider));
        Assert.Equal(OutgoingCallFailureKind.NotConfigured, noAddress.Kind);
        Assert.Contains("Supplier.Api.BaseAddress", noAddress.Message, StringComparison.Ordinal);

        await SetAsync(provider, "Supplier.Api.BaseAddress", server.Address);
        OutgoingCallException noCredential = await Assert.ThrowsAsync<OutgoingCredentialMissingException>(() => GetAsync(provider));
        Assert.Equal(OutgoingCallFailureKind.NotConfigured, noCredential.Kind);
        Assert.Equal("Supplier.Api", noCredential.Client);

        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task A_client_without_any_base_address_is_NotConfigured_for_a_relative_path()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEolentHttpClient<EolentHttpClientTests.IRates, EolentHttpClientTests.Rates>("Supplier.Bare");
        await using var provider = services.BuildServiceProvider();

        var error = await Assert.ThrowsAsync<OutgoingCallException>(() => Client(provider).GetAsync("products"));

        Assert.Equal(OutgoingCallFailureKind.NotConfigured, error.Kind);
    }

    [Fact]
    public async Task The_former_exceptions_are_still_caught_by_their_own_types_and_carry_the_kind()
    {
        await using var provider = Host(static o => o.Authentication = OutgoingAuthentication.Bearer("Supplier.Api.Token"));
        await SetAsync(provider, "Supplier.Api.BaseAddress", "https://supplier.example.test/");

        var missing = await Assert.ThrowsAsync<OutgoingCredentialMissingException>(() => GetAsync(provider));
        Assert.Equal(("Supplier.Api", "Supplier.Api.Token", OutgoingCallFailureKind.NotConfigured), (missing.Client, missing.Setting, missing.Kind));

        var refused = new OutgoingAddressRefusedException("not allowed");
        Assert.Equal(OutgoingCallFailureKind.NotConfigured, refused.Kind);
        Assert.IsAssignableFrom<HttpRequestException>(refused);
        Assert.IsAssignableFrom<OutgoingCallException>(new OutgoingCredentialMissingException("Supplier.Api", "Supplier.Api.Token"));
    }

    [Fact]
    public async Task An_open_circuit_is_CircuitOpen_and_the_server_gets_nothing_more()
    {
        await using var server = new StubServer(static _ => StubServer.Status(500));
        await using var provider = Host(static o =>
        {
            o.BreakMinimumCalls = 2;
            o.BreakDuration = TimeSpan.FromMinutes(1);
        });
        await SetAsync(provider, "Supplier.Api.BaseAddress", server.Address);

        for (var i = 0; i < 4; i++)
        {
            try
            {
                await GetAsync(provider);
            }
            catch (OutgoingCallException open) when (open.Kind == OutgoingCallFailureKind.CircuitOpen)
            {
                break;
            }
        }

        var before = server.Requests.Count;
        var error = await Assert.ThrowsAsync<OutgoingCallException>(() => GetAsync(provider));

        Assert.Equal(OutgoingCallFailureKind.CircuitOpen, error.Kind);
        Assert.IsAssignableFrom<BrokenCircuitException>(error.InnerException);
        Assert.Equal(before, server.Requests.Count);
    }

    // A client that retries and whose circuit opens on the second failed attempt, so it opens between the retries of one call.
    private static void Touchy(EolentHttpClientOptions o)
    {
        o.MaxRetries = 2;
        o.RetryDelay = TimeSpan.FromMilliseconds(10);
        o.BreakMinimumCalls = 2;
        o.BreakDuration = TimeSpan.FromMinutes(1);
    }

    [Fact]
    public async Task A_circuit_that_opens_after_an_attempts_5xx_returns_that_answer_never_CircuitOpen()
    {
        const string Body = """{"error":"BUSY"}""";
        await using var server = new StubServer(static _ => StubServer.Status(503, Body));
        await using var provider = Host(Touchy);
        await SetAsync(provider, "Supplier.Api.BaseAddress", server.Address);

        using var response = await Client(provider).GetAsync("products");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var error = await Assert.ThrowsAsync<OutgoingCallException>(() => response.EnsureSuccessOrThrowAsync());
        Assert.Equal(OutgoingCallFailureKind.Refused, error.Kind);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.Equal(Body, error.ResponseBody);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task A_kept_answer_cut_at_the_limit_keeps_the_services_own_length()
    {
        const int Declared = (1024 * 1024) + 10;
        await using var server = new StubServer(static _ => StubServer.Status(503, new string('x', Declared)));
        await using var provider = Host(Touchy);
        await SetAsync(provider, "Supplier.Api.BaseAddress", server.Address);

        // The breaker refuses the second attempt, so the first attempt's kept answer is the one returned.
        using var response = await Client(provider).GetAsync("products");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1024 * 1024, (await response.Content.ReadAsByteArrayAsync()).Length);
        Assert.Equal(Declared, response.Content.Headers.ContentLength);
    }

    [Fact]
    public async Task A_kept_answer_within_the_limit_keeps_its_whole_body_and_length()
    {
        const string Body = """{"error":"BUSY"}""";
        await using var server = new StubServer(static _ => StubServer.Status(503, Body));
        await using var provider = Host(Touchy);
        await SetAsync(provider, "Supplier.Api.BaseAddress", server.Address);

        using var response = await Client(provider).GetAsync("products");

        Assert.Equal(Body, await response.Content.ReadAsStringAsync());
        Assert.Equal(Body.Length, response.Content.Headers.ContentLength);
    }

    [Fact]
    public async Task A_kept_answer_releases_its_connection_before_the_wait_for_the_next_attempt()
    {
        await using var server = new StubServer(static _ => StubServer.Status(503, """{"error":"BUSY"}"""), waitForClose: true);
        await using var provider = Host(static o =>
        {
            o.MaxRetries = 1;
            o.RetryDelay = TimeSpan.FromMilliseconds(300);
        });
        await SetAsync(provider, "Supplier.Api.BaseAddress", server.Address);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, await GetAsync(provider));

        // The first connection was closed before the second attempt was sent, not held through the wait until the call ended.
        Assert.Equal(2, server.Arrived.Count);
        Assert.True(server.Closed.TryPeek(out var firstClosed));
        Assert.True(firstClosed < server.Arrived.ToArray()[1]);
    }

    [Fact]
    public async Task A_kept_answer_whose_body_stalls_is_read_no_longer_than_the_attempt_timeout()
    {
        // The head of a 503 arrives, then its body stops after a few bytes and the connection stays open.
        await using var server = new StubServer(static _ => "HTTP/1.1 503 Status\r\nContent-Type: application/json\r\nContent-Length: 1000\r\n\r\n{\"err", waitForClose: true);
        await using var provider = Host(static o =>
        {
            o.MaxRetries = 1;
            o.RetryDelay = TimeSpan.FromMilliseconds(50);
            o.AttemptTimeout = TimeSpan.FromMilliseconds(300);
            o.TotalTimeout = TimeSpan.FromSeconds(20);
        });
        await SetAsync(provider, "Supplier.Api.BaseAddress", server.Address);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        // The last attempt's answer is returned at its head: only the kept one's body is read by the kernel.
        using (AmbientTenantContext.Use(null))
        using (var response = await Client(provider).GetAsync("products", HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }

        // The second attempt was sent after the kept body's read gave up, not after the total timeout.
        Assert.Equal(2, server.Arrived.Count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task A_circuit_that_opens_after_an_attempts_timeout_is_NoAnswer_never_CircuitOpen()
    {
        await using var server = new StubServer(static _ => StubServer.Hang);
        await using var provider = Host(static o =>
        {
            Touchy(o);
            o.AttemptTimeout = TimeSpan.FromMilliseconds(300);
        });
        await SetAsync(provider, "Supplier.Api.BaseAddress", server.Address);

        var error = await Assert.ThrowsAsync<OutgoingCallException>(() => GetAsync(provider));

        Assert.Equal(OutgoingCallFailureKind.NoAnswer, error.Kind);
        Assert.IsType<TimeoutRejectedException>(error.InnerException);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task A_circuit_already_open_before_the_call_is_CircuitOpen_and_the_server_gets_no_request()
    {
        await using var server = new StubServer(static _ => StubServer.Status(500));
        await using var provider = Host(Touchy);
        await SetAsync(provider, "Supplier.Api.BaseAddress", server.Address);
        Assert.Equal(HttpStatusCode.InternalServerError, await GetAsync(provider));
        var before = server.Requests.Count;

        var error = await Assert.ThrowsAsync<OutgoingCallException>(() => GetAsync(provider));

        Assert.Equal(OutgoingCallFailureKind.CircuitOpen, error.Kind);
        Assert.IsAssignableFrom<BrokenCircuitException>(error.InnerException);
        Assert.Equal(before, server.Requests.Count);
    }

    [Fact]
    public async Task A_server_that_does_not_answer_in_time_is_NoAnswer_after_the_request_left()
    {
        await using var server = new StubServer(static _ => StubServer.Hang);
        await using var provider = Host(static o =>
        {
            o.AttemptTimeout = TimeSpan.FromMilliseconds(300);
            o.TotalTimeout = TimeSpan.FromMilliseconds(300);
        });
        await SetAsync(provider, "Supplier.Api.BaseAddress", server.Address);

        var error = await Assert.ThrowsAsync<OutgoingCallException>(() => GetAsync(provider));

        Assert.Equal(OutgoingCallFailureKind.NoAnswer, error.Kind);
        Assert.IsType<TimeoutRejectedException>(error.InnerException);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task A_connection_lost_after_the_request_left_is_NoAnswer_with_the_connection_error_inside()
    {
        await using var server = new StubServer(static _ => StubServer.Close);
        await using var provider = Host(static _ => { });
        await SetAsync(provider, "Supplier.Api.BaseAddress", server.Address);

        var error = await Assert.ThrowsAsync<OutgoingCallException>(() => GetAsync(provider));

        Assert.Equal(OutgoingCallFailureKind.NoAnswer, error.Kind);
        var inner = Assert.IsAssignableFrom<HttpRequestException>(error.InnerException);
        Assert.IsNotType<OutgoingCallException>(inner);
        Assert.Equal(inner.HttpRequestError, error.HttpRequestError);

        // The request left (the connection itself may send it again on a new connection when the first closes before any byte of an answer).
        Assert.NotEmpty(server.Requests);
    }

    [Fact]
    public async Task A_refusal_is_returned_as_the_answer_and_EnsureSuccessOrThrowAsync_makes_it_Refused_with_status_and_body()
    {
        const string Body = """{"error":"UNAVAILABILITY_ID_INVALID","message":"The hold expired"}""";
        await using var server = new StubServer(static _ => StubServer.Status(409, Body));
        await using var provider = Host(static _ => { });
        await SetAsync(provider, "Supplier.Api.BaseAddress", server.Address);

        using var response = await Client(provider).PostAsync("bookings?token=query-secret", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await Assert.ThrowsAsync<OutgoingCallException>(() => response.EnsureSuccessOrThrowAsync());

        Assert.Equal(OutgoingCallFailureKind.Refused, error.Kind);
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        Assert.Equal(Body, error.ResponseBody);
        Assert.Equal("Supplier.Api", error.Client);
        Assert.Contains("POST /supplier/bookings", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("query-secret", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("UNAVAILABILITY", error.Message, StringComparison.Ordinal);

        using var ok = new HttpResponseMessage(HttpStatusCode.OK);
        Assert.Same(ok, await ok.EnsureSuccessOrThrowAsync());
    }

    [Fact]
    public async Task The_callers_own_cancellation_stays_a_cancellation()
    {
        await using var server = new StubServer(static _ => StubServer.Hang);
        await using var provider = Host(static _ => { });
        await SetAsync(provider, "Supplier.Api.BaseAddress", server.Address);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GetAsync(provider, cancellationToken: cancel.Token));

        Assert.True(cancel.IsCancellationRequested);
        Assert.IsNotType<OutgoingCallException>(error.InnerException);
    }

    [Fact]
    public async Task An_optional_header_without_a_value_is_sent_empty_and_with_its_value_once_it_is_set()
    {
        await using var server = new StubServer(static _ => StubServer.Status(200));
        await using var provider = Host(static o => o.OptionalHeaderSettings["Octo-Capabilities"] = "Supplier.Api.Capabilities");
        await SetAsync(provider, "Supplier.Api.BaseAddress", server.Address);

        Assert.Equal(HttpStatusCode.OK, await GetAsync(provider, TenantA));
        await SetAsync(provider, "Supplier.Api.Capabilities", "octo/pricing", TenantA);
        Assert.Equal(HttpStatusCode.OK, await GetAsync(provider, TenantA));

        var requests = server.Requests.ToArray();
        Assert.Equal(string.Empty, StubServer.Header(requests[0], "Octo-Capabilities"));
        Assert.Equal("octo/pricing", StubServer.Header(requests[1], "Octo-Capabilities"));
    }

    [Fact]
    public async Task A_conditional_header_is_sent_only_while_its_setting_is_true_for_the_tenant_of_the_call()
    {
        await using var server = new StubServer(static _ => StubServer.Status(200));
        await using var provider = Host(static o => o.ConditionalHeaders.Add(new ConditionalHeader("Octo-Env", "test", "Supplier.Api.TestMode")));
        await SetAsync(provider, "Supplier.Api.BaseAddress", server.Address);
        await SetAsync(provider, "Supplier.Api.TestMode", true, TenantA);

        await GetAsync(provider, TenantA);
        await GetAsync(provider, TenantB);
        await SetAsync(provider, "Supplier.Api.TestMode", false, TenantA);
        await GetAsync(provider, TenantA);

        Assert.Equal(["test", null, null], server.Requests.Select(static r => StubServer.Header(r, "Octo-Env")));
    }

    [Fact]
    public void A_header_named_twice_across_the_header_options_is_refused_when_the_client_is_registered()
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentException>(() => services.AddEolentHttpClient<EolentHttpClientTests.IRates, EolentHttpClientTests.Rates>("Supplier.Api", static o =>
        {
            o.BaseAddressSetting = "Supplier.Api.BaseAddress";
            o.HeaderSettings["Octo-Capabilities"] = "Supplier.Api.Capabilities";
            o.OptionalHeaderSettings["octo-capabilities"] = "Supplier.Api.Capabilities";
        }));
        Assert.Throws<ArgumentException>(() => services.AddEolentHttpClient<EolentHttpClientTests.IRates, EolentHttpClientTests.Rates>("Supplier.Api", static o =>
        {
            o.Headers["Octo-Env"] = "live";
            o.ConditionalHeaders.Add(new ConditionalHeader("Octo-Env", "test", "Supplier.Api.TestMode"));
        }));
    }

    // The handlers that read settings run outside the part that maps failures: a settings store that fails is not a call without an answer, and reaches the caller as it is.
    [Fact]
    public async Task A_settings_store_that_fails_is_not_taken_for_a_call_without_an_answer()
    {
        await using (var io = Host(static _ => { }, new FailingStore(static () => new IOException("the settings database is gone"))))
        {
            await Assert.ThrowsAsync<IOException>(() => GetAsync(io));
        }

        await using var slow = Host(static _ => { }, new FailingStore(static () => new OperationCanceledException("the settings database timed out")));
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GetAsync(slow));
        Assert.Equal("the settings database timed out", error.Message);
    }

    [Fact]
    public void A_conditional_header_whose_setting_is_not_a_declared_boolean_is_refused_when_the_client_is_registered()
    {
        var missing = Assert.Throws<ArgumentException>(() => Host(static o => o.ConditionalHeaders.Add(new ConditionalHeader("Octo-Env", "test", "Supplier.Api.TestMod"))));
        Assert.Contains("\"Supplier.Api.TestMod\", which no installed module declares", missing.Message, StringComparison.Ordinal);

        var notBoolean = Assert.Throws<ArgumentException>(() => Host(static o => o.ConditionalHeaders.Add(new ConditionalHeader("Octo-Env", "test", "Supplier.Api.Capabilities"))));
        Assert.Contains("\"Supplier.Api.Capabilities\", which is not a boolean setting", notBoolean.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_client_registered_before_the_modules_reports_a_misnamed_conditional_setting_as_NotConfigured_and_sends_nothing()
    {
        await using var server = new StubServer(static _ => StubServer.Status(200));
        await using var provider = Host(static o => o.ConditionalHeaders.Add(new ConditionalHeader("Octo-Env", "test", "Supplier.Api.TestMod")), clientFirst: true);
        await SetAsync(provider, "Supplier.Api.BaseAddress", server.Address);

        var error = await Assert.ThrowsAsync<OutgoingCallException>(() => GetAsync(provider));

        Assert.Equal(OutgoingCallFailureKind.NotConfigured, error.Kind);
        Assert.Contains("Supplier.Api.TestMod", error.Message, StringComparison.Ordinal);
        Assert.Empty(server.Requests);
    }
}
