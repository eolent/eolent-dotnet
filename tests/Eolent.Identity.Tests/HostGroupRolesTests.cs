using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Eolent.Kernel.Testing;

namespace Eolent.Identity.Tests;

/// <summary>Host roles from groups (hub spec/permissions.md section 2): only a host operator's token gives them.</summary>
public sealed class HostGroupRolesTests : IAsyncDisposable
{
    private static readonly string[] Ops = ["ops"];
    private static readonly string[] OpsAndClerks = ["ops", "clerks"];
    private static readonly string[] None = [];

    private readonly IdentityHost _host = new(settings =>
    {
        // The test issuer is the external provider here: every token is mapped; the first operator comes from the bootstrap.
        settings.Remove("Identity:Issuers:0:Issuer");
        settings["Identity:Bootstrap:HostOperators:0:Issuer"] = TestTokenIssuer.Issuer;
        settings["Identity:Bootstrap:HostOperators:0:Subject"] = "op-1";
        settings["Identity:GroupRoles:HostRoles:ops"] = "Auditor";
        settings["Identity:GroupRoles:TenantRoles:clerks"] = "Clerk";
        settings["Identity:PrincipalCacheDuration"] = "00:00:00";
    });

    private readonly long _start = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private HttpClient Admin => _host.ClientWith(new Dictionary<string, object> { ["sub"] = "op-1" });

    // Any operation that needs a caller signs the token in; its own answer does not matter here.
    private async Task SignInAsync(string subject, string[] groups, int offset = 0, Guid? tenant = null)
    {
        var claims = new Dictionary<string, object> { ["sub"] = subject, ["groups"] = groups, ["iat"] = _start + offset };
        if (tenant is { } id)
        {
            claims["tenant_id"] = id.ToString();
        }

        await _host.ClientWith(claims, TimeSpan.FromSeconds(50)).GetAsync("/api/v1/me/access");
    }

    private async Task<string> CreateAsync(string url, object body)
    {
        var response = await Admin.SendAsync(new HttpRequestMessage(HttpMethod.Post, url) { Content = IdentityHost.Json(body) });
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await IdentityHost.ReadAsync(response)).GetProperty("id").GetString()!;
    }

    private async Task<List<string>> RolesAsync(string operatorId)
        => [.. (await IdentityHost.ReadAsync(await Admin.GetAsync("/api/v1/host/operators"))).GetProperty("items").EnumerateArray()
            .Single(o => o.GetProperty("id").GetString() == operatorId).GetProperty("roleIds").EnumerateArray().Select(static r => r.GetString()!)];

    [Fact]
    public async Task A_mapped_group_gives_an_operator_the_host_role_and_a_later_token_without_it_takes_it()
    {
        var auditor = await CreateAsync("/api/v1/host/roles", new { name = "Auditor" });
        var id = await CreateAsync("/api/v1/host/operators", new { issuer = TestTokenIssuer.Issuer, subject = "op-2" });
        await SignInAsync("op-2", Ops);
        Assert.Equal([auditor], await RolesAsync(id));
        await SignInAsync("op-2", None, 1);
        Assert.Empty(await RolesAsync(id));
        await SignInAsync("op-2", Ops, 1);
        Assert.Empty(await RolesAsync(id));
    }

    [Fact]
    public async Task A_host_role_given_by_hand_stays_when_the_group_goes()
    {
        var auditor = await CreateAsync("/api/v1/host/roles", new { name = "Auditor" });
        var id = await CreateAsync("/api/v1/host/operators", new { issuer = TestTokenIssuer.Issuer, subject = "op-2" });
        await SignInAsync("op-2", Ops);
        Assert.Equal(HttpStatusCode.OK, (await Admin.PutAsync($"/api/v1/host/operators/{id}/roles/{auditor}", null)).StatusCode);
        await SignInAsync("op-2", None, 1);
        Assert.Equal([auditor], await RolesAsync(id));
    }

    [Fact]
    public async Task A_host_role_created_after_the_first_sign_in_is_given_with_the_next_newer_token()
    {
        var id = await CreateAsync("/api/v1/host/operators", new { issuer = TestTokenIssuer.Issuer, subject = "op-2" });
        await SignInAsync("op-2", Ops);
        Assert.Empty(await RolesAsync(id));
        var auditor = await CreateAsync("/api/v1/host/roles", new { name = "Auditor" });
        await SignInAsync("op-2", Ops, 1);
        Assert.Equal([auditor], await RolesAsync(id));
    }

    [Fact]
    public async Task A_tenant_users_token_never_gives_a_host_role()
    {
        await CreateAsync("/api/v1/host/roles", new { name = "Auditor" });
        var id = await CreateAsync("/api/v1/host/operators", new { issuer = TestTokenIssuer.Issuer, subject = "op-2" });
        await SignInAsync("op-2", OpsAndClerks, tenant: ConformanceFixture.TenantA);
        Assert.Empty(await RolesAsync(id));
    }
}
