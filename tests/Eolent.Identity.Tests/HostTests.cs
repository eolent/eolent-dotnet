using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Identity.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Eolent.Tenants.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Identity.Tests;

/// <summary>The host side: operators that sign in with a token that has no tenant, host roles, the host administrator, and the one guarded act of an operator in a tenant.</summary>
public sealed class HostTests : IDisposable
{
    private static readonly string[] ManageOperators = ["Identity.HostOperators.Manage"];

    private readonly IdentityHost _host = new(settings =>
    {
        // The test issuer is the external provider here: every token is mapped, so there is no pass-through issuer and no tenant principal; the first operator comes from the bootstrap.
        settings.Remove("Identity:Issuers:0:Issuer");
        settings["Identity:Bootstrap:HostOperators:0:Issuer"] = TestTokenIssuer.Issuer;
        settings["Identity:Bootstrap:HostOperators:0:Subject"] = "op-1";
        settings["Identity:Bootstrap:HostOperators:0:DisplayName"] = "First operator";
    });

    public void Dispose() => _host.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private HttpClient Operator(string subject) => _host.ClientWith(new Dictionary<string, object> { ["sub"] = subject });

    private static HttpRequestMessage Request(HttpMethod method, string url, object? body = null)
        => new(method, url) { Content = body is null ? null : IdentityHost.Json(body) };

