using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Identity.Tests;

/// <summary>
/// A grantor gives only what they hold (spec/permissions.md section 2, ADR 0011; finding S1 of the first security review): a user who may create roles, grant and assign
/// roles cannot give themselves, or anyone, a permission they do not hold, and only a caller who holds every tenant permission can give the administrator role.
/// </summary>
public sealed class GrantsWithinCallerTests : IDisposable
{
    /// <summary>The role manager of tenant A: the manager permissions of identity, and one more permission (reading the audit log) that it may delegate.</summary>
    private static readonly Guid Manager = Guid.Parse("a0000000-0000-4000-8000-0000000000dd");

    private const string Delegable = "Audit.AuditLogs.Read";

    private static readonly string[] DisableOnly = ["Identity.Users.Disable"];

    private readonly IdentityHost _host = new(settings =>
    {
        settings["Identity:Seed:Principals:4:TenantId"] = ConformanceFixture.TenantA.ToString();
        settings["Identity:Seed:Principals:4:PrincipalId"] = Manager.ToString();
        settings["Identity:Seed:Principals:4:Email"] = "manager@alpha.example";
        string[] permissions = ["Identity.Roles.Create", "Identity.Roles.Read", "Identity.Roles.Grant", "Identity.Users.AssignRoles", "Identity.Users.Invite", "Identity.Users.Read", Delegable];
        for (var i = 0; i < permissions.Length; i++)
        {
            settings[$"Identity:Seed:Principals:4:Permissions:{i}"] = permissions[i];
        }
    });

    public void Dispose() => _host.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private static HttpRequestMessage Request(HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = IdentityHost.Json(body);
        }

