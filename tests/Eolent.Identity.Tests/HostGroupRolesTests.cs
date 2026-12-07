using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Identity.Domain;
using Eolent.Kernel.Testing;
using Microsoft.Extensions.DependencyInjection;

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

    // Any operation that needs a caller signs the token in.
    private async Task SignInAsync(string subject, string[] groups, int offset = 0, Guid? tenant = null)
    {
        var claims = new Dictionary<string, object> { ["sub"] = subject, ["groups"] = groups, ["iat"] = _start + offset };
        if (tenant is { } id)
        {
            claims["tenant_id"] = id.ToString();
        }

        Assert.True(SignedIn(await _host.ClientWith(claims, TimeSpan.FromSeconds(50)).GetAsync(tenant is null ? "/api/v1/host/operators" : "/api/v1/me/access")));
    }

    // The sign-in must have run: a refused token (401) would leave every role as it was and prove nothing. A host operator without a host permission gets 403 after signing in.
    internal static bool SignedIn(HttpResponseMessage response) => response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Forbidden;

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
        // Its token with a tenant claim is a tenant user's, and it is no user of the tenant: refused, never read as an operator's.
        var claims = new Dictionary<string, object> { ["sub"] = "op-2", ["groups"] = OpsAndClerks, ["iat"] = _start, ["tenant_id"] = ConformanceFixture.TenantA.ToString() };
        Assert.Equal(HttpStatusCode.Unauthorized, (await _host.ClientWith(claims, TimeSpan.FromSeconds(50)).GetAsync("/api/v1/me/access")).StatusCode);
        Assert.Empty(await RolesAsync(id));
    }
}

/// <summary>Host roles from groups with the tokens of a principal-id issuer (tests, samples): the same rules as for a mapped token.</summary>
public sealed class HostGroupRolesOwnTokenTests : IAsyncDisposable
{
    private static readonly string[] OpsAndClerks = ["ops", "clerks"];

    private readonly IdentityHost _host = new(settings =>
    {
        settings["Identity:Bootstrap:HostOperators:0:Issuer"] = TestTokenIssuer.Issuer;
        settings["Identity:Bootstrap:HostOperators:0:Subject"] = "op-1";
        settings["Identity:GroupRoles:HostRoles:ops"] = "Auditor";
        settings["Identity:GroupRoles:TenantRoles:clerks"] = "Clerk";
        settings["Identity:PrincipalCacheDuration"] = "00:00:00";
    });

    private readonly long _start = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private async Task<Guid> OperatorAsync()
    {
        using var scope = _host.Services.CreateScope();
        var found = await scope.ServiceProvider.GetRequiredService<IHostStore>().FindOperatorAsync(TestTokenIssuer.Issuer, "op-1", CancellationToken.None);
        return Assert.IsType<HostOperator>(found).Id;
    }

    private async Task SignInAsync(Guid subject, int offset, Guid? tenant = null)
    {
        var claims = new Dictionary<string, object> { ["sub"] = subject.ToString(), ["groups"] = OpsAndClerks, ["iat"] = _start + offset };
        if (tenant is { } id)
        {
            claims["tenant_id"] = id.ToString();
        }

        Assert.True(HostGroupRolesTests.SignedIn(await _host.ClientWith(claims, TimeSpan.FromSeconds(50)).GetAsync(tenant is null ? "/api/v1/host/operators" : "/api/v1/me/access")));
    }

    private static async Task<string> CreateAsync(HttpClient client, string url, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = IdentityHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await IdentityHost.ReadAsync(response)).GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task A_host_operators_own_token_gives_host_roles_and_a_tenant_token_gives_only_tenant_roles()
    {
        var id = await OperatorAsync();
        var operatorClient = _host.ClientWith(new Dictionary<string, object> { ["sub"] = id.ToString() });
        var auditor = await CreateAsync(operatorClient, "/api/v1/host/roles", new { name = "Auditor" });
        var clerk = await CreateAsync(_host.Client(IdentityHost.Admin), "/api/v1/roles", new { name = "Clerk" });

        // The same groups in the token of a tenant user: the tenant role, never the host role.
        await SignInAsync(IdentityHost.Reader, 0, ConformanceFixture.TenantA);
        var reader = await IdentityHost.ReadAsync(await _host.Client(IdentityHost.Admin).GetAsync($"/api/v1/users/{IdentityHost.Reader}"));
        Assert.Contains(clerk, reader.GetProperty("roleIds").EnumerateArray().Select(static r => r.GetString()));
        await SignInAsync(id, 0, ConformanceFixture.TenantA);
        Assert.DoesNotContain(auditor, await RolesAsync(operatorClient, id));

        // The operator's own token (no tenant claim) gives the host role.
        await SignInAsync(id, 1);
        Assert.Contains(auditor, await RolesAsync(operatorClient, id));
    }

    private static async Task<List<string>> RolesAsync(HttpClient client, Guid id)
        => [.. (await IdentityHost.ReadAsync(await client.GetAsync("/api/v1/host/operators"))).GetProperty("items").EnumerateArray()
            .Single(o => o.GetProperty("id").GetString() == id.ToString()).GetProperty("roleIds").EnumerateArray().Select(static r => r.GetString()!)];
}
