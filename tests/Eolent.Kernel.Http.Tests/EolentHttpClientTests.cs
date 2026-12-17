using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outgoing;
using Eolent.Kernel.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace Eolent.Kernel.Http.Tests;

/// <summary>The typed clients of outside services (docs/integrations.md): what is retried, the timeouts, the circuit breaker, the logs and the base address from a setting.</summary>
public sealed class EolentHttpClientTests
{
    /// <summary>The typed client the tests register.</summary>
    public interface IRates
    {
        HttpClient Http { get; }
    }

    /// <inheritdoc />
    public sealed class Rates(HttpClient http) : IRates
    {
        public HttpClient Http { get; } = http;
    }

    /// <summary>Answers from a script, one answer per attempt, and records what it was sent.</summary>
    internal sealed class Stub(params Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>[] answers) : HttpMessageHandler
    {
        private int _calls;

        public ConcurrentQueue<Uri> Seen { get; } = new();

        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Enqueue(request.RequestUri!);
            var index = Interlocked.Increment(ref _calls) - 1;
            return answers[Math.Min(index, answers.Length - 1)](request, cancellationToken);
        }

        public static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Status(HttpStatusCode status)
            => (_, _) => Task.FromResult(new HttpResponseMessage(status));

        public static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Slow(TimeSpan delay)
            => async (_, token) =>
            {
                await Task.Delay(delay, token);
                return new HttpResponseMessage(HttpStatusCode.OK);
            };
    }

    internal sealed class Capture : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Enqueue(formatter(state, exception));

        public void Dispose()
        {
        }
    }

    internal sealed class Environment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class Shop : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(
            """{ "manifestVersion": "0.2", "name": "shop", "version": "0.1.0", "settings": [{ "name": "Shop.Rates.BaseAddress", "valueType": "string", "scope": "tenant", "default": "https://rates.example.com/v2" }] }""",
            "shop",
            options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private static (ServiceProvider Provider, Capture Log) Host(Stub stub, Action<EolentHttpClientOptions>? configure = null)
    {
        var capture = new Capture();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(capture));
        services.AddSingleton<IHostEnvironment>(new Environment(Environments.Production));
        services.AddEolent(b => b.AddModule(new Shop()));
        services.AddSingleton<ISettingStore>(new InMemorySettingStore());
        services.AddEolentSettings();
        services.AddEolentHttpClient<IRates, Rates>("Shop.Rates", o =>
        {
            o.BaseAddress = new Uri("https://rates.example.com/");
            o.RetryDelay = TimeSpan.FromMilliseconds(1);
            configure?.Invoke(o);
        }).ConfigurePrimaryHttpMessageHandler(() => stub);
        return (services.BuildServiceProvider(), capture);
    }

    [Fact]
    public async Task A_safe_call_is_repeated_after_a_transient_failure_and_each_attempt_is_one_log_line_without_query_or_headers()
    {
        var stub = new Stub(Stub.Status(HttpStatusCode.ServiceUnavailable), Stub.Status(HttpStatusCode.OK));
        var (provider, log) = Host(stub);
        await using var _ = provider;
        using var request = new HttpRequestMessage(HttpMethod.Get, "daily?token=query-secret");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "header-secret");

        using var response = await provider.GetRequiredService<IRates>().Http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, stub.Calls);
        var lines = log.Lines.Where(static l => l.StartsWith("Outgoing call", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Contains("Shop.Rates GET /daily answered 503", lines[0], StringComparison.Ordinal);
        Assert.Contains("(attempt 2)", lines[1], StringComparison.Ordinal);
        Assert.DoesNotContain(log.Lines, static l => l.Contains("query-secret", StringComparison.Ordinal) || l.Contains("header-secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_post_is_not_repeated_unless_it_is_marked_retryable()
    {
        var plain = new Stub(Stub.Status(HttpStatusCode.ServiceUnavailable), Stub.Status(HttpStatusCode.OK));
        var (provider, _) = Host(plain);
        await using (provider)
        {
            using var response = await provider.GetRequiredService<IRates>().Http.PostAsync("orders", new StringContent("{}"));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal(1, plain.Calls);
        }

        var marked = new Stub(Stub.Status(HttpStatusCode.ServiceUnavailable), Stub.Status(HttpStatusCode.Created));
        var (second, _) = Host(marked);
        await using (second)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "orders") { Content = new StringContent("{}") }.SetRetryable();
            request.Headers.Add("Idempotency-Key", "order-1");
            using var response = await second.GetRequiredService<IRates>().Http.SendAsync(request);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.Equal(2, marked.Calls);
        }
    }

    [Fact]
    public async Task An_attempt_that_takes_too_long_is_cut_and_the_call_ends_within_its_total_time()
    {
        var stub = new Stub(Stub.Slow(TimeSpan.FromSeconds(30)));
        var (provider, _) = Host(stub, o =>
        {
            o.AttemptTimeout = TimeSpan.FromMilliseconds(100);
            o.TotalTimeout = TimeSpan.FromMilliseconds(400);
            o.MaxRetries = 5;
        });
        await using var _ = provider;
        var started = DateTimeOffset.UtcNow;

        var error = await Assert.ThrowsAsync<OutgoingCallException>(() => provider.GetRequiredService<IRates>().Http.GetAsync("daily"));

        Assert.Equal(OutgoingCallFailureKind.NoAnswer, error.Kind);
        Assert.IsType<TimeoutRejectedException>(error.InnerException);

        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(5));
        Assert.True(stub.Calls >= 2, $"only {stub.Calls} attempt(s)");
    }

    [Fact]
    public async Task A_service_that_keeps_failing_opens_the_circuit_and_later_calls_fail_at_once()
    {
        var stub = new Stub(Stub.Status(HttpStatusCode.InternalServerError));
        var (provider, _) = Host(stub, static o =>
        {
            o.MaxRetries = 0;
            o.BreakMinimumCalls = 2;
            o.BreakDuration = TimeSpan.FromMinutes(1);
        });
        await using var _ = provider;
        var client = provider.GetRequiredService<IRates>().Http;

        for (var i = 0; i < 4; i++)
        {
            try
            {
                using var response = await client.GetAsync("daily");
            }
            catch (OutgoingCallException open) when (open.Kind == OutgoingCallFailureKind.CircuitOpen)
            {
                break;
            }
        }

        var before = stub.Calls;
        var error = await Assert.ThrowsAsync<OutgoingCallException>(() => client.GetAsync("daily"));
        Assert.Equal(OutgoingCallFailureKind.CircuitOpen, error.Kind);
        Assert.IsAssignableFrom<BrokenCircuitException>(error.InnerException);
        Assert.Equal("Shop.Rates", error.Client);
        Assert.Equal(before, stub.Calls);
    }

    [Fact]
    public async Task The_base_address_comes_from_a_setting_read_for_each_request()
    {
        var stub = new Stub(Stub.Status(HttpStatusCode.OK));
        var (provider, _) = Host(stub, static o =>
        {
            o.BaseAddress = null;
            o.BaseAddressSetting = "Shop.Rates.BaseAddress";
        });
        await using var _ = provider;
        var client = provider.GetRequiredService<IRates>().Http;

        using (await client.GetAsync("daily?date=2026-12-08"))
        {
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISettings>().SetAsync("Shop.Rates.BaseAddress", SettingLevel.Global, "https://staging.example.com/rates", SettingContext.Global);
        }

        using (await client.GetAsync("daily"))
        {
        }

        Assert.Equal(["https://rates.example.com/v2/daily?date=2026-12-08", "https://staging.example.com/rates/daily"], stub.Seen.Select(static u => u.ToString()));
    }

    [Fact]
    public void A_client_with_contradicting_options_is_refused_when_it_is_registered()
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentException>(() => services.AddEolentHttpClient<IRates, Rates>("Bad", static o => o.TotalTimeout = TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentException>(() => services.AddEolentHttpClient<IRates, Rates>("Bad", static o =>
        {
            o.BaseAddress = new Uri("https://a.example.com/");
            o.BaseAddressSetting = "Shop.Rates.BaseAddress";
        }));
    }
}
