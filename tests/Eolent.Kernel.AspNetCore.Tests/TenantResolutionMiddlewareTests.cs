using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Kernel.AspNetCore.Tests;

public sealed class TenantResolutionMiddlewareTests
{
    private static readonly TenantInfo A = new(Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001"), "acme", TenantStatus.Active);
    private static readonly TenantInfo B = new(Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002"), "globex", TenantStatus.Active);

    private sealed class Directory : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(new[] { A, B }.FirstOrDefault(t => t.Id == id));

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(new[] { A, B }.FirstOrDefault(t => t.Slug == slug));
    }

    /// <summary>Stands in for the audit of tenant switches, which these tests do not exercise (the audit module's tests do).</summary>
    private sealed class NoAudit : Eolent.Kernel.Audit.ITenantSwitchAuditor
    {
        public Task RecordAcceptedAsync(Eolent.Kernel.Authorization.Caller host, Guid tenantId, string? operationId, System.Threading.CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RecordRefusedAsync(Eolent.Kernel.Authorization.Caller host, Eolent.Kernel.Audit.NamedTenant named, string? operationId, System.Threading.CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class AllowSwitch : ITenantSwitchPolicy
    {
        public Task<bool> CanSwitchTenantsAsync(ClaimsPrincipal principal, System.Threading.CancellationToken cancellationToken) => Task.FromResult(true);
    }

    [Fact]
    public async Task Switching_tenants_without_the_audit_services_is_refused_at_startup()
    {
        var host = new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddRouting();
                services.AddEolent(_ => { });
                services.AddEolentTenancy();
                services.AddSingleton<ITenantDirectory, Directory>();
                services.AddSingleton<ITenantSwitchPolicy, AllowSwitch>();
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseEolentTenancy();
            }));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
        Assert.Contains("nothing audits it", error.Message, StringComparison.Ordinal);
    }

    private sealed record Outcome(int Status, string? Code, JsonElement? Body, Guid? TenantSeenByEndpoint, bool EndpointRan, string? ContentType);

    private static async Task<Outcome> Call(
        Tenancy? tenancy = Tenancy.TenantScoped,
        Guid? claim = null,
        bool authenticated = false,
        string? header = null,
        string host = "localhost",
        bool allowSwitch = false,
        bool withEndpoint = true)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEolent(_ => { });
        services.AddEolentTenancy(o => o.BaseDomain = "example.com");
        services.AddSingleton<ITenantDirectory, Directory>();
        if (allowSwitch)
        {
            services.AddSingleton<ITenantSwitchPolicy, AllowSwitch>();
            services.AddScoped<Eolent.Kernel.Audit.ITenantSwitchAuditor, NoAudit>();
        }

        using var provider = services.BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Host = new HostString(host);
        context.Response.Body = new MemoryStream();
        if (header is not null)
        {
            context.Request.Headers[TenantResolver.HeaderName] = header;
        }

        var identity = authenticated
            ? new ClaimsIdentity(claim is null ? [] : [new Claim(TenantResolutionMiddleware.TenantClaim, claim.ToString()!)], "test")
            : new ClaimsIdentity();
        context.User = new ClaimsPrincipal(identity);
        if (withEndpoint)
        {
            var metadata = tenancy is { } t ? new object[] { new EolentTenancyAttribute(t) } : [];
            context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(metadata), "test"));
        }

        Guid? seen = null;
        var ran = false;
        var middleware = new TenantResolutionMiddleware(_ =>
        {
            ran = true;
            seen = new AmbientTenantContext().CurrentTenantId;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        context.Response.Body.Position = 0;
        var text = await new StreamReader(context.Response.Body).ReadToEndAsync();
        JsonElement? body = text.Length > 0 ? JsonDocument.Parse(text).RootElement : null;
        return new Outcome(context.Response.StatusCode, body?.GetProperty("code").GetString(), body, seen, ran, context.Response.ContentType);
    }

    [Fact]
    public async Task A_tenant_principal_reaches_the_endpoint_inside_its_tenant_and_the_tenant_is_gone_afterwards()
    {
        var outcome = await Call(authenticated: true, claim: A.Id);

        Assert.True(outcome.EndpointRan);
        Assert.Equal(A.Id, outcome.TenantSeenByEndpoint);
        Assert.Null(new AmbientTenantContext().CurrentTenantId);
    }

    [Fact]
    public async Task An_endpoint_without_tenancy_metadata_is_tenant_scoped()
    {
        var outcome = await Call(tenancy: null);

        Assert.False(outcome.EndpointRan);
        Assert.Equal((400, "Eolent.TenantRequired"), (outcome.Status, outcome.Code));
    }

    [Fact]
    public async Task A_none_endpoint_runs_with_no_tenant_even_when_one_is_named()
    {
        var outcome = await Call(Tenancy.None, header: A.Id.ToString());

        Assert.True(outcome.EndpointRan);
        Assert.Null(outcome.TenantSeenByEndpoint);
    }

    [Fact]
    public async Task The_error_is_a_problem_details_document_with_type_code_and_trace_id()
    {
        var outcome = await Call(header: Guid.NewGuid().ToString());

        Assert.Equal(404, outcome.Status);
        Assert.Equal("application/problem+json", outcome.ContentType);
        var body = outcome.Body!.Value;
        Assert.Equal("urn:eolent:error:Eolent.TenantNotFound", body.GetProperty("type").GetString());
        Assert.Equal(404, body.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("title").GetString()));
        Assert.False(string.IsNullOrEmpty(body.GetProperty("traceId").GetString()));
        Assert.False(outcome.EndpointRan);
    }

    [Theory]
    [InlineData("not-a-uuid")]
    [InlineData("acme")]
    public async Task A_header_that_is_not_a_tenant_id_is_a_validation_error_naming_the_header(string header)
    {
        var outcome = await Call(header: header);

        Assert.Equal((400, "Eolent.Validation"), (outcome.Status, outcome.Code));
        var item = Assert.Single(outcome.Body!.Value.GetProperty("errors").EnumerateArray());
        Assert.Equal("Eolent.Validation.Invalid", item.GetProperty("code").GetString());
        Assert.Equal("X-Eolent-Tenant", item.GetProperty("parameter").GetString());
    }

    [Fact]
    public async Task Two_header_values_are_not_a_tenant_id()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEolent(_ => { });
        services.AddEolentTenancy();
        services.AddSingleton<ITenantDirectory, Directory>();
        using var provider = services.BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Headers[TenantResolver.HeaderName] = new Microsoft.Extensions.Primitives.StringValues([A.Id.ToString(), B.Id.ToString()]);
        context.Response.Body = new MemoryStream();
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(), "test"));

        await new TenantResolutionMiddleware(_ => Task.CompletedTask).InvokeAsync(context);

        Assert.Equal(400, context.Response.StatusCode);
    }

    [Fact]
    public async Task A_tenant_principal_naming_another_tenant_gets_a_mismatch()
    {
        var outcome = await Call(authenticated: true, claim: A.Id, header: B.Id.ToString());

        Assert.Equal((403, "Eolent.TenantMismatch"), (outcome.Status, outcome.Code));
    }

    [Fact]
    public async Task A_token_with_a_tenant_claim_that_is_not_a_uuid_is_unauthenticated_with_a_challenge()
    {
        var context = new DefaultHttpContext();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEolent(_ => { });
        services.AddEolentTenancy();
        services.AddSingleton<ITenantDirectory, Directory>();
        using var provider = services.BuildServiceProvider();
        context.RequestServices = provider;
        context.Response.Body = new MemoryStream();
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(TenantResolutionMiddleware.TenantClaim, "nope")], "test"));
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(), "test"));

        await new TenantResolutionMiddleware(_ => Task.CompletedTask).InvokeAsync(context);

        Assert.Equal(401, context.Response.StatusCode);
        Assert.Equal("Bearer", context.Response.Headers.WWWAuthenticate.ToString());
    }

    [Fact]
    public async Task The_tenant_is_resolved_from_the_host_name()
    {
        var outcome = await Call(host: "globex.example.com");

        Assert.Equal(B.Id, outcome.TenantSeenByEndpoint);
    }

    [Fact]
    public async Task A_host_principal_naming_a_tenant_is_forbidden_until_a_policy_allows_switching()
    {
        var denied = await Call(authenticated: true, header: A.Id.ToString());
        var allowed = await Call(authenticated: true, header: A.Id.ToString(), allowSwitch: true);

        Assert.Equal((403, "Eolent.Forbidden"), (denied.Status, denied.Code));
        Assert.Equal(A.Id, allowed.TenantSeenByEndpoint);
    }

    [Fact]
    public async Task A_request_with_no_matching_endpoint_passes_through_untouched()
    {
        var outcome = await Call(withEndpoint: false, header: "garbage");

        Assert.True(outcome.EndpointRan);
        Assert.Null(outcome.TenantSeenByEndpoint);
    }

    [Fact]
    public void UseEolentTenancy_before_UseRouting_is_refused_at_startup_and_after_it_is_accepted()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRouting();
        services.AddEolent(_ => { });
        services.AddEolentTenancy();
        services.AddSingleton<ITenantDirectory, Directory>();
        using var provider = services.BuildServiceProvider();

        var before = new Microsoft.AspNetCore.Builder.ApplicationBuilder(provider);
        Assert.Throws<InvalidOperationException>(() => before.UseEolentTenancy());

        var after = new Microsoft.AspNetCore.Builder.ApplicationBuilder(provider);
        Microsoft.AspNetCore.Builder.EndpointRoutingApplicationBuilderExtensions.UseRouting(after);
        after.UseEolentTenancy();
    }

    [Fact]
    public void UseEolentTenancy_without_a_tenant_directory_is_refused_at_startup()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRouting();
        services.AddEolent(_ => { });
        services.AddEolentTenancy();
        using var provider = services.BuildServiceProvider();
        var app = new Microsoft.AspNetCore.Builder.ApplicationBuilder(provider);
        Microsoft.AspNetCore.Builder.EndpointRoutingApplicationBuilderExtensions.UseRouting(app);

        var exception = Assert.Throws<InvalidOperationException>(() => app.UseEolentTenancy());

        Assert.Contains("ITenantDirectory", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UseEolentTenancy_without_AddEolent_is_refused_at_startup()
    {
        var services = new ServiceCollection();
        services.AddRouting();
        services.AddEolentTenancy();
        services.AddSingleton<ITenantDirectory, Directory>();
        using var provider = services.BuildServiceProvider();
        var app = new Microsoft.AspNetCore.Builder.ApplicationBuilder(provider);
        Microsoft.AspNetCore.Builder.EndpointRoutingApplicationBuilderExtensions.UseRouting(app);

        var exception = Assert.Throws<InvalidOperationException>(() => app.UseEolentTenancy());

        Assert.Contains("AddEolent", exception.Message, StringComparison.Ordinal);
    }
}