    private async Task<JsonElement> OkAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode} instead of {(int)expected}: {await response.Content.ReadAsStringAsync()} {string.Join(Environment.NewLine, _host.Errors)}");
        return expected == HttpStatusCode.NoContent ? default : await IdentityHost.ReadAsync(response);
    }

    private async Task<string> CreateOperatorAsync(HttpClient admin, string subject)
        => (await OkAsync(await admin.SendAsync(Request(HttpMethod.Post, "/api/v1/host/operators", new { issuer = TestTokenIssuer.Issuer, subject })), HttpStatusCode.Created)).GetProperty("id").GetString()!;

    private async Task<string> HostAdministratorRoleAsync(HttpClient admin)
        => (await OkAsync(await admin.GetAsync("/api/v1/host/roles"))).GetProperty("items").EnumerateArray().Single(static r => r.GetProperty("isAdministrator").GetBoolean()).GetProperty("id").GetString()!;

    [Fact]
    public async Task The_bootstrapped_operator_signs_in_with_a_token_that_has_no_tenant_and_holds_every_host_permission()
    {
        var admin = Operator("op-1");
        var operators = (await OkAsync(await admin.GetAsync("/api/v1/host/operators"))).GetProperty("items").EnumerateArray().ToList();
        var first = Assert.Single(operators);
        Assert.Equal(("op-1", "active", "First operator"), (first.GetProperty("subject").GetString(), first.GetProperty("status").GetString(), first.GetProperty("displayName").GetString()));
        Assert.Single(first.GetProperty("roleIds").EnumerateArray());

        var roles = (await OkAsync(await admin.GetAsync("/api/v1/host/roles"))).GetProperty("items").EnumerateArray().ToList();
        var permissions = Assert.Single(roles).GetProperty("permissions").EnumerateArray().Select(static p => p.GetString()).ToList();
        Assert.Contains("Identity.HostOperators.Manage", permissions);
        Assert.Contains("Tenants.Tenants.Switch", permissions);
        Assert.DoesNotContain("Identity.Users.Read", permissions);
    }

    [Fact]
    public async Task An_operator_nobody_registered_and_a_disabled_one_get_no_way_in()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Operator("stranger").GetAsync("/api/v1/host/operators")).StatusCode);

        var admin = Operator("op-1");
        var id = await CreateOperatorAsync(admin, "op-2");
        Assert.Equal(HttpStatusCode.Forbidden, (await Operator("op-2").GetAsync("/api/v1/host/operators")).StatusCode);
        await OkAsync(await admin.PostAsync($"/api/v1/host/operators/{id}/actions/disable", null));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Operator("op-2").GetAsync("/api/v1/host/operators")).StatusCode);
        await OkAsync(await admin.PostAsync($"/api/v1/host/operators/{id}/actions/enable", null));
        Assert.Equal(HttpStatusCode.Forbidden, (await Operator("op-2").GetAsync("/api/v1/host/operators")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.SendAsync(Request(HttpMethod.Post, "/api/v1/host/operators", new { issuer = TestTokenIssuer.Issuer, subject = "op-2" }))).StatusCode);
    }

    [Fact]
    public async Task A_host_role_holds_only_host_permissions_and_gives_them_to_its_operators()
    {
        var admin = Operator("op-1");
        var id = await CreateOperatorAsync(admin, "op-3");
        var role = (await OkAsync(await admin.SendAsync(Request(HttpMethod.Post, "/api/v1/host/roles", new { name = "Operators manager" })), HttpStatusCode.Created)).GetProperty("id").GetString()!;

        // A tenant permission or an unknown one cannot be in a host role, and a failed request grants nothing.
        foreach (var bad in new[] { "Identity.Users.Read", "No.Such.Permission" })
        {
            var refused = await admin.SendAsync(Request(HttpMethod.Post, $"/api/v1/host/roles/{role}/grants", new { permissions = new[] { ManageOperators[0], bad } }));
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("UnknownValue", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await Operator("op-3").GetAsync("/api/v1/host/operators")).StatusCode);
        await OkAsync(await admin.SendAsync(Request(HttpMethod.Post, $"/api/v1/host/roles/{role}/grants", new { permissions = ManageOperators })));
        await OkAsync(await admin.PutAsync($"/api/v1/host/operators/{id}/roles/{role}", null));
        await Task.Delay(20);
        Assert.Equal(HttpStatusCode.OK, (await Operator("op-3").GetAsync("/api/v1/host/operators")).StatusCode);

        // It holds that permission and nothing else: it cannot manage roles.
        Assert.Equal(HttpStatusCode.Forbidden, (await Operator("op-3").GetAsync("/api/v1/host/roles")).StatusCode);

        // A role that is held cannot be deleted; take it away first.
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/v1/host/roles/{role}")).StatusCode);
        await OkAsync(await admin.DeleteAsync($"/api/v1/host/operators/{id}/roles/{role}"), HttpStatusCode.NoContent);
        await OkAsync(await admin.DeleteAsync($"/api/v1/host/roles/{role}"), HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task The_host_administrator_role_cannot_be_changed_and_the_last_active_host_administrator_cannot_be_removed()
    {
        var admin = Operator("op-1");
        var roleId = await HostAdministratorRoleAsync(admin);
        var first = (await OkAsync(await admin.GetAsync("/api/v1/host/operators"))).GetProperty("items").EnumerateArray().Single().GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/v1/host/roles/{roleId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.SendAsync(Request(HttpMethod.Post, $"/api/v1/host/roles/{roleId}/grants", new { permissions = ManageOperators }))).StatusCode);
        var last = await admin.DeleteAsync($"/api/v1/host/operators/{first}/roles/{roleId}");
        Assert.Equal(HttpStatusCode.Conflict, last.StatusCode);
        Assert.Contains("Identity.HostRoles.LastAdministrator", await last.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/v1/host/operators/{first}/actions/disable", null)).StatusCode);

        // With a second active administrator the first may step down.
        var second = await CreateOperatorAsync(admin, "op-4");
        await OkAsync(await admin.PutAsync($"/api/v1/host/operators/{second}/roles/{roleId}", null));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/v1/host/operators/{first}/roles/{roleId}")).StatusCode);
    }

    [Fact]
    public async Task A_host_operator_holds_no_tenant_permission_and_a_tenant_operation_needs_a_tenant()
    {
        var access = await Operator("op-1").GetAsync("/api/v1/users");
        Assert.Equal(HttpStatusCode.BadRequest, access.StatusCode);
        Assert.Contains("TenantRequired", await access.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_operator_invites_the_administrator_of_a_tenant_through_its_own_permission_and_nothing_else_in_the_tenant()
    {
        Guid tenantId;
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            tenantId = (await scope.ServiceProvider.GetRequiredService<TenantService>().CreateAsync(new CreateTenant("omega", "Omega"), CancellationToken.None)).Id;
        }

        var admin = Operator("op-1");
        var missing = await admin.SendAsync(Request(HttpMethod.Post, $"/api/v1/tenants/{Guid.NewGuid()}/administrators", new { email = "boss@omega.example" }));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.SendAsync(Request(HttpMethod.Post, $"/api/v1/tenants/{tenantId}/administrators", new { email = "not an address" }))).StatusCode);

        // An operator without the permission is refused, whoever it is.
        var otherId = await CreateOperatorAsync(admin, "op-5");
        Assert.Equal(HttpStatusCode.Forbidden, (await Operator("op-5").SendAsync(Request(HttpMethod.Post, $"/api/v1/tenants/{tenantId}/administrators", new { email = "boss@omega.example" }))).StatusCode);
        Assert.NotEmpty(otherId);

        await OkAsync(await admin.SendAsync(Request(HttpMethod.Post, $"/api/v1/tenants/{tenantId}/administrators", new { email = "Boss@Omega.Example" })), HttpStatusCode.NoContent);
        await OkAsync(await admin.SendAsync(Request(HttpMethod.Post, $"/api/v1/tenants/{tenantId}/administrators", new { email = "boss@omega.example" })), HttpStatusCode.NoContent);

        await using var check = _host.Services.CreateAsyncScope();
        using var tenant = AmbientTenantContext.Use(tenantId);
        var service = check.ServiceProvider.GetRequiredService<IdentityService>();
        var user = Assert.Single((await service.ListUsersAsync(10, null, [], null, CancellationToken.None)).Items);
        Assert.Equal("boss@omega.example", user.Email);
        var adminRole = (await service.ListRolesAsync(10, null, CancellationToken.None)).Items.Single(static r => r.IsAdministrator);
        Assert.Contains(adminRole.Id, (await service.RoleIdsOfAsync([user.Id], CancellationToken.None))[user.Id]);
    }

    [Fact]
    public async Task The_tenants_say_whether_they_have_an_administrator_and_only_their_own()
    {
        var admin = Operator("op-1");
        var omega = await CreateTenantAsync("report-omega");
        var sigma = await CreateTenantAsync("report-sigma");
        Assert.Equal("none", await AdministratorAsync(admin, omega));

        // An invitation of one tenant is not the other's.
        await OkAsync(await admin.SendAsync(Request(HttpMethod.Post, $"/api/v1/tenants/{omega}/administrators", new { email = "boss@omega.example" })), HttpStatusCode.NoContent);
        Assert.Equal("invited", await AdministratorAsync(admin, omega));
        Assert.Equal("none", await AdministratorAsync(admin, sigma));

        // The administrator can act once active, and cannot once disabled. The list says what the read of one says.
        await SetStatusAsync(omega, PrincipalStatus.Active);
        Assert.Equal("active", await AdministratorAsync(admin, omega));
        var listed = (await OkAsync(await admin.GetAsync("/api/v1/tenants?limit=200"))).GetProperty("items").EnumerateArray()
            .ToDictionary(static t => t.GetProperty("id").GetGuid(), static t => t.GetProperty("administrator").GetString());
        Assert.Equal("active", listed[omega]);
        Assert.Equal("none", listed[sigma]);

        await SetStatusAsync(omega, PrincipalStatus.Disabled);
        Assert.Equal("none", await AdministratorAsync(admin, omega));
    }

    private async Task<Guid> CreateTenantAsync(string slug)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<TenantService>().CreateAsync(new CreateTenant(slug, slug), CancellationToken.None)).Id;
    }

    private async Task<string?> AdministratorAsync(HttpClient client, Guid tenantId)
        => (await OkAsync(await client.GetAsync($"/api/v1/tenants/{tenantId}"))).GetProperty("administrator").GetString();

    private async Task SetStatusAsync(Guid tenantId, PrincipalStatus status)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        using var tenant = AmbientTenantContext.Use(tenantId);
        var context = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
        var principal = await context.Set<Principal>().SingleAsync();
        principal.Status = status;
        await context.SaveChangesAsync();
    }
}
