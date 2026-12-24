using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Identity.Tests;

/// <summary>
/// The built-in Everyone role (hub ADR 0038, conformance cases of the plan `everyone-role`). The real list holds `Identity.People.Read` only, which the identity module declares (it is on every host of these tests), so these tests install a
/// module of their own, `probe`, and replace the list for the manifest checks (an internal option: no host can do that).
/// </summary>
public sealed class EveryoneRoleTests : IAsyncDisposable
{
    private const string Read = "Probe.Items.Read";
    private const string Write = "Probe.Items.Write";
    private static readonly Guid Agent = Guid.Parse("a0000000-0000-4000-8000-0000000000d1");
    private static readonly Guid GrantedAgent = Guid.Parse("a0000000-0000-4000-8000-0000000000d2");
    private static readonly string[] SwitchTenant = ["Tenants.Tenants.Switch"];
    private static readonly Guid Invited = Guid.Parse("a0000000-0000-4000-8000-0000000000e1");

    private readonly IdentityHost _host;

    public EveryoneRoleTests() => _host = Host();

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private sealed class ProbeModule(string json) : IEolentModule
    {
        public ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(json, "probe", options);

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private static string Probe(params string[] everyone)
    {
        var permissions = new List<string> { $$"""{ "name": "{{Write}}" }""" };
        permissions.AddRange(everyone.Select(static name => $$"""{ "name": "{{name}}", "heldByEveryone": true }"""));
        return $$"""{ "manifestVersion": "0.2", "name": "probe", "version": "0.1.0", "permissions": [{{string.Join(", ", permissions)}}] }""";
    }

    private static IdentityHost Host(Action<IDictionary<string, string?>>? configure = null, Action<IServiceCollection>? services = null, (InMemoryDatabaseRoot Root, string Name)? store = null, params string[] everyone)
    {
        everyone = everyone.Length == 0 ? [Read] : everyone;
        return new IdentityHost(
            settings =>
            {
                // Two agents, one granted the Everyone permission explicitly.
                settings["Identity:Seed:Principals:4:TenantId"] = ConformanceFixture.TenantA.ToString();
                settings["Identity:Seed:Principals:4:PrincipalId"] = Agent.ToString();
                settings["Identity:Seed:Principals:4:Email"] = "agent@alpha.example";
                settings["Identity:Seed:Principals:5:TenantId"] = ConformanceFixture.TenantA.ToString();
                settings["Identity:Seed:Principals:5:PrincipalId"] = GrantedAgent.ToString();
                settings["Identity:Seed:Principals:5:Email"] = "granted-agent@alpha.example";
                settings["Identity:Seed:Principals:5:Permissions:0"] = Read;
                configure?.Invoke(settings);
            },
            services: services,
            store: store,
            modulesConfigure: modules => modules
                .AddModule(new ProbeModule(Probe(everyone)))
                .Options = new ManifestOptions { EveryonePermissionList = everyone.Append(EveryonePermissions.PeopleRead).ToHashSet(StringComparer.Ordinal) });
    }

    private static Caller User(Guid id) => new(PrincipalKind.User, id, ConformanceFixture.TenantA);

    private static Caller ActingFor(Guid agent, Guid user) => new(PrincipalKind.Agent, agent, ConformanceFixture.TenantA, user);

    private static async Task<bool> HasAsync(IdentityHost host, Caller caller, string permission)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPermissionChecker>().HasAsync(caller, permission, CancellationToken.None);
    }

