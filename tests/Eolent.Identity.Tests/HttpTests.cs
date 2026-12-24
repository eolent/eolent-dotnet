using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Identity.Tests;

/// <summary>What the identity operations do over HTTP in the real pipeline, with the grants of the module's own roles behind the permission checks.</summary>
public sealed class HttpTests : IDisposable
{
    private static readonly string[] CreateAndRead = ["Identity.Roles.Create", "Identity.Roles.Read"];
    private static readonly string[] CreateOnly = ["Identity.Roles.Create"];
    private static readonly string[] UsersRead = ["Identity.Users.Read"];

    private readonly IdentityHost _host = new();

    public void Dispose() => _host.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private static HttpRequestMessage Request(HttpMethod method, string url, object? body = null, string? ifMatch = null, string? idempotencyKey = null, string contentType = "application/json")
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = IdentityHost.Json(body, contentType);
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        if (idempotencyKey is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        }

        return request;
    }

    private async Task<JsonElement> OkAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode} instead of {(int)expected}: {await response.Content.ReadAsStringAsync()} {string.Join(Environment.NewLine, _host.Errors)}");
        return expected == HttpStatusCode.NoContent ? default : await IdentityHost.ReadAsync(response);
    }

    private async Task<string> CreateRoleAsync(HttpClient client, string name = "Sales")
        => (await OkAsync(await client.SendAsync(Request(HttpMethod.Post, "/api/v1/roles", new { name }, idempotencyKey: Guid.NewGuid().ToString())), HttpStatusCode.Created)).GetProperty("id").GetString()!;

    private async Task<(string Id, string ETag)> InviteAsync(HttpClient client, string email)
    {
        var response = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/users", new { email }, idempotencyKey: Guid.NewGuid().ToString()));
        var body = await OkAsync(response, HttpStatusCode.Created);
        return (body.GetProperty("id").GetString()!, response.Headers.ETag!.Tag);
    }

    [Fact]
    public async Task An_administrator_has_every_permission_of_the_installed_modules_and_sees_it_in_the_access_endpoint()
    {
        var access = await OkAsync(await _host.Client(IdentityHost.Admin).GetAsync("/api/v1/me/access"));
        var permissions = access.GetProperty("permissions").EnumerateArray().Select(static p => p.GetString()).ToList();
        Assert.Contains("Identity.Users.Invite", permissions);
        Assert.Contains("Identity.Roles.Grant", permissions);

        Assert.Equal(IdentityHost.Admin.ToString(), access.GetProperty("userId").GetString());

        // Host permissions are never held by a tenant principal, whoever it is.
        Assert.DoesNotContain("Tenants.Tenants.Switch", permissions);
        Assert.Equal(permissions.Order(StringComparer.Ordinal), permissions);
    }

    [Fact]
    public async Task A_user_with_only_the_granted_permissions_passes_exactly_those_checks()
    {
        var reader = _host.Client(IdentityHost.Reader);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/users")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/roles")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.SendAsync(Request(HttpMethod.Post, "/api/v1/users", new { email = "x@alpha.example" }, idempotencyKey: "k1"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.SendAsync(Request(HttpMethod.Post, "/api/v1/roles", new { name = "X" }, idempotencyKey: "k2"))).StatusCode);

        // Holding Identity.Users.Read says nothing about its parent or its siblings (exact match).
        var access = await OkAsync(await reader.GetAsync("/api/v1/me/access"));
        Assert.Equal(["Identity.People.Read", "Identity.Roles.Read", "Identity.Users.Read"], access.GetProperty("permissions").EnumerateArray().Select(static p => p.GetString()!).Order(StringComparer.Ordinal));

        // A user with no role holds nothing but what everybody holds (the names-only lookup of people), and may ask what it holds.
        var nobody = _host.Client(IdentityHost.Nobody);
        Assert.Equal(HttpStatusCode.Forbidden, (await nobody.GetAsync("/api/v1/users")).StatusCode);
        Assert.Equal(["Identity.People.Read"], (await OkAsync(await nobody.GetAsync("/api/v1/me/access"))).GetProperty("permissions").EnumerateArray().Select(static p => p.GetString()));
    }

    [Fact]
    public async Task A_role_is_created_listed_renamed_with_the_version_and_deleted()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var id = await CreateRoleAsync(admin);
        var url = $"/api/v1/roles/{id}";
        var got = await admin.GetAsync(url);
        var etag = got.Headers.ETag!.Tag;
        Assert.Equal("Sales", (await OkAsync(got)).GetProperty("name").GetString());

        Assert.Equal(HttpStatusCode.PreconditionRequired, (await admin.SendAsync(Request(HttpMethod.Patch, url, new { name = "Sales team" }, contentType: "application/merge-patch+json"))).StatusCode);
        var renamed = await admin.SendAsync(Request(HttpMethod.Patch, url, new { name = "Sales team", description = "Sells things" }, etag, contentType: "application/merge-patch+json"));
        Assert.Equal("Sales team", (await OkAsync(renamed)).GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await admin.SendAsync(Request(HttpMethod.Patch, url, new { name = "Stale" }, etag, contentType: "application/merge-patch+json"))).StatusCode);

        var list = await OkAsync(await admin.GetAsync("/api/v1/roles"));
        var names = list.GetProperty("items").EnumerateArray().Select(static r => r.GetProperty("name").GetString()!).ToList();
        Assert.Contains("Tenant administrator", names);
        Assert.Contains("Sales team", names);

        await OkAsync(await admin.DeleteAsync(url), HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task A_role_name_is_unique_in_the_tenant_whatever_its_case_and_the_reserved_name_is_taken()
    {
        var admin = _host.Client(IdentityHost.Admin);
        await CreateRoleAsync(admin, "Sales");
        var again = await admin.SendAsync(Request(HttpMethod.Post, "/api/v1/roles", new { name = "SALES" }, idempotencyKey: "dup"));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Contains("Identity.Roles.NameTaken", await again.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Another tenant may use the same name.
        var other = _host.Client(IdentityHost.OtherAdmin);
        await CreateRoleAsync(other, "Sales");
    }

    [Fact]
    public async Task Granting_a_permission_gives_it_to_the_holders_of_the_role_and_taking_it_away_stops_it()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var role = await CreateRoleAsync(admin);
        var (userId, _) = await InviteAsync(admin, "newcomer@alpha.example");

        // The invited user cannot do anything yet, and an invited principal holds nothing even when it has a role: only an active one does. The seeded reader is active; give it the role.
        await OkAsync(await admin.PutAsync($"/api/v1/users/{IdentityHost.Reader}/roles/{role}", null));
        Assert.Equal(HttpStatusCode.Forbidden, (await _host.Client(IdentityHost.Reader).SendAsync(Request(HttpMethod.Post, "/api/v1/roles", new { name = "Made by reader" }, idempotencyKey: "r1"))).StatusCode);

        var granted = await OkAsync(await admin.SendAsync(Request(HttpMethod.Post, $"/api/v1/roles/{role}/grants", new { permissions = CreateAndRead })));
        Assert.Equal(["Identity.Roles.Create", "Identity.Roles.Read"], granted.GetProperty("permissions").EnumerateArray().Select(static p => p.GetString()!));
        Assert.Equal(HttpStatusCode.Created, (await _host.Client(IdentityHost.Reader).SendAsync(Request(HttpMethod.Post, "/api/v1/roles", new { name = "Made by reader" }, idempotencyKey: "r2"))).StatusCode);

        // Granting again changes nothing; taking it away stops it at once (the test cache lasts a millisecond; production caches for at most 60 seconds).
        await OkAsync(await admin.SendAsync(Request(HttpMethod.Post, $"/api/v1/roles/{role}/grants", new { permissions = CreateOnly })));
        await OkAsync(await admin.DeleteAsync($"/api/v1/roles/{role}/grants/Identity.Roles.Create"), HttpStatusCode.NoContent);
        await Task.Delay(20);
        Assert.Equal(HttpStatusCode.Forbidden, (await _host.Client(IdentityHost.Reader).SendAsync(Request(HttpMethod.Post, "/api/v1/roles", new { name = "Again" }, idempotencyKey: "r3"))).StatusCode);
        Assert.NotEmpty(userId);
    }

    [Fact]
    public async Task Only_permissions_that_exist_and_have_tenant_scope_can_be_granted_and_a_failed_request_grants_nothing()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var role = await CreateRoleAsync(admin);
        foreach (var bad in new[] { "No.Such.Permission", "Tenants.Tenants.Switch" })
        {
            var refused = await admin.SendAsync(Request(HttpMethod.Post, $"/api/v1/roles/{role}/grants", new { permissions = new[] { UsersRead[0], bad } }));
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("UnknownValue", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        Assert.Empty((await OkAsync(await admin.GetAsync($"/api/v1/roles/{role}"))).GetProperty("permissions").EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.SendAsync(Request(HttpMethod.Post, $"/api/v1/roles/{role}/grants", new { permissions = Array.Empty<string>() }))).StatusCode);
    }

    [Fact]
    public async Task The_permission_catalogue_lists_tenant_permissions_only()
    {
        var items = (await OkAsync(await _host.Client(IdentityHost.Reader).GetAsync("/api/v1/permissions"))).GetProperty("items").EnumerateArray().Select(static p => p.GetProperty("name").GetString()).ToList();
        Assert.Contains("Identity.Roles.Grant", items);
        Assert.DoesNotContain("Tenants.Tenants.Switch", items);
        Assert.DoesNotContain("Tenants.Tenants.Read", items);
    }

    [Fact]
    public async Task The_administrator_role_cannot_be_changed_or_deleted_and_the_last_administrator_cannot_be_removed_or_disabled()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var roles = (await OkAsync(await admin.GetAsync("/api/v1/roles"))).GetProperty("items").EnumerateArray().ToList();
        var adminRole = roles.Single(static r => r.GetProperty("isAdministrator").GetBoolean());
        var id = adminRole.GetProperty("id").GetString()!;
        var etag = (await admin.GetAsync($"/api/v1/roles/{id}")).Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.Conflict, (await admin.SendAsync(Request(HttpMethod.Patch, $"/api/v1/roles/{id}", new { name = "Boss" }, etag, contentType: "application/merge-patch+json"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/v1/roles/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.SendAsync(Request(HttpMethod.Post, $"/api/v1/roles/{id}/grants", new { permissions = UsersRead }))).StatusCode);

        // The seeded administrator is the only one.
        var last = await admin.DeleteAsync($"/api/v1/users/{IdentityHost.Admin}/roles/{id}");
        Assert.Equal(HttpStatusCode.Conflict, last.StatusCode);
        Assert.Contains("Identity.Roles.LastAdministrator", await last.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/v1/users/{IdentityHost.Admin}/actions/disable", null)).StatusCode);

        // An invited administrator has never signed in, so it does not stand in for the active one: the last active administrator still cannot step down.
        var (invited, _) = await InviteAsync(admin, "second@alpha.example");
        await OkAsync(await admin.PutAsync($"/api/v1/users/{invited}/roles/{id}", null));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/v1/users/{IdentityHost.Admin}/roles/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/v1/users/{IdentityHost.Admin}/actions/disable", null)).StatusCode);

        // The invited one can be taken from, because the active one stays.
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/v1/users/{invited}/roles/{id}")).StatusCode);

        // With a second ACTIVE administrator the first can step down.
        await OkAsync(await admin.PutAsync($"/api/v1/users/{IdentityHost.Reader}/roles/{id}", null));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/v1/users/{IdentityHost.Admin}/roles/{id}")).StatusCode);
    }

    [Fact]
    public async Task A_role_that_is_held_cannot_be_deleted()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var role = await CreateRoleAsync(admin);
        await OkAsync(await admin.PutAsync($"/api/v1/users/{IdentityHost.Nobody}/roles/{role}", null));
        var refused = await admin.DeleteAsync($"/api/v1/roles/{role}");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("Identity.Roles.InUse", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        await OkAsync(await admin.DeleteAsync($"/api/v1/users/{IdentityHost.Nobody}/roles/{role}"), HttpStatusCode.NoContent);
        await OkAsync(await admin.DeleteAsync($"/api/v1/roles/{role}"), HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_user_is_invited_once_per_address_listed_filtered_changed_disabled_and_enabled()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var (id, etag) = await InviteAsync(admin, "Newcomer@Alpha.Example");
        var body = await OkAsync(await admin.GetAsync($"/api/v1/users/{id}"));
        Assert.Equal(("newcomer@alpha.example", "invited", "invited"), (body.GetProperty("email").GetString(), body.GetProperty("status").GetString(), body.GetProperty("source").GetString()));

        var duplicate = await admin.SendAsync(Request(HttpMethod.Post, "/api/v1/users", new { email = "NEWCOMER@alpha.example" }, idempotencyKey: "dup-user"));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Contains("Identity.Users.EmailTaken", await duplicate.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.SendAsync(Request(HttpMethod.Post, "/api/v1/users", new { email = "not an address" }, idempotencyKey: "bad"))).StatusCode);

        var changed = await OkAsync(await admin.SendAsync(Request(HttpMethod.Patch, $"/api/v1/users/{id}", new { displayName = "New Comer" }, etag, contentType: "application/merge-patch+json")));
        Assert.Equal("New Comer", changed.GetProperty("displayName").GetString());

        var invited = await OkAsync(await admin.GetAsync("/api/v1/users?filter[status]=invited&q=NEWCOMER"));
        Assert.Equal(id, Assert.Single(invited.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/v1/users?filter[status]=gone")).StatusCode);

        var disabled = await OkAsync(await admin.PostAsync($"/api/v1/users/{id}/actions/disable", null));
        Assert.Equal("disabled", disabled.GetProperty("status").GetString());
        Assert.Equal("disabled", (await OkAsync(await admin.PostAsync($"/api/v1/users/{id}/actions/disable", null))).GetProperty("status").GetString());

        // A user that never signed in goes back to invited, not to active.
        Assert.Equal("invited", (await OkAsync(await admin.PostAsync($"/api/v1/users/{id}/actions/enable", null))).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_patch_value_that_is_neither_text_nor_null_is_refused_and_null_clears_the_field()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var (id, etag) = await InviteAsync(admin, "patch@alpha.example");
        var url = $"/api/v1/users/{id}";
        var named = await admin.SendAsync(Request(HttpMethod.Patch, url, new { displayName = "Named" }, etag, contentType: "application/merge-patch+json"));
        Assert.Equal("Named", (await OkAsync(named)).GetProperty("displayName").GetString());
        var current = named.Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.SendAsync(Request(HttpMethod.Patch, url, new { displayName = 42 }, current, contentType: "application/merge-patch+json"))).StatusCode);
        Assert.Equal("Named", (await OkAsync(await admin.GetAsync(url))).GetProperty("displayName").GetString());
        var cleared = await admin.SendAsync(Request(HttpMethod.Patch, url, new { displayName = (string?)null }, current, contentType: "application/merge-patch+json"));
        Assert.Equal(JsonValueKind.Null, (await OkAsync(cleared)).GetProperty("displayName").ValueKind);
    }

    [Fact]
    public async Task A_filter_with_several_statuses_keeps_the_users_of_any_of_them()
    {
        var admin = _host.Client(IdentityHost.Admin);
        await InviteAsync(admin, "pending@alpha.example");
        await OkAsync(await admin.PostAsync($"/api/v1/users/{IdentityHost.Nobody}/actions/disable", null));
        var emails = async (string query) => (await OkAsync(await admin.GetAsync("/api/v1/users" + query))).GetProperty("items").EnumerateArray().Select(static u => u.GetProperty("email").GetString()!).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["nobody@alpha.example", "pending@alpha.example"], await emails("?filter[status]=invited,disabled"));
        Assert.Equal(["admin@alpha.example", "pending@alpha.example"], await emails("?filter[status]=active,invited").ContinueWith(static t => t.Result.Where(static e => e is "admin@alpha.example" or "pending@alpha.example").ToList()));
        Assert.Equal(["nobody@alpha.example"], await emails("?filter[status]=disabled"));
        Assert.Equal(4, (await emails(string.Empty)).Count);
    }

    [Fact]
    public async Task A_disabled_user_holds_nothing_even_with_its_roles()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var reader = _host.Client(IdentityHost.Reader);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/users")).StatusCode);
        await OkAsync(await admin.PostAsync($"/api/v1/users/{IdentityHost.Reader}/actions/disable", null));
        await Task.Delay(20);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync("/api/v1/users")).StatusCode);
        await OkAsync(await admin.PostAsync($"/api/v1/users/{IdentityHost.Reader}/actions/enable", null));
    }

    [Fact]
    public async Task One_tenant_cannot_see_or_change_another_tenants_users_and_roles()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var role = await CreateRoleAsync(admin, "Only in alpha");
        var other = _host.Client(IdentityHost.OtherAdmin);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/v1/roles/{role}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/v1/users/{IdentityHost.Reader}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PutAsync($"/api/v1/users/{IdentityHost.OtherAdmin}/roles/{role}", null)).StatusCode);
        var users = await OkAsync(await other.GetAsync("/api/v1/users"));
        Assert.Equal(["admin@beta.example"], users.GetProperty("items").EnumerateArray().Select(static u => u.GetProperty("email").GetString()!));
    }

    [Fact]
    public async Task A_user_is_invited_with_roles_and_only_roles_of_the_tenant_are_accepted()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var role = await CreateRoleAsync(admin);
        var response = await admin.SendAsync(Request(HttpMethod.Post, "/api/v1/users", new { email = "withrole@alpha.example", roleIds = new[] { role } }, idempotencyKey: "wr"));
        var body = await OkAsync(response, HttpStatusCode.Created);
        Assert.Equal(role, Assert.Single(body.GetProperty("roleIds").EnumerateArray()).GetString());
        var unknown = await admin.SendAsync(Request(HttpMethod.Post, "/api/v1/users", new { email = "unknownrole@alpha.example", roleIds = new[] { Guid.NewGuid() } }, idempotencyKey: "ur"));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [Fact]
    public async Task A_list_of_users_is_paged_and_the_cursor_is_bound_to_the_query()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var first = await OkAsync(await admin.GetAsync("/api/v1/users?limit=2&includeTotal=true"));
        Assert.Equal(2, first.GetProperty("items").GetArrayLength());
        Assert.Equal(3, first.GetProperty("totalCount").GetInt32());
        var cursor = Uri.EscapeDataString(first.GetProperty("nextCursor").GetString()!);
        var second = await OkAsync(await admin.GetAsync($"/api/v1/users?limit=2&cursor={cursor}"));
        Assert.Equal(1, second.GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync($"/api/v1/users?limit=2&q=x&cursor={cursor}")).StatusCode);
    }
}
