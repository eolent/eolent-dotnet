using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Identity.Api;
using Eolent.Kernel.Testing;

namespace Eolent.Identity.Tests;

/// <summary>Assignments from groups (hub spec/permissions.md section 2, ADR 0016): the groups claim of a token gives and takes tenant roles.</summary>
public sealed class GroupRolesTests : IAsyncDisposable
{
    private readonly IdentityHost _host = new(settings =>
    {
        settings["Identity:GroupRoles:TenantRoles:clerks"] = "Clerk";
        settings["Identity:GroupRoles:TenantRoles:admins"] = "@administrator";

        // Every token reaches the database, so the tests see each step.
        settings["Identity:PrincipalCacheDuration"] = "00:00:00";
    });

    private static readonly string[] Clerks = ["clerks"];
    private static readonly string[] ClerksAndUnmapped = ["clerks", "unmapped"];
    private static readonly string[] Admins = ["admins"];
    private static readonly string[] None = [];
    private static readonly object[] Mixed = ["clerks", 7];

    private readonly long _start = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    // A token of the user (the test issuer passes as it is, so the subject is the principal id) with groups (null: no groups claim), issued at the start plus offset seconds.
    private async Task<HttpStatusCode> SignInAsync(Guid user, object? groups, int offset = 0, TimeSpan? lifetime = null)
    {
        var claims = new Dictionary<string, object> { ["sub"] = user.ToString(), ["tenant_id"] = ConformanceFixture.TenantA.ToString(), ["iat"] = _start + offset };
        if (groups is not null)
        {
            claims["groups"] = groups;
        }

        return (await _host.ClientWith(claims, lifetime ?? TimeSpan.FromSeconds(50)).GetAsync("/api/v1/me/access")).StatusCode;
    }

    private HttpClient Admin => _host.Client(IdentityHost.Admin);

    private Guid? _user;

    // An invited user with no role, the same one for the whole test.
    private async Task<Guid> UserAsync()
    {
        if (_user is { } user)
        {
            return user;
        }

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/users") { Content = IdentityHost.Json(new { email = "grouped@alpha.example" }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await Admin.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        _user = Guid.Parse((await IdentityHost.ReadAsync(response)).GetProperty("id").GetString()!);
        return _user.Value;
    }

