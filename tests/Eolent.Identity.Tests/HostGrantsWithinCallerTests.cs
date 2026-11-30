using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Identity.Tests;

/// <summary>
/// A grantor gives only what they hold, for the host roles too (spec/permissions.md section 2, ADR 0011): a host operator who may manage host roles and operators cannot give itself or anyone
/// a host permission it does not hold, and only a caller who holds every host permission gives or takes the host administrator role.
/// </summary>
public sealed class HostGrantsWithinCallerTests : IDisposable
{
    private static readonly string[] ManagerPermissions = ["Identity.HostRoles.Manage", "Identity.HostOperators.Manage"];
    private static readonly string[] SwitchOnly = ["Tenants.Tenants.Switch"];
    private static readonly string[] RolesManageOnly = ["Identity.HostRoles.Manage"];

    private readonly IdentityHost _host = new(settings =>
    {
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

    private async Task<string> OperatorAsync(HttpClient admin, string subject)
        => (await OkAsync(await admin.SendAsync(Request(HttpMethod.Post, "/api/v1/host/operators", new { issuer = TestTokenIssuer.Issuer, subject })), HttpStatusCode.Created)).GetProperty("id").GetString()!;

    private async Task<string> RoleAsync(HttpClient client, string name, params string[] permissions)
    {
        var id = (await OkAsync(await client.SendAsync(Request(HttpMethod.Post, "/api/v1/host/roles", new { name })), HttpStatusCode.Created)).GetProperty("id").GetString()!;
        if (permissions.Length > 0)
        {
            await OkAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/host/roles/{id}/grants", new { permissions })));
        }

        return id;
    }

    private async Task<string> AdministratorRoleAsync(HttpClient admin)
        => (await OkAsync(await admin.GetAsync("/api/v1/host/roles"))).GetProperty("items").EnumerateArray().Single(static r => r.GetProperty("isAdministrator").GetBoolean()).GetProperty("id").GetString()!;

    /// <summary>An operator that may manage host roles and operators and holds nothing else; the administrator makes it.</summary>
    private async Task<(HttpClient Manager, string Id)> ManagerAsync(HttpClient admin)
    {
        var id = await OperatorAsync(admin, "manager");
        var role = await RoleAsync(admin, "Managers", ManagerPermissions);
        await OkAsync(await admin.SendAsync(Request(HttpMethod.Put, $"/api/v1/host/operators/{id}/roles/{role}")));
        return (Operator("manager"), id);
    }

    /// <summary>The permission that an item's detail names ("You do not hold the permission X, so you cannot give it."); a different wording fails here, with the text.</summary>
    private static string PermissionOf(string detail)
    {
        var match = System.Text.RegularExpressions.Regex.Match(detail, @"permission (?<name>[A-Za-z0-9.]+),");
        Assert.True(match.Success, $"The detail does not name a permission: {detail}");
        return match.Groups["name"].Value;
    }

    private static async Task<string[]> RefusedPermissionsAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await IdentityHost.ReadAsync(response);
        Assert.Equal("Eolent.PermissionNotHeld", body.GetProperty("code").GetString());
        return [.. body.GetProperty("errors").EnumerateArray().Select(static i => PermissionOf(i.GetProperty("detail").GetString()!))];
    }

    [Fact]
    public async Task A_host_role_manager_cannot_grant_a_host_permission_it_does_not_hold_and_can_grant_one_it_holds()
    {
        var admin = Operator("op-1");
        var (manager, _) = await ManagerAsync(admin);
        var role = await RoleAsync(manager, "Readers");

        // The path of finding S1, on the host side: a role, a grant of a permission the manager lacks (the permission to act inside any tenant), then the assignment would follow.
        var refused = await manager.SendAsync(Request(HttpMethod.Post, $"/api/v1/host/roles/{role}/grants", new { permissions = SwitchOnly }));
        Assert.Equal(SwitchOnly, await RefusedPermissionsAsync(refused));
        Assert.Empty((await OkAsync(await admin.GetAsync($"/api/v1/host/roles"))).GetProperty("items").EnumerateArray().Single(r => r.GetProperty("id").GetString() == role).GetProperty("permissions").EnumerateArray());

        await OkAsync(await manager.SendAsync(Request(HttpMethod.Post, $"/api/v1/host/roles/{role}/grants", new { permissions = RolesManageOnly })));
    }

    [Fact]
    public async Task A_host_role_manager_assigns_a_role_whose_permissions_it_all_holds_and_not_one_that_has_more_to_itself_or_anyone()
    {
        var admin = Operator("op-1");
        var (manager, managerId) = await ManagerAsync(admin);
        var other = await OperatorAsync(admin, "other");
        var narrow = await RoleAsync(admin, "Narrow", "Identity.HostRoles.Manage");
        var wide = await RoleAsync(admin, "Wide", "Identity.HostRoles.Manage", "Tenants.Tenants.Switch");

        await OkAsync(await manager.SendAsync(Request(HttpMethod.Put, $"/api/v1/host/operators/{other}/roles/{narrow}")));
        Assert.Equal(SwitchOnly, await RefusedPermissionsAsync(await manager.SendAsync(Request(HttpMethod.Put, $"/api/v1/host/operators/{other}/roles/{wide}"))));
        Assert.Equal(SwitchOnly, await RefusedPermissionsAsync(await manager.SendAsync(Request(HttpMethod.Put, $"/api/v1/host/operators/{managerId}/roles/{wide}"))));
    }

    [Fact]
    public async Task Only_a_caller_who_holds_every_host_permission_gives_or_takes_the_host_administrator_role()
    {
        var admin = Operator("op-1");
        var (manager, managerId) = await ManagerAsync(admin);
        var administrator = await AdministratorRoleAsync(admin);
        var second = await OperatorAsync(admin, "second");

        var refused = await RefusedPermissionsAsync(await manager.SendAsync(Request(HttpMethod.Put, $"/api/v1/host/operators/{managerId}/roles/{administrator}")));
        Assert.Contains("Tenants.Tenants.Switch", refused);
        Assert.DoesNotContain("Identity.HostRoles.Manage", refused);

        // An administrator can, and now two exist, so that the last-administrator rule does not hide what comes next.
        await OkAsync(await admin.SendAsync(Request(HttpMethod.Put, $"/api/v1/host/operators/{second}/roles/{administrator}")));
        await RefusedPermissionsAsync(await manager.SendAsync(Request(HttpMethod.Delete, $"/api/v1/host/operators/{second}/roles/{administrator}")));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.SendAsync(Request(HttpMethod.Delete, $"/api/v1/host/operators/{second}/roles/{administrator}"))).StatusCode);
    }

    [Fact]
    public async Task A_host_role_manager_may_still_take_an_ordinary_role_from_an_operator()
    {
        var admin = Operator("op-1");
        var (manager, _) = await ManagerAsync(admin);
        var other = await OperatorAsync(admin, "other");
        var wide = await RoleAsync(admin, "Wide", "Tenants.Tenants.Switch");
        await OkAsync(await admin.SendAsync(Request(HttpMethod.Put, $"/api/v1/host/operators/{other}/roles/{wide}")));

        // Taking is not giving: it is not bound by the rule.
        Assert.Equal(HttpStatusCode.NoContent, (await manager.SendAsync(Request(HttpMethod.Delete, $"/api/v1/host/operators/{other}/roles/{wide}"))).StatusCode);
    }

    [Fact]
    public async Task Code_without_a_caller_cannot_give_a_host_role_even_one_with_no_permissions()
    {
        var admin = Operator("op-1");
        var operatorId = Guid.Parse(await OperatorAsync(admin, "other"));
        var empty = Guid.Parse(await RoleAsync(admin, "Empty"));

        await using var scope = _host.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<HostService>();
        var refused = await Assert.ThrowsAsync<EolentException>(() => service.AssignAsync(operatorId, empty, CancellationToken.None));
        Assert.Equal("Eolent.Forbidden", refused.Code);
    }
}