    private static async Task<IReadOnlySet<string>> EffectiveAsync(IdentityHost host, Caller caller)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPermissionChecker>().GetEffectivePermissionsAsync(caller, CancellationToken.None);
    }

    private static async Task<string[]> AccessAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/v1/me/access");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return [.. (await IdentityHost.ReadAsync(response)).GetProperty("permissions").EnumerateArray().Select(static e => e.GetString()!)];
    }

    private async Task DisableAsync(Guid user)
        => Assert.Equal(HttpStatusCode.OK, (await _host.Client(IdentityHost.Admin).PostAsync($"/api/v1/users/{user}/actions/disable", null)).StatusCode);

    // Case 1
    [Fact]
    public async Task A_user_with_no_role_holds_the_permission_and_the_access_endpoint_lists_it()
    {
        Assert.True(await HasAsync(_host, User(IdentityHost.Nobody), Read));
        Assert.Contains(Read, await AccessAsync(_host.Client(IdentityHost.Nobody)));
        Assert.Contains(Read, await EffectiveAsync(_host, User(IdentityHost.Nobody)));
    }

    // Case 2
    [Fact]
    public async Task An_invited_user_and_a_disabled_user_hold_nothing_of_it()
    {
        var invite = await _host.Client(IdentityHost.Admin).PostAsync("/api/v1/users", IdentityHost.Json(new { email = "invited@alpha.example" }));
        Assert.Equal(HttpStatusCode.Created, invite.StatusCode);
        var invited = (await IdentityHost.ReadAsync(invite)).GetProperty("id").GetGuid();
        await DisableAsync(IdentityHost.Nobody);

        Assert.False(await HasAsync(_host, User(invited), Read));
        Assert.Empty(await EffectiveAsync(_host, User(invited)));
        Assert.False(await HasAsync(_host, User(IdentityHost.Nobody), Read));
        Assert.DoesNotContain(Read, await EffectiveAsync(_host, User(IdentityHost.Nobody)));
    }

    private static HttpRequestMessage Request(HttpMethod method, string url, object? body = null, string? ifMatch = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = IdentityHost.Json(body, method == HttpMethod.Patch ? "application/merge-patch+json" : "application/json");
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return request;
    }

    private static async Task<JsonElement> RolesAsync(HttpClient client, string query = "")
    {
        var response = await client.GetAsync("/api/v1/roles" + query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await IdentityHost.ReadAsync(response);
    }

    // Roles list and role by id
    [Fact]
    public async Task The_roles_list_shows_Everyone_as_the_last_role_with_the_permissions_that_carry_the_property()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var roles = await RolesAsync(admin, "?includeTotal=true");
        var items = roles.GetProperty("items").EnumerateArray().ToList();

        var everyone = items[^1];
        Assert.Equal(EveryoneRole.Id, everyone.GetProperty("id").GetGuid());
        Assert.Equal("Everyone", everyone.GetProperty("name").GetString());
        Assert.True(everyone.GetProperty("isEveryone").GetBoolean());
        Assert.False(everyone.GetProperty("isAdministrator").GetBoolean());
        Assert.Equal([EveryonePermissions.PeopleRead, Read], everyone.GetProperty("permissions").EnumerateArray().Select(static e => e.GetString()).Order(StringComparer.Ordinal));
        Assert.Equal(items.Count, roles.GetProperty("totalCount").GetInt32());
        Assert.Single(items, static r => r.GetProperty("isEveryone").GetBoolean());
        Assert.All(items.Where(static r => !r.GetProperty("isEveryone").GetBoolean()), static r => Assert.NotEqual(EveryoneRole.Id, r.GetProperty("id").GetGuid()));

        var one = await admin.GetAsync($"/api/v1/roles/{EveryoneRole.Id}");
        Assert.Equal(HttpStatusCode.OK, one.StatusCode);
        Assert.NotNull(one.Headers.ETag);
        Assert.True((await IdentityHost.ReadAsync(one)).GetProperty("isEveryone").GetBoolean());

        // Held by nobody through an assignment: it is not among a user's roles.
        var user = await IdentityHost.ReadAsync(await admin.GetAsync($"/api/v1/users/{IdentityHost.Nobody}"));
        Assert.DoesNotContain(EveryoneRole.Id, user.GetProperty("roleIds").EnumerateArray().Select(static e => e.GetGuid()));
    }

    [Fact]
    public async Task A_page_is_never_longer_than_the_limit_and_Everyone_comes_after_the_stored_roles_whatever_the_page_size()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var names = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.Created, (await admin.SendAsync(Request(HttpMethod.Post, "/api/v1/roles", new { name = $"Role {i}" }).WithKey())).StatusCode);
        }

        var all = (await RolesAsync(admin)).GetProperty("items").EnumerateArray().Select(static r => r.GetProperty("name").GetString()!).ToList();
        Assert.True(all.Count >= 5);
        Assert.Equal("Everyone", all[^1]);

        foreach (var limit in new[] { 1, 2, 3, 4, 5, 6 })
        {
            var seen = new List<string>();
            string? cursor = null;
            do
            {
                var page = await RolesAsync(admin, $"?limit={limit}" + (cursor is null ? string.Empty : $"&cursor={Uri.EscapeDataString(cursor)}"));
                var items = page.GetProperty("items").EnumerateArray().Select(static r => r.GetProperty("name").GetString()!).ToList();
                Assert.InRange(items.Count, 1, limit);
                seen.AddRange(items);
                cursor = page.GetProperty("nextCursor").GetString();
            }
            while (cursor is not null);
            Assert.Equal(all, seen);
        }
    }

    // Case 3
    [Fact]
    public async Task Everyone_cannot_be_edited_assigned_taken_away_or_deleted()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var one = await admin.GetAsync($"/api/v1/roles/{EveryoneRole.Id}");
        var tag = one.Headers.ETag!.Tag;

        async Task RefusedAsync(HttpRequestMessage request)
        {
            var response = await admin.SendAsync(request);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("Identity.Roles.SystemRole", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        await RefusedAsync(Request(HttpMethod.Patch, $"/api/v1/roles/{EveryoneRole.Id}", new { name = "All" }, tag));
        await RefusedAsync(Request(HttpMethod.Delete, $"/api/v1/roles/{EveryoneRole.Id}"));
        await RefusedAsync(Request(HttpMethod.Post, $"/api/v1/roles/{EveryoneRole.Id}/grants", new { permissions = new[] { Write } }));
        await RefusedAsync(Request(HttpMethod.Delete, $"/api/v1/roles/{EveryoneRole.Id}/grants/{Read}"));
        await RefusedAsync(Request(HttpMethod.Put, $"/api/v1/users/{IdentityHost.Nobody}/roles/{EveryoneRole.Id}"));
        await RefusedAsync(Request(HttpMethod.Delete, $"/api/v1/users/{IdentityHost.Nobody}/roles/{EveryoneRole.Id}"));

        // The name is the role's: no other role takes it, whatever its case.
        var taken = await admin.SendAsync(Request(HttpMethod.Post, "/api/v1/roles", new { name = "EVERYONE" }).WithKey());
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Contains("Identity.Roles.NameTaken", await taken.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Nothing changed.
        Assert.True(await HasAsync(_host, User(IdentityHost.Nobody), Read));
        Assert.Equal([EveryonePermissions.PeopleRead, Read], (await IdentityHost.ReadAsync(await admin.GetAsync($"/api/v1/roles/{EveryoneRole.Id}"))).GetProperty("permissions").EnumerateArray().Select(static e => e.GetString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_user_disabled_a_moment_ago_loses_the_permission_although_the_effective_set_was_cached()
    {
        await using var host = Host(services: services => services.AddEolentAuthorization(options => options.CacheDuration = TimeSpan.FromMinutes(1)));
        Assert.True(await HasAsync(host, User(IdentityHost.Nobody), Read));
        Assert.Contains(Read, await EffectiveAsync(host, User(IdentityHost.Nobody)));

        Assert.Equal(HttpStatusCode.OK, (await host.Client(IdentityHost.Admin).PostAsync($"/api/v1/users/{IdentityHost.Nobody}/actions/disable", null)).StatusCode);

        Assert.False(await HasAsync(host, User(IdentityHost.Nobody), Read));
        Assert.DoesNotContain(Read, await EffectiveAsync(host, User(IdentityHost.Nobody)));
        Assert.Contains(Read, await AccessAsync(host.Client(IdentityHost.Reader)));
    }

    // Case 4
    [Fact]
    public async Task A_permission_without_the_property_is_held_only_through_a_role()
    {
        Assert.False(await HasAsync(_host, User(IdentityHost.Nobody), Write));
        Assert.DoesNotContain(Write, await AccessAsync(_host.Client(IdentityHost.Nobody)));
        Assert.True(await HasAsync(_host, User(IdentityHost.Admin), Write));
    }

    // Case 5
    [Fact]
    public async Task An_agent_passes_the_check_only_when_it_was_granted_the_permission_explicitly()
    {
        // The user it acts for holds the permission through Everyone, which is not enough for the agent.
        Assert.False(await HasAsync(_host, ActingFor(Agent, IdentityHost.Nobody), Read));
        Assert.Empty(await EffectiveAsync(_host, ActingFor(Agent, IdentityHost.Nobody)));
        Assert.True(await HasAsync(_host, ActingFor(GrantedAgent, IdentityHost.Nobody), Read));

        // An explicit grant never gives more than the user holds: a user that is not active holds nothing, so neither does its agent.
        await DisableAsync(IdentityHost.Nobody);
        Assert.False(await HasAsync(_host, ActingFor(GrantedAgent, IdentityHost.Nobody), Read));
    }

    // Case 6
    [Fact]
    public async Task A_role_operation_cannot_name_a_host_permission_and_the_manifest_of_one_that_is_held_by_everyone_is_refused()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var role = await IdentityHost.ReadAsync(await admin.PostAsync("/api/v1/roles", IdentityHost.Json(new { name = "Clerks" })));
        var grant = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/roles/{role.GetProperty("id").GetGuid()}/grants") { Content = IdentityHost.Json(new { permissions = SwitchTenant }) };
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.SendAsync(grant)).StatusCode);

        var host = $$"""{ "manifestVersion": "0.2", "name": "probe", "version": "0.1.0", "permissions": [{ "name": "Probe.Items.Read", "scope": "host", "heldByEveryone": true }] }""";
        var refused = Assert.Throws<ManifestException>(() => ManifestLoader.Load(host, "probe", new ManifestOptions { EveryonePermissionList = new HashSet<string> { Read } }));
        Assert.Contains("only a tenant permission can be", Assert.Single(refused.Problems), StringComparison.Ordinal);
    }

    // Case 7
    [Fact]
    public async Task A_permission_that_an_upgrade_adds_reaches_the_existing_users_without_a_grant()
    {
        const string Added = "Probe.Items.Report";
        var store = (new InMemoryDatabaseRoot(), Guid.NewGuid().ToString());
        await using (var before = Host(store: store))
        {
            Assert.True(await HasAsync(before, User(IdentityHost.Nobody), Read));
        }

        // The same database, the next version of the module: one more permission with the property.
        await using var after = Host(store: store, everyone: [Read, Added]);
        Assert.True(await HasAsync(after, User(IdentityHost.Nobody), Added));
        Assert.Contains(Added, await AccessAsync(after.Client(IdentityHost.Nobody)));
    }

    private static Task<IPermissionCatalog> CatalogOfAsync(IdentityHost host) => Task.FromResult(host.Services.GetRequiredService<IPermissionCatalog>());

    // Case 8
    [Fact]
    public async Task The_list_of_permissions_that_may_carry_the_property_is_the_one_of_the_spec_and_no_installed_module_goes_beyond_it()
    {
        Assert.Equal(["Identity.People.Read"], EveryonePermissions.Allowed);

        // A host with the real list: every platform module's permissions with the property are on it (the identity module has exactly one).
        await using var real = new IdentityHost();
        var catalog = await CatalogOfAsync(real);
        Assert.Equal([EveryonePermissions.PeopleRead], catalog.EveryonePermissions.Order(StringComparer.Ordinal));
        Assert.All(catalog.EveryonePermissions, name => Assert.Contains(name, EveryonePermissions.Allowed));
        Assert.All(catalog.EveryonePermissions, name => Assert.Equal(PermissionScope.Tenant, catalog.FindPermission(name)!.Scope));

        // The host above installs a module that declares a permission off the list: it does not start.
        Assert.ThrowsAny<Exception>(() => new IdentityHost(modulesConfigure: modules => modules.AddModule(new ProbeModule(Probe(Read)))));
    }

    // Case 10
    [Fact]
    public async Task With_an_external_grant_source_that_is_down_an_active_user_still_passes_an_Everyone_check_and_any_other_check_is_a_503()
    {
        var source = new DownSource();
        await using var host = Host(
            settings =>
            {
                settings["Identity:ExternalGrants:CheckUri"] = "https://perm.example/check?subject={subject}&resource={resource}&verb={verb}";
                settings["Identity:ExternalGrants:Mapping:0:Resource"] = "users";
                settings["Identity:ExternalGrants:Mapping:0:Verb"] = "view";
                settings["Identity:ExternalGrants:Mapping:0:Grants:0"] = "Identity.Users.Read";
            },
            services => services.AddSingleton<IExternalGrantSource>(source));
        using (AmbientTenantContext.Use(ConformanceFixture.TenantA))
        {
            await using var scope = host.Services.CreateAsyncScope();
            var principal = (await scope.ServiceProvider.GetRequiredService<IIdentityStore>().GetPrincipalAsync(IdentityHost.Reader, CancellationToken.None))!;
            principal.Issuer = "https://idp.example";
            principal.Subject = "reader";
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        source.Failing = true;
        var reader = User(IdentityHost.Reader);

        // The permission of the role is answered here: no call to the source.
        Assert.True(await HasAsync(host, reader, Read));
        Assert.Equal(0, source.Calls);

        // Any other check needs the source, which cannot answer: 503, never a pass.
        var failure = await Assert.ThrowsAsync<EolentUnavailableException>(() => HasAsync(host, reader, "Identity.Users.Read"));
        Assert.Equal(503, failure.Status);
        Assert.True(source.Calls > 0);
        var unavailable = await host.Client(IdentityHost.Reader).GetAsync("/api/v1/users");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);

        // A user that is not active holds nothing from the role even then, and the source is not asked for the permission of the role.
        Assert.False(await HasAsync(host, User(Invited), Read));
    }

    private sealed class DownSource : IExternalGrantSource
    {
        private int _calls;

        public volatile bool Failing;

        public int Calls => Volatile.Read(ref _calls);

        public Task<IReadOnlySet<ExternalCheck>> AllowedAsync(ExternalSubject subject, IReadOnlyCollection<ExternalCheck> checks, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Failing
                ? throw new ExternalGrantsUnavailableException("down on purpose")
                : Task.FromResult<IReadOnlySet<ExternalCheck>>(new HashSet<ExternalCheck>());
        }
    }

}

internal static class RequestExtensions
{
    // The create operations are idempotent: they ask for a key.
    public static HttpRequestMessage WithKey(this HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString());
        return request;
    }
}
