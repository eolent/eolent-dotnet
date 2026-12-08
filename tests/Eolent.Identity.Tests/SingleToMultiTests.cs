using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Testing;
using Eolent.Tenants.Contracts;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Identity.Tests;

/// <summary>
/// The move from a single to a multi deployment (hub ADR 0017; plan single-mode-tenancy.md, section 6 and S5): the same database, the tenants module installed, its bootstrap given the built-in tenant's
/// id and no first administrator. The data written in single is read in multi, nobody is invited twice, and a token without a tenant claim is a host token again.
/// </summary>
public sealed class SingleToMultiTests
{
    private static async Task<JsonElement> OkAsync(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return await IdentityHost.ReadAsync(response);
    }

    // Every user of the caller's tenant as "email status", in order.
    private static async Task<string[]> UsersAsync(HttpClient client)
        => [.. (await OkAsync(await client.GetAsync("/api/v1/users?limit=200"))).GetProperty("items").EnumerateArray()
            .Select(static u => $"{u.GetProperty("email").GetString()} {u.GetProperty("status").GetString()}").Order(StringComparer.Ordinal)];

    [Fact]
    public async Task The_data_written_in_single_is_read_in_multi_and_nobody_is_invited_twice()
    {
        var store = (new InMemoryDatabaseRoot(), Guid.NewGuid().ToString());
        string roleId;
        string[] usersBefore;

        // Single: the built-in tenant is tenant A; its first administrator is invited from the configuration, and an administrator makes a role.
        await using (var single = new IdentityHost(settings => settings["Identity:Bootstrap:TenantAdministrators:0"] = "first@alpha.example", singleTenant: true, store: store))
        {
            var admin = single.ClientWithoutTenant(IdentityHost.Admin);
            roleId = (await OkAsync(await admin.PostAsync("/api/v1/roles", IdentityHost.Json(new { name = "Clerks" })))).GetProperty("id").GetString()!;
            Assert.Equal("single", (await OkAsync(await admin.GetAsync("/api/v1/me/access"))).GetProperty("tenancy").GetString());
            usersBefore = await UsersAsync(admin);
        }

        // Multi: the tenants module, Mode Multi (the kernel's default), no TenantAdministrators, and the bootstrap with the built-in tenant's id and no administrator.
        await using var multi = new IdentityHost(
            settings =>
            {
                settings["Tenants:Bootstrap:Enabled"] = "true";
                settings["Tenants:Bootstrap:Id"] = ConformanceFixture.TenantA.ToString();
                settings["Tenants:Bootstrap:Slug"] = "default";
                settings["Tenants:Bootstrap:Name"] = "Alpha";
                settings["Tenants:Bootstrap:RequireAdministrator"] = "false";
            },
            store: store);

        await using (var scope = multi.Services.CreateAsyncScope())
        {
            var tenant = await scope.ServiceProvider.GetRequiredService<ITenantLookup>().GetAsync(ConformanceFixture.TenantA, default);
            Assert.NotNull(tenant);
        }

        var client = multi.Client(IdentityHost.Admin);
        var access = await OkAsync(await client.GetAsync("/api/v1/me/access"));
        Assert.Equal("multi", access.GetProperty("tenancy").GetString());
        Assert.Equal(ConformanceFixture.TenantA, access.GetProperty("tenantId").GetGuid());

        // The role made in single is there, with the same id.
        Assert.Equal("Clerks", (await OkAsync(await client.GetAsync($"/api/v1/roles/{roleId}"))).GetProperty("name").GetString());

        // The identity module's subscriber of tenants.tenant.created runs (the outbox delivers it) and only ensures the administrator role that single made: one role, and one invitation of the first
        // administrator, as single left it.
        await multi.WaitForOutboxAsync("tenants.tenant.created");
        Assert.Empty(multi.Errors);
        // The users of tenant A are exactly the ones single left (the multi host seeds tenant B's administrator as well, in tenant B, which this list does not show).
        Assert.Equal(usersBefore, await UsersAsync(client));
        var users = await OkAsync(await client.GetAsync("/api/v1/users?q=first"));
        var first = Assert.Single(users.GetProperty("items").EnumerateArray());
        Assert.Equal("invited", first.GetProperty("status").GetString());
        var roles = (await OkAsync(await client.GetAsync("/api/v1/roles?limit=200"))).GetProperty("items").EnumerateArray().Select(static r => r.GetProperty("name").GetString()).ToList();
        Assert.Single(roles, static n => n == "Clerks");

        // A token without a tenant claim is a host principal's again: a tenant-scoped operation needs a tenant (which is why the identity provider must add the claim before the switch).
        var hostToken = await multi.ClientWithoutTenant(IdentityHost.Admin).GetAsync("/api/v1/users");
        Assert.Equal(HttpStatusCode.BadRequest, hostToken.StatusCode);
        Assert.Equal("Eolent.TenantRequired", (await IdentityHost.ReadAsync(hostToken)).GetProperty("code").GetString());
    }
}