    private async Task<string> RoleAsync(string name)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/roles") { Content = IdentityHost.Json(new { name }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await Admin.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await IdentityHost.ReadAsync(response)).GetProperty("id").GetString()!;
    }

    private async Task<string> AdministratorRoleAsync()
        => (await IdentityHost.ReadAsync(await Admin.GetAsync("/api/v1/roles"))).GetProperty("items").EnumerateArray().First(static r => r.GetProperty("isAdministrator").GetBoolean()).GetProperty("id").GetString()!;

    private async Task<List<string>> RolesAsync(Guid user)
        => [.. (await IdentityHost.ReadAsync(await Admin.GetAsync($"/api/v1/users/{user}"))).GetProperty("roleIds").EnumerateArray().Select(static r => r.GetString()!)];

    [Fact]
    public async Task A_mapped_group_gives_the_role_and_a_later_token_without_it_takes_it()
    {
        var clerk = await RoleAsync("Clerk");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync(await UserAsync(), ClerksAndUnmapped));
        Assert.Equal([clerk], await RolesAsync(await UserAsync()));
        Assert.Equal(HttpStatusCode.OK, await SignInAsync(await UserAsync(), None, 1));
        Assert.Empty(await RolesAsync(await UserAsync()));
    }

    [Fact]
    public async Task A_token_without_the_groups_claim_removes_nothing()
    {
        var clerk = await RoleAsync("Clerk");
        await SignInAsync(await UserAsync(), Clerks);
        Assert.Equal(HttpStatusCode.OK, await SignInAsync(await UserAsync(), null, 1));
        Assert.Equal([clerk], await RolesAsync(await UserAsync()));
    }

    [Fact]
    public async Task A_token_issued_no_later_than_the_last_one_reconciled_changes_nothing()
    {
        var clerk = await RoleAsync("Clerk");
        await SignInAsync(await UserAsync(), Clerks, 2);
        await SignInAsync(await UserAsync(), None, 3);
        await SignInAsync(await UserAsync(), Clerks, 3);
        await SignInAsync(await UserAsync(), Clerks, 2);
        Assert.Empty(await RolesAsync(await UserAsync()));
        await SignInAsync(await UserAsync(), Clerks, 4);
        Assert.Equal([clerk], await RolesAsync(await UserAsync()));
    }

    [Fact]
    public async Task A_role_given_by_hand_stays_when_the_group_goes()
    {
        var clerk = await RoleAsync("Clerk");
        await SignInAsync(await UserAsync(), Clerks);
        Assert.Equal(HttpStatusCode.OK, (await Admin.PutAsync($"/api/v1/users/{await UserAsync()}/roles/{clerk}", null)).StatusCode);
        await SignInAsync(await UserAsync(), None, 1);
        Assert.Equal([clerk], await RolesAsync(await UserAsync()));
    }

    [Fact]
    public async Task A_role_held_by_hand_that_the_groups_also_call_for_stays_when_the_group_goes()
    {
        var clerk = await RoleAsync("Clerk");
        Assert.Equal(HttpStatusCode.OK, (await Admin.PutAsync($"/api/v1/users/{await UserAsync()}/roles/{clerk}", null)).StatusCode);
        await SignInAsync(await UserAsync(), Clerks);
        await SignInAsync(await UserAsync(), None, 1);
        Assert.Equal([clerk], await RolesAsync(await UserAsync()));
    }

    [Fact]
    public async Task A_role_taken_by_hand_stays_taken_until_the_groups_change()
    {
        var clerk = await RoleAsync("Clerk");
        await SignInAsync(await UserAsync(), Clerks);
        Assert.Equal(HttpStatusCode.NoContent, (await Admin.DeleteAsync($"/api/v1/users/{await UserAsync()}/roles/{clerk}")).StatusCode);
        await SignInAsync(await UserAsync(), Clerks, 1);
        Assert.Empty(await RolesAsync(await UserAsync()));
        await SignInAsync(await UserAsync(), None, 2);
        await SignInAsync(await UserAsync(), Clerks, 3);
        Assert.Equal([clerk], await RolesAsync(await UserAsync()));
    }

    [Fact]
    public async Task A_mapped_role_created_after_the_first_sign_in_is_given_with_the_next_newer_token()
    {
        await SignInAsync(await UserAsync(), Clerks);
        Assert.Empty(await RolesAsync(await UserAsync()));
        var clerk = await RoleAsync("Clerk");
        await SignInAsync(await UserAsync(), Clerks, 1);
        Assert.Equal([clerk], await RolesAsync(await UserAsync()));
    }

    [Fact]
    public async Task The_administrators_group_gives_the_administrator_role_and_its_removal_takes_it()
    {
        var admin = await AdministratorRoleAsync();
        await SignInAsync(await UserAsync(), Admins);
        Assert.Equal([admin], await RolesAsync(await UserAsync()));
        await SignInAsync(await UserAsync(), Clerks, 1);
        Assert.Empty(await RolesAsync(await UserAsync()));
    }

    [Fact]
    public async Task Groups_that_are_not_an_array_of_strings_or_a_token_that_lives_too_long_are_refused()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(await UserAsync(), "clerks"));
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(await UserAsync(), Mixed));
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(await UserAsync(), Clerks, lifetime: TimeSpan.FromHours(1)));
        Assert.Equal(HttpStatusCode.OK, await SignInAsync(await UserAsync(), null, lifetime: TimeSpan.FromHours(1)));
    }

    [Fact]
    public async Task A_change_from_groups_is_audited_with_a_system_actor_that_names_the_groups()
    {
        await RoleAsync("Clerk");
        var user = (await UserAsync()).ToString();
        Assert.Equal(HttpStatusCode.OK, await SignInAsync(await UserAsync(), Clerks));

        // The development seed assigns roles at startup with a plain system actor, and audit entries arrive through the outbox: wait for the entry that assigns a role to this user, not the newest one.
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var log = await IdentityHost.ReadAsync(await Admin.GetAsync("/api/v1/audit-logs?filter[actor.type]=system&filter[resource.type]=Identity.RoleAssignment"));
            var entry = log.GetProperty("items").EnumerateArray().FirstOrDefault(e => AssignsTo(e, user));
            if (entry.ValueKind == JsonValueKind.Object)
            {
                var actor = entry.GetProperty("actor");
                Assert.Equal("identity.group-roles", actor.GetProperty("x-component").GetString());
                Assert.Equal("clerks", actor.GetProperty("x-group").GetString());
                return;
            }

            await Task.Delay(100);
        }

        Assert.Fail("No audit entry with a system actor was recorded for the user.");
    }

    // Whether the audit entry creates a role assignment of the principal.
    private static bool AssignsTo(JsonElement entry, string principal)
        => entry.TryGetProperty("changes", out var changes)
            && changes.EnumerateArray().Any(c => c.GetProperty("path").GetString() == "/principalId" && c.TryGetProperty("new", out var value) && value.GetString() == principal);
}

/// <summary>While assignments from groups are off the groups claim decides nothing and is not read, whatever its shape.</summary>
public sealed class GroupRolesOffTests : IAsyncDisposable
{
    private readonly IdentityHost _host = new();

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    [Fact]
    public async Task A_groups_claim_of_any_shape_signs_in()
    {
        var claims = new Dictionary<string, object> { ["sub"] = IdentityHost.Nobody.ToString(), ["tenant_id"] = ConformanceFixture.TenantA.ToString(), ["groups"] = "staff" };
        Assert.Equal(HttpStatusCode.OK, (await _host.ClientWith(claims).GetAsync("/api/v1/me/access")).StatusCode);
    }
}

/// <summary>The groups claim of a token whose payload cannot be read.</summary>
public sealed class TokenGroupsTests
{
    [Fact]
    public void Groups_in_a_token_whose_payload_cannot_be_read_are_refused_because_their_shape_is_unknown()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("groups", "clerks")], "test"));
        Assert.True(TokenGroups.Read(principal, null, "groups", TimeSpan.FromSeconds(60)).Refused);
        Assert.Same(TokenGroups.Absent, TokenGroups.Read(new ClaimsPrincipal(new ClaimsIdentity()), null, "groups", TimeSpan.FromSeconds(60)));
    }
}
