using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>
/// A line written while a request runs carries the trace id of that request, the one the problem details of its answer quote (docs/plans/deployment-kit.md, K1). The template host sets the logger option that makes it so
/// (<c>ActivityTrackingOptions</c>); this test sets the same option and checks the claim, so a framework default that changes cannot silently break the correlation.
/// </summary>
public sealed class LogTraceTests
{
    private sealed class Named : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load("""{ "manifestVersion": "0.2", "name": "shop", "version": "0.1.0" }""", "shop", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private sealed class Directory : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    /// <summary>Records, for every line, the scopes that were open when it was written.</summary>
    private sealed class Recorder : ILoggerProvider, ILogger, ISupportExternalScope
    {
        private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

        public List<IReadOnlyList<KeyValuePair<string, object?>>> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => _scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var found = new List<KeyValuePair<string, object?>>();
            _scopes.ForEachScope(static (scope, list) =>
            {
                if (scope is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    list.AddRange(pairs);
                }
            }, found);
            lock (Lines)
            {
                Lines.Add(found);
            }
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task A_line_written_during_a_request_carries_the_trace_id_that_the_problem_details_of_its_answer_quote()
    {
        var recorder = new Recorder();
        using var host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging(logging =>
                {
                    logging.SetMinimumLevel(LogLevel.Trace).AddProvider(recorder);
                    // The option that the template host sets in Program.cs.
                    logging.Configure(options => options.ActivityTrackingOptions = ActivityTrackingOptions.SpanId | ActivityTrackingOptions.TraceId | ActivityTrackingOptions.ParentId);
                });
                services.AddRouting();
                services.AddEolent(b => b.AddModule(new Named()));
                services.AddEolentTenancy();
                services.AddEolentAuthorization();
                services.AddSingleton<ITenantDirectory, Directory>();
                services.AddSingleton<IGrantStore, InMemoryGrantStore>();
                services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
            })
            .Configure(app =>
            {
                app.UseEolentProblemDetails();
                app.UseRouting();
                app.UseEolentAuthenticationCheck();
                app.UseEolentTenancy();
                app.UseEolentAuthorization();
                app.UseEndpoints(endpoints => endpoints.MapEolentAccess("shop"));
            })).StartAsync();

        var response = await host.GetTestClient().GetAsync(new Uri("/api/v1/me/access", UriKind.Relative));
        var traceId = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("traceId").GetString();

        // 32 hexadecimal digits is the form of an Activity's trace id; the fallback the responder uses without an Activity, HttpContext.TraceIdentifier, looks different. No listener and no telemetry are registered here, so this holds because the hosting layer creates an
        // Activity of its own whenever logging is enabled, which is also the case in the template host with telemetry off.
        Assert.Matches("^[0-9a-f]{32}$", traceId);
        List<IReadOnlyList<KeyValuePair<string, object?>>> lines;
        lock (recorder.Lines)
        {
            lines = [.. recorder.Lines];
        }

        Assert.Contains(lines, line => line.Any(pair => pair.Key == "TraceId" && string.Equals(pair.Value?.ToString(), traceId, StringComparison.Ordinal)));
    }
}
