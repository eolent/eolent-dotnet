using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Kernel.Testing.Tests;

/// <summary>The tokens of the test issuer through a real host: the claims arrive as the kernel reads them, and nothing else is accepted.</summary>
public sealed class TestTokenTests
{
    private sealed class FixtureTenantDirectory : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken)
            => Task.FromResult<TenantInfo?>(id == ConformanceFixture.TenantA || id == ConformanceFixture.TenantB ? new TenantInfo(id, id == ConformanceFixture.TenantA ? "alpha" : "beta", TenantStatus.Active) : null);

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private static async Task<IHost> StartAsync(TestTokenIssuer issuer)
        => await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddRouting();
                services.AddEolent(_ => { });
                services.AddEolentTenancy();
                services.AddSingleton<ITenantDirectory, FixtureTenantDirectory>();
                services.AddEolentTestAuthentication(issuer);
            })
            .Configure(app =>
            {
                app.UseEolentProblemDetails();
                app.UseRouting();
                app.UseAuthentication();
                app.UseEolentAuthenticationCheck();
                app.UseEolentTenancy();
                app.UseEndpoints(endpoints => endpoints.MapGet("/who", (HttpContext context) => ClaimsCaller.From(context.User, context.RequestServices.GetService<ITenantContext>()?.CurrentTenantId) is { } caller
                    ? Results.Json(new { kind = caller.Kind.ToString(), caller.Id, caller.TenantId, caller.OnBehalfOf })
                    : Results.Json(new { kind = "nobody" })).RequireAuthenticatedCaller());
            })).StartAsync();

    private static async Task<(HttpStatusCode Status, System.Text.Json.JsonElement Body)> WhoAsync(IHost host, string? token, string? tenantHeader = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/who");
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (tenantHeader is not null)
        {
            request.Headers.Add("X-Eolent-Tenant", tenantHeader);
        }

        var response = await host.GetTestClient().SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : System.Text.Json.JsonDocument.Parse(text).RootElement.Clone());
    }

    [Fact]
    public async Task Each_fixture_principal_arrives_as_the_kind_of_caller_it_is()
    {
        using var issuer = new TestTokenIssuer();
        using var host = await StartAsync(issuer);

        var (userStatus, user) = await WhoAsync(host, issuer.Issue(ConformanceFixture.UserA));
        var (agentStatus, agent) = await WhoAsync(host, issuer.Issue(ConformanceFixture.AgentA));
        var (hostStatus, hostCaller) = await WhoAsync(host, issuer.Issue(ConformanceFixture.Host), ConformanceFixture.TenantA.ToString());

        Assert.Equal(HttpStatusCode.OK, userStatus);
        Assert.Equal("User", user.GetProperty("kind").GetString());
        Assert.Equal(ConformanceFixture.UserA.Subject.ToString(), user.GetProperty("id").GetString());
        Assert.Equal(ConformanceFixture.TenantA.ToString(), user.GetProperty("tenantId").GetString());
        Assert.Equal(HttpStatusCode.OK, agentStatus);
        Assert.Equal("Agent", agent.GetProperty("kind").GetString());
        Assert.Equal(ConformanceFixture.UserA.Subject.ToString(), agent.GetProperty("onBehalfOf").GetString());

        // A host principal has no tenant claim: without the switching permission the tenant it names is refused, which shows it was taken for a host principal.
        Assert.Equal(HttpStatusCode.Forbidden, hostStatus);
        Assert.Equal("Eolent.Forbidden", hostCaller.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_token_that_is_missing_forged_expired_or_for_another_audience_is_not_accepted()
    {
        using var issuer = new TestTokenIssuer();
        using var other = new TestTokenIssuer();
        using var host = await StartAsync(issuer);
        var good = issuer.Issue(ConformanceFixture.UserA);

        var (none, _) = await WhoAsync(host, null);
        var (foreign, _) = await WhoAsync(host, other.Issue(ConformanceFixture.UserA));
        var (expired, _) = await WhoAsync(host, issuer.Issue(ConformanceFixture.UserA, TimeSpan.FromMinutes(-5)));
        var parts = good.Split('.');
        var (tampered, _) = await WhoAsync(host, string.Join('.', parts[0], parts[1][..^2] + "AA", parts[2]));
        var (garbage, _) = await WhoAsync(host, "not.a.jwt");
        var (accepted, _) = await WhoAsync(host, good);

        Assert.All(new[] { none, foreign, expired, tampered, garbage }, static status => Assert.Equal(HttpStatusCode.Unauthorized, status));
        Assert.Equal(HttpStatusCode.OK, accepted);
    }

    [Fact]
    public async Task An_expired_token_is_refused_because_it_expired_and_not_for_another_reason()
    {
        using var issuer = new TestTokenIssuer();
        var handler = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler();

        var expired = await handler.ValidateTokenAsync(issuer.Issue(ConformanceFixture.UserA, TimeSpan.FromMinutes(-5)), issuer.ValidationParameters());
        var good = await handler.ValidateTokenAsync(issuer.Issue(ConformanceFixture.UserA), issuer.ValidationParameters());

        Assert.False(expired.IsValid);
        Assert.IsType<Microsoft.IdentityModel.Tokens.SecurityTokenExpiredException>(expired.Exception);
        Assert.True(good.IsValid);
    }

    [Fact]
    public void The_conformance_tokens_are_named_as_the_fixtures_file_names_them()
    {
        using var issuer = new TestTokenIssuer();

        var tokens = issuer.ConformanceTokens();

        foreach (var name in new[] { "EOLENT_TOKEN_TENANT_A", "EOLENT_TOKEN_TENANT_B", "EOLENT_TOKEN_TENANT_A_LIMITED", "EOLENT_TOKEN_HOST", "EOLENT_TOKEN_HOST_SWITCH", "EOLENT_TOKEN_AGENT_A" })
        {
            Assert.Contains(name, tokens.Keys);
        }

        Assert.Equal(ConformanceFixture.All.Count, tokens.Values.Distinct().Count());
    }
}