        request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString());
        return request;
    }

    private async Task<JsonElement> OkAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode} instead of {(int)expected}: {await response.Content.ReadAsStringAsync()} {string.Join(Environment.NewLine, _host.Errors)}");
        return expected == HttpStatusCode.NoContent ? default : await IdentityHost.ReadAsync(response);
    }

    private async Task<string> RoleAsync(HttpClient client, string name, params string[] permissions)
    {
        var id = (await OkAsync(await client.SendAsync(Request(HttpMethod.Post, "/api/v1/roles", new { name })), HttpStatusCode.Created)).GetProperty("id").GetString()!;
        if (permissions.Length > 0)
        {
            await OkAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/roles/{id}/grants", new { permissions })));
        }

        return id;
    }

    private async Task<string> UserAsync(HttpClient client, string email, params string[] roleIds)
        => (await OkAsync(await client.SendAsync(Request(HttpMethod.Post, "/api/v1/users", new { email, roleIds })), HttpStatusCode.Created)).GetProperty("id").GetString()!;

    private async Task<string> AdministratorRoleAsync(HttpClient admin)
        => (await OkAsync(await admin.GetAsync("/api/v1/roles"))).GetProperty("items").EnumerateArray().First(static r => r.GetProperty("isAdministrator").GetBoolean()).GetProperty("id").GetString()!;

    /// <summary>The permission that an item's detail names ("You do not hold the permission X, so you cannot give it.").</summary>
    private static string PermissionOf(string detail)
        => detail.Split("permission ", 2)[1].Split(',')[0];

    private static async Task<(string Code, string[] Permissions, string?[] Pointers)> RefusalAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await IdentityHost.ReadAsync(response);
        var items = body.GetProperty("errors").EnumerateArray().ToList();
        Assert.All(items, static i => Assert.Equal("Eolent.PermissionNotHeld", i.GetProperty("code").GetString()));
        return (
            body.GetProperty("code").GetString()!,
            [.. items.Select(static i => PermissionOf(i.GetProperty("detail").GetString()!))],
            [.. items.Select(static i => i.TryGetProperty("pointer", out var p) ? p.GetString() : null)]);
    }

    [Fact]
    public async Task A_role_manager_cannot_grant_a_permission_they_do_not_hold_and_nothing_is_granted()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var manager = _host.Client(Manager);
        var role = await RoleAsync(manager, "Clerks");

        var refused = await manager.SendAsync(Request(HttpMethod.Post, $"/api/v1/roles/{role}/grants", new { permissions = DisableOnly }));
        var (code, permissions, pointers) = await RefusalAsync(refused);
        Assert.Equal("Eolent.PermissionNotHeld", code);
        Assert.Equal(["Identity.Users.Disable"], permissions);
        Assert.Equal("/permissions/0", Assert.Single(pointers));
        Assert.Empty((await OkAsync(await admin.GetAsync($"/api/v1/roles/{role}"))).GetProperty("permissions").EnumerateArray());
    }

    [Fact]
    public async Task A_role_manager_can_grant_a_permission_they_hold_and_a_mixed_request_grants_nothing()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var manager = _host.Client(Manager);
        var role = await RoleAsync(manager, "Clerks");

        var mixed = await manager.SendAsync(Request(HttpMethod.Post, $"/api/v1/roles/{role}/grants", new { permissions = new[] { Delegable, "Identity.Users.Disable", "Identity.Users.Update" } }));
        var (_, permissions, pointers) = await RefusalAsync(mixed);
        Assert.Equal(["Identity.Users.Disable", "Identity.Users.Update"], permissions);
        Assert.Equal(2, pointers.Length);
        Assert.Equal("/permissions/1", pointers[0]);
        Assert.Equal("/permissions/2", pointers[1]);
        Assert.Empty((await OkAsync(await admin.GetAsync($"/api/v1/roles/{role}"))).GetProperty("permissions").EnumerateArray());

        await OkAsync(await manager.SendAsync(Request(HttpMethod.Post, $"/api/v1/roles/{role}/grants", new { permissions = new[] { Delegable } })));
        Assert.Equal([Delegable], (await OkAsync(await admin.GetAsync($"/api/v1/roles/{role}"))).GetProperty("permissions").EnumerateArray().Select(static p => p.GetString()!));
    }

    [Fact]
    public async Task A_role_manager_cannot_reach_a_permission_they_lack_by_creating_a_role_granting_and_assigning_it_to_themselves()
    {
        // The path of finding S1: create a role, grant it a permission the user does not hold, assign it to themselves. The second call refuses, so there is nothing to assign.
        var manager = _host.Client(Manager);
        var role = await RoleAsync(manager, "Mine");
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.SendAsync(Request(HttpMethod.Post, $"/api/v1/roles/{role}/grants", new { permissions = DisableOnly }))).StatusCode);

        // A role that already has more than the manager holds cannot be assigned to the manager either (it was made by an administrator).
        var admin = _host.Client(IdentityHost.Admin);
        var wide = await RoleAsync(admin, "Wide", "Identity.Users.Disable", Delegable);
        var self = await manager.SendAsync(Request(HttpMethod.Put, $"/api/v1/users/{Manager}/roles/{wide}"));
        var (_, permissions, pointers) = await RefusalAsync(self);
        Assert.Equal(["Identity.Users.Disable"], permissions);
        Assert.Null(Assert.Single(pointers));
    }

    [Fact]
    public async Task A_role_manager_assigns_a_role_whose_permissions_they_all_hold_and_not_one_that_has_more()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var manager = _host.Client(Manager);
        var narrow = await RoleAsync(admin, "Narrow", Delegable);
        var wide = await RoleAsync(admin, "Wide", Delegable, "Identity.Users.Disable");
        var empty = await RoleAsync(admin, "Empty");
        var user = await UserAsync(admin, "someone@alpha.example");

        await OkAsync(await manager.SendAsync(Request(HttpMethod.Put, $"/api/v1/users/{user}/roles/{narrow}")));
        await OkAsync(await manager.SendAsync(Request(HttpMethod.Put, $"/api/v1/users/{user}/roles/{empty}")));
        var refused = await manager.SendAsync(Request(HttpMethod.Put, $"/api/v1/users/{user}/roles/{wide}"));
        Assert.Equal(["Identity.Users.Disable"], (await RefusalAsync(refused)).Permissions);
        var roles = (await OkAsync(await admin.GetAsync($"/api/v1/users/{user}"))).GetProperty("roleIds").EnumerateArray().Select(static r => r.GetString()!).ToList();
        Assert.Contains(narrow, roles);
        Assert.DoesNotContain(wide, roles);
    }

    [Fact]
    public async Task A_user_is_not_invited_with_a_role_the_caller_may_not_give()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var manager = _host.Client(Manager);
        var wide = await RoleAsync(admin, "Wide", "Identity.Users.Disable");
        var narrow = await RoleAsync(admin, "Narrow", Delegable);

        var refused = await manager.SendAsync(Request(HttpMethod.Post, "/api/v1/users", new { email = "new@alpha.example", roleIds = new[] { narrow, wide } }));
        Assert.Equal(["Identity.Users.Disable"], (await RefusalAsync(refused)).Permissions);
        // Nothing was created: the address is still free.
        await UserAsync(manager, "new@alpha.example", narrow);
    }

    [Fact]
    public async Task An_unknown_role_id_is_reported_only_after_the_permissions_of_the_roles_that_exist_are_checked()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var manager = _host.Client(Manager);
        var wide = await RoleAsync(admin, "Wide", "Identity.Users.Disable");
        var unknown = Guid.NewGuid().ToString();

        // An unknown id named beside a role the caller may not give does not change the refusal.
        var refused = await manager.SendAsync(Request(HttpMethod.Post, "/api/v1/users", new { email = "probe@alpha.example", roleIds = new[] { wide, unknown } }));
        Assert.Equal(["Identity.Users.Disable"], (await RefusalAsync(refused)).Permissions);

        // With nothing to refuse for the roles that exist, the unknown id is a validation error as before.
        var invalid = await manager.SendAsync(Request(HttpMethod.Post, "/api/v1/users", new { email = "probe@alpha.example", roleIds = new[] { unknown } }));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("Eolent.Validation.UnknownValue", (await IdentityHost.ReadAsync(invalid)).GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData(null)]
    public async Task A_role_id_that_names_no_role_is_a_validation_error_at_its_place_in_the_list(string? bad)
    {
        var admin = _host.Client(IdentityHost.Admin);
        var role = await RoleAsync(admin, "Readers", "Identity.Users.Read");

        foreach (var id in new[] { bad, Guid.NewGuid().ToString() })
        {
            var refused = await admin.SendAsync(Request(HttpMethod.Post, "/api/v1/users", new { email = "probe@alpha.example", roleIds = new[] { role, id } }));
            var body = await IdentityHost.ReadAsync(refused);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("Eolent.Validation", body.GetProperty("code").GetString());
            Assert.Equal("/roleIds/1", body.GetProperty("errors")[0].GetProperty("pointer").GetString());
        }
    }

    [Fact]
    public async Task Only_a_caller_who_holds_every_tenant_permission_gives_or_takes_the_administrator_role()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var manager = _host.Client(Manager);
        var administrator = await AdministratorRoleAsync(admin);
        var user = await UserAsync(admin, "second@alpha.example");

        var refused = await manager.SendAsync(Request(HttpMethod.Put, $"/api/v1/users/{user}/roles/{administrator}"));
        var (_, permissions, _) = await RefusalAsync(refused);
        Assert.Contains("Identity.Users.Disable", permissions);
        Assert.DoesNotContain(Delegable, permissions);
        var viaInvitation = await manager.SendAsync(Request(HttpMethod.Post, "/api/v1/users", new { email = "third@alpha.example", roleIds = new[] { administrator } }));
        await RefusalAsync(viaInvitation);

        // An administrator can: the second administrator now exists, so that the last-administrator rule does not hide what is tested next.
        await OkAsync(await admin.SendAsync(Request(HttpMethod.Put, $"/api/v1/users/{user}/roles/{administrator}")));
        var demote = await manager.SendAsync(Request(HttpMethod.Delete, $"/api/v1/users/{user}/roles/{administrator}"));
        await RefusalAsync(demote);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.SendAsync(Request(HttpMethod.Delete, $"/api/v1/users/{user}/roles/{administrator}"))).StatusCode);
    }

    [Fact]
    public async Task A_role_manager_may_still_take_an_ordinary_role_from_a_user_and_an_administrator_may_give_anything()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var manager = _host.Client(Manager);
        var wide = await RoleAsync(admin, "Wide", "Identity.Users.Disable");
        var user = await UserAsync(admin, "holder@alpha.example", wide);

        // Taking is not giving: it is not bound by the rule (spec/permissions.md section 2).
        Assert.Equal(HttpStatusCode.NoContent, (await manager.SendAsync(Request(HttpMethod.Delete, $"/api/v1/users/{user}/roles/{wide}"))).StatusCode);
        await OkAsync(await admin.SendAsync(Request(HttpMethod.Put, $"/api/v1/users/{user}/roles/{wide}")));
    }

    [Fact]
    public async Task The_refusal_names_the_first_permission_in_its_detail_and_is_an_error_of_the_platform()
    {
        var manager = _host.Client(Manager);
        var role = await RoleAsync(manager, "Clerks");
        var refused = await manager.SendAsync(Request(HttpMethod.Post, $"/api/v1/roles/{role}/grants", new { permissions = DisableOnly }));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("application/problem+json", refused.Content.Headers.ContentType?.MediaType);
        var body = await IdentityHost.ReadAsync(refused);
        Assert.Equal("urn:eolent:error:Eolent.PermissionNotHeld", body.GetProperty("type").GetString());
        Assert.Contains("Identity.Users.Disable", body.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal("Identity.Users.Disable", PermissionOf(body.GetProperty("errors")[0].GetProperty("detail").GetString()!));
    }

    [Fact]
    public async Task A_refused_grant_is_audited_as_a_denied_attempt_of_the_manager()
    {
        var manager = _host.Client(Manager);
        var role = await RoleAsync(manager, "Clerks");
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.SendAsync(Request(HttpMethod.Post, $"/api/v1/roles/{role}/grants", new { permissions = DisableOnly }))).StatusCode);

        var dispatcher = new OutboxDispatcher(_host.Services.GetRequiredService<IServiceScopeFactory>(), new OutboxOptions(), TimeProvider.System, _host.Services.GetRequiredService<ILogger<OutboxDispatcher>>());
        await dispatcher.DispatchDueAsync(default);
        var list = await OkAsync(await _host.Client(IdentityHost.Admin).GetAsync("/api/v1/audit-logs?filter[outcome]=denied&limit=100"));
        var entries = list.GetProperty("items").EnumerateArray().Where(e => e.GetProperty("actor").GetProperty("id").GetString() == Manager.ToString()).ToList();
        var entry = Assert.Single(entries);
        Assert.Equal("denied", entry.GetProperty("outcome").GetString());
        Assert.Contains("Grant", entry.GetProperty("operation").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Code_without_a_caller_cannot_grant_or_assign_even_a_role_with_no_permissions()
    {
        // A job or a handler has no caller: the guarded methods refuse (the exempt paths of the first administrator and the seed do not come through them).
        await using var scope = _host.Services.CreateAsyncScope();
        using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        var service = scope.ServiceProvider.GetRequiredService<IdentityService>();
        var role = await service.CreateRoleAsync(new CreateRole("Made by a job"), CancellationToken.None);
        var user = (await service.ListUsersAsync(10, null, [], null, CancellationToken.None)).Items[0];

        var assign = await Assert.ThrowsAsync<EolentException>(() => service.AssignAsync(user, role, CancellationToken.None));
        Assert.Equal("Eolent.Forbidden", assign.Code);
        var grant = await Assert.ThrowsAsync<EolentException>(() => service.GrantAsync(role, new GrantPermissions([Delegable]), CancellationToken.None));
        Assert.Equal("Eolent.Forbidden", grant.Code);
        var invite = await Assert.ThrowsAsync<EolentException>(() => service.InviteAsync(new InviteUser("job@alpha.example", null, [role.Id]), CancellationToken.None));
        Assert.Equal("Eolent.Forbidden", invite.Code);
    }
}
