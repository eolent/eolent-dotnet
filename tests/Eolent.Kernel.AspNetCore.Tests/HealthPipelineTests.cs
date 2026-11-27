using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Health;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Kernel.AspNetCore.Tests;

/// <summary>The health endpoints through the real pipeline: reachable without a token, a tenant or a permission, never cached, and the bodies leave nothing but a status and reason codes from the closed list (docs/plans/deployment-kit.md, K1).</summary>
public sealed class HealthPipelineTests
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

    private sealed class Stalling : IReadinessCheck
    {
        public async Task<string?> CheckAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return null;
        }
    }

    private sealed class Deaf : IReadinessCheck
    {
        // Ignores its cancellation token: only the endpoint's own wait can end it.
        public async Task<string?> CheckAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, CancellationToken.None);
            return null;
        }
    }

    private sealed class Check(Func<Task<string?>> answer) : IReadinessCheck
    {
        public Task<string?> CheckAsync(CancellationToken cancellationToken) => answer();
    }

    private static Task<IHost> StartAsync(params IReadinessCheck[] checks) => StartCoreAsync(null, null, null, checks);

    private static Task<IHost> StartAsync(TimeSpan cache, params IReadinessCheck[] checks) => StartCoreAsync(cache, null, null, checks);

    private static async Task<IHost> StartCoreAsync(TimeSpan? cache, TimeSpan? timeout, Action<IServiceCollection>? extra, params IReadinessCheck[] checks)
    {
        return await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddRouting();
                services.AddEolent(b => b.AddModule(new Named()));
                services.AddEolentTenancy();
                services.AddEolentAuthorization();
                services.AddSingleton<ITenantDirectory, Directory>();
                services.AddSingleton<IGrantStore, InMemoryGrantStore>();
                services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
                extra?.Invoke(services);
                foreach (var check in checks)
                {
                    services.AddSingleton<IReadinessCheck>(check);
                }
            })
            .Configure(app =>
            {
                app.UseEolentProblemDetails();
                app.UseRouting();
                app.UseEolentAuthenticationCheck();
                app.UseEolentTenancy();
                app.UseEolentAuthorization();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapEolentHealth(cache, timeout);
                    endpoints.MapEolentAccess("shop");
                    endpoints.MapEolentOpenApi(options => options.CheckManifests = false);
                });
            })).StartAsync();
    }

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> GetAsync(IHost host, string path)
    {
        var response = await host.GetTestClient().GetAsync(new Uri(path, UriKind.Relative));
        return (response, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement);
    }

    [Fact]
    public async Task Live_answers_200_without_a_token_a_tenant_or_any_check_and_is_never_cached()
    {
        using var host = await StartAsync(new Check(() => Task.FromResult<string?>(ReadinessReasons.DatabaseUnreachable)));

        var (response, body) = await GetAsync(host, "/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("live", body.GetProperty("status").GetString());
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task Ready_answers_200_when_there_is_no_check_and_when_every_check_is_satisfied()
    {
        using var none = await StartAsync();
        using var satisfied = await StartAsync(new Check(() => Task.FromResult<string?>(null)));

        foreach (var host in new[] { none, satisfied })
        {
            var (response, body) = await GetAsync(host, "/health/ready");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("ready", body.GetProperty("status").GetString());
            Assert.True(response.Headers.CacheControl?.NoStore);
        }
    }

    [Fact]
    public async Task Ready_answers_503_with_the_reason_codes_of_the_checks_that_are_not_satisfied()
    {
        using var host = await StartAsync(
            new Check(() => Task.FromResult<string?>(ReadinessReasons.MigrationsPending)),
            new Check(() => Task.FromResult<string?>(null)),
            new Check(() => Task.FromResult<string?>(ReadinessReasons.DatabaseUnreachable)));

        var (response, body) = await GetAsync(host, "/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("not_ready", body.GetProperty("status").GetString());
        Assert.Equal([ReadinessReasons.DatabaseUnreachable, ReadinessReasons.MigrationsPending], body.GetProperty("reasons").EnumerateArray().Select(static r => r.GetString()));
    }

    [Fact]
    public async Task A_check_that_throws_or_answers_with_something_else_is_reported_as_not_ready_and_nothing_of_it_is_shown()
    {
        using var host = await StartAsync(
            new Check(() => throw new InvalidOperationException("Host=db.internal;Password=hunter2")),
            new Check(() => Task.FromResult<string?>("Npgsql said: relation \"tenants\" does not exist")));

        var (response, body) = await GetAsync(host, "/health/ready");
        var text = body.GetRawText();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal([ReadinessReasons.NotReady], body.GetProperty("reasons").EnumerateArray().Select(static r => r.GetString()));
        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Npgsql", text, StringComparison.Ordinal);
        Assert.DoesNotContain("db.internal", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_health_endpoints_are_infrastructure_and_not_in_the_api_description()
    {
        using var host = await StartAsync();

        var response = await host.GetTestClient().GetAsync(new Uri("/openapi/v1.json", UriKind.Relative));
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("/health", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_operations_of_the_api_still_need_a_caller_next_to_the_health_endpoints()
    {
        using var host = await StartAsync();

        var response = await host.GetTestClient().GetAsync(new Uri("/api/v1/me/access", UriKind.Relative));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Requests_that_arrive_together_share_one_check_and_a_later_one_within_the_cache_reuses_its_answer()
    {
        var calls = 0;
        var release = new TaskCompletionSource();
        using var host = await StartAsync(new Check(async () =>
        {
            Interlocked.Increment(ref calls);
            await release.Task;
            return null;
        }));
        var client = host.GetTestClient();

        var together = Enumerable.Range(0, 5).Select(_ => client.GetAsync(new Uri("/health/ready", UriKind.Relative))).ToList();
        await Task.Delay(100);
        release.SetResult();
        var answers = await Task.WhenAll(together);
        var later = await client.GetAsync(new Uri("/health/ready", UriKind.Relative));

        Assert.All(answers, static a => Assert.Equal(HttpStatusCode.OK, a.StatusCode));
        Assert.Equal(HttpStatusCode.OK, later.StatusCode);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_cache_of_zero_checks_on_every_request()
    {
        var calls = 0;
        using var host = await StartAsync(TimeSpan.Zero, new Check(() =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult<string?>(null);
        }));

        await host.GetTestClient().GetAsync(new Uri("/health/ready", UriKind.Relative));
        await host.GetTestClient().GetAsync(new Uri("/health/ready", UriKind.Relative));

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task A_check_that_cannot_even_be_built_is_reported_as_not_ready_and_not_as_a_500()
    {
        using var host = await StartCoreAsync(null, null, static services => services.AddScoped<IReadinessCheck>(static _ => throw new InvalidOperationException("Host=db.internal;Password=hunter2")));

        var (response, body) = await GetAsync(host, "/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal([ReadinessReasons.NotReady], body.GetProperty("reasons").EnumerateArray().Select(static r => r.GetString()));
        Assert.DoesNotContain("hunter2", body.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_check_that_stalls_is_cut_off_by_the_time_limit_and_the_probe_gets_a_503_and_not_a_hang()
    {
        using var host = await StartCoreAsync(null, TimeSpan.FromMilliseconds(200), null, new Stalling());

        var started = DateTimeOffset.UtcNow;
        var (response, body) = await GetAsync(host, "/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal([ReadinessReasons.NotReady], body.GetProperty("reasons").EnumerateArray().Select(static r => r.GetString()));
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_check_that_ignores_its_cancellation_token_is_cut_off_as_well_and_the_next_probe_is_not_blocked_by_it()
    {
        using var host = await StartCoreAsync(TimeSpan.Zero, TimeSpan.FromMilliseconds(200), null, new Deaf());

        var first = await GetAsync(host, "/health/ready");
        var second = await GetAsync(host, "/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.Response.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, second.Response.StatusCode);
    }
}
