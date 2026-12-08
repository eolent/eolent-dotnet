using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Identity.Tests;

/// <summary>The identity module in a single deployment (hub ADR 0017, plan S2): no tenants module, no host operators, the built-in tenant's administrators from configuration.</summary>
public sealed class SingleModeTests
{
    private static async Task<JsonElement> OkAsync(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return await IdentityHost.ReadAsync(response);
    }

    [Fact]
    public async Task Identity_runs_without_the_tenants_module_and_a_token_without_tenant_id_is_a_user()
    {
        await using var host = new IdentityHost(singleTenant: true);

        var access = await OkAsync(await host.ClientWithoutTenant(IdentityHost.Admin).GetAsync("/api/v1/me/access"));
        var users = await host.ClientWithoutTenant(IdentityHost.Admin).GetAsync("/api/v1/users");

        Assert.Equal("single", access.GetProperty("tenancy").GetString());
        Assert.Equal(ConformanceFixture.TenantA, access.GetProperty("tenantId").GetGuid());
        Assert.Contains("Identity.Users.Read", access.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(HttpStatusCode.OK, users.StatusCode);
    }

    [Fact]
    public async Task The_host_operations_are_not_served()
    {
        await using var host = new IdentityHost(singleTenant: true);

        var response = await host.ClientWithoutTenant(IdentityHost.Admin).GetAsync("/api/v1/host/operators");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Events_are_delivered_without_the_tenants_module()
    {
        // The outbox dispatcher builds every subscriber for every event, the one for tenants.tenant.created included, so it must be constructible without the tenants module.
        await using var host = new IdentityHost(singleTenant: true);
        var admin = host.Client(IdentityHost.Admin);

        await OkAsync(await admin.PostAsync("/api/v1/roles", IdentityHost.Json(new { name = "Clerks" })));

        JsonElement entries = default;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            entries = await OkAsync(await admin.GetAsync("/api/v1/audit-logs?filter[resource.type]=Identity.Role&filter[kind]=create"));
            if (entries.GetProperty("items").GetArrayLength() > 0)
            {
                break;
            }

            await Task.Delay(50);
        }

        Assert.True(entries.GetProperty("items").GetArrayLength() > 0, "the audit entry of the new role never arrived: events are not delivered");
        Assert.Empty(host.Errors);
    }

    [Fact]
    public async Task The_first_administrators_are_invited_once_and_a_restart_gives_nothing_back()
    {
        await using var host = new IdentityHost(settings => settings["Identity:Bootstrap:TenantAdministrators:0"] = "First@Alpha.example", singleTenant: true);

        var users = await OkAsync(await host.Client(IdentityHost.Admin).GetAsync("/api/v1/users?q=first"));
        var first = users.GetProperty("items").EnumerateArray().Single();
        Assert.Equal("first@alpha.example", first.GetProperty("email").GetString());
        Assert.Equal("invited", first.GetProperty("status").GetString());

        // What a restart does: the address exists, so nothing is invited again.
        await using var scope = host.Services.CreateAsyncScope();
        using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        Assert.False(await scope.ServiceProvider.GetRequiredService<IdentityService>().BootstrapAdministratorAsync("first@alpha.example", CancellationToken.None));
    }

    [Fact]
    public void Host_operators_are_refused_in_a_single_deployment()
    {
        var error = Assert.ThrowsAny<Exception>(() => new IdentityHost(
            settings =>
            {
                settings["Identity:Bootstrap:HostOperators:0:Issuer"] = "https://idp.example";
                settings["Identity:Bootstrap:HostOperators:0:Subject"] = "1";
            },
            singleTenant: true));

        Assert.Contains("Identity:Bootstrap:HostOperators belongs to a multi deployment", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Tenant_administrators_are_refused_in_a_multi_deployment()
    {
        var error = Assert.ThrowsAny<Exception>(() => new IdentityHost(settings => settings["Identity:Bootstrap:TenantAdministrators:0"] = "first@alpha.example"));

        Assert.Contains("Identity:Bootstrap:TenantAdministrators belongs to a single deployment", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_options_check_needs_an_e_mail_address()
    {
        var options = new IdentityOptions();
        options.Bootstrap.TenantAdministrators.Add("not-an-address");

        Assert.Contains(options.Problems(isProduction: false, singleTenant: true), p => p.Contains("is not an e-mail address", StringComparison.Ordinal));
    }
}
