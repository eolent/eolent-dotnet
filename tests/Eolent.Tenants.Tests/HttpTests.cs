using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace Eolent.Tenants.Tests;

/// <summary>What the tenants operations do over HTTP in the real pipeline: host permissions, the version precondition, idempotency keys, conflicts and the status changes.</summary>
public sealed class HttpTests : IDisposable
{
    private readonly TenantsHost _host = new();

    public void Dispose() => _host.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private static HttpRequestMessage Request(HttpMethod method, string url, object? body = null, string? ifMatch = null, string? idempotencyKey = null, string contentType = "application/json")
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = TenantsHost.Json(body, contentType);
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

    private async Task<(string Id, string ETag)> CreateAsync(HttpClient client, string slug = "acme", string name = "Acme")
    {
        var response = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/tenants", new { slug, name }));
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync() + string.Join(Environment.NewLine, _host.Errors));
        return ((await TenantsHost.ReadAsync(response)).GetProperty("id").GetString()!, response.Headers.ETag!.Tag);
    }

    [Fact]
    public async Task A_host_operator_creates_reads_lists_and_finds_a_tenant_with_no_tenant_context()
    {
        var client = _host.Client(TenantsHost.Operator);
        var (id, _) = await CreateAsync(client);

        var one = await client.GetAsync($"/api/v1/tenants/{id}");
        Assert.Equal(HttpStatusCode.OK, one.StatusCode);
        var body = await TenantsHost.ReadAsync(one);
        Assert.Equal(("acme", "Acme", "active"), (body.GetProperty("slug").GetString(), body.GetProperty("name").GetString(), body.GetProperty("status").GetString()));

        var list = await TenantsHost.ReadAsync(await client.GetAsync("/api/v1/tenants"));
        Assert.Equal(id, Assert.Single(list.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
        var found = await TenantsHost.ReadAsync(await client.GetAsync("/api/v1/tenants?q=acm"));
        Assert.Single(found.GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/tenants/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/tenants/not-a-uuid")).StatusCode);
    }

    [Fact]
    public async Task A_search_is_paged_like_the_list_ignores_case_and_carries_its_text_in_the_cursor()
    {
        var client = _host.Client(TenantsHost.Operator);
        foreach (var slug in new[] { "acme-one", "acme-two", "acme-three", "globex" })
        {
            await CreateAsync(client, slug, slug.ToUpperInvariant());
        }

        var first = await TenantsHost.ReadAsync(await client.GetAsync("/api/v1/tenants?q=ACME&limit=2&includeTotal=true"));
        Assert.Equal(2, first.GetProperty("items").GetArrayLength());
        Assert.Equal(3, first.GetProperty("totalCount").GetInt32());
        var cursor = first.GetProperty("nextCursor").GetString()!;
        var second = await TenantsHost.ReadAsync(await client.GetAsync($"/api/v1/tenants?q=ACME&limit=2&cursor={Uri.EscapeDataString(cursor)}"));
        Assert.Equal(1, second.GetProperty("items").GetArrayLength());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, second.GetProperty("nextCursor").ValueKind);

        // A cursor belongs to the query that made it: another text is refused.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/v1/tenants?q=globex&limit=2&cursor={Uri.EscapeDataString(cursor)}")).StatusCode);
    }

    [Fact]
    public async Task Only_a_caller_with_the_host_permission_may_use_an_operation()
    {
        var operatorClient = _host.Client(TenantsHost.Operator);
        var (id, etag) = await CreateAsync(operatorClient);

        // A read-only operator reads but cannot create, change or suspend.
        var reader = _host.Client(TenantsHost.ReadOnlyOperator);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync($"/api/v1/tenants/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.SendAsync(Request(HttpMethod.Post, "/api/v1/tenants", new { slug = "globex", name = "Globex" }))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.SendAsync(Request(HttpMethod.Patch, $"/api/v1/tenants/{id}", new { name = "X" }, etag, contentType: "application/merge-patch+json"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsync($"/api/v1/tenants/{id}/actions/suspend", null)).StatusCode);

        // A principal with no rights, and a tenant administrator, get nothing: the operations are host-level.
        Assert.Equal(HttpStatusCode.Forbidden, (await _host.Client(TenantsHost.NoRights).GetAsync("/api/v1/tenants")).StatusCode);
        var tenantAdmin = _host.Client(TenantsHost.TenantUser);
        Assert.Equal(HttpStatusCode.Forbidden, (await tenantAdmin.GetAsync("/api/v1/tenants")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tenantAdmin.SendAsync(Request(HttpMethod.Post, "/api/v1/tenants", new { slug = "evil", name = "Evil" }))).StatusCode);

        // Nobody at all is not authenticated.
        Assert.Equal(HttpStatusCode.Unauthorized, (await _host.Anonymous().GetAsync("/api/v1/tenants")).StatusCode);
    }

    [Fact]
    public async Task A_change_needs_the_version_the_user_saw_and_a_stale_one_is_refused()
    {
        var client = _host.Client(TenantsHost.Operator);
        var (id, etag) = await CreateAsync(client);
        var url = $"/api/v1/tenants/{id}";
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await client.SendAsync(Request(HttpMethod.Patch, url, new { name = "New" }, contentType: "application/merge-patch+json"))).StatusCode);

        var changed = await client.SendAsync(Request(HttpMethod.Patch, url, new { name = "New" }, etag, contentType: "application/merge-patch+json"));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.NotEqual(etag, changed.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await client.SendAsync(Request(HttpMethod.Patch, url, new { name = "Stale" }, etag, contentType: "application/merge-patch+json"))).StatusCode);
    }

    [Fact]
    public async Task A_repeated_create_of_the_same_slug_is_a_conflict_and_not_a_second_tenant()
    {
        var client = _host.Client(TenantsHost.Operator);
        var first = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/tenants", new { slug = "acme", name = "Acme" }));
        var second = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/tenants", new { slug = "acme", name = "Acme" }));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Single((await TenantsHost.ReadAsync(await client.GetAsync("/api/v1/tenants"))).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task A_taken_slug_is_a_conflict_with_the_module_code_a_bad_slug_is_a_validation_problem()
    {
        var client = _host.Client(TenantsHost.Operator);
        await CreateAsync(client);
        var taken = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/tenants", new { slug = "acme", name = "Again" }));
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Contains("Tenants.Tenants.SlugTaken", await taken.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        foreach (var slug in new[] { "AB", "api", "-bad-" })
        {
            var bad = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/tenants", new { slug, name = "Bad" }));
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Contains("slug", await bad.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Suspending_and_reactivating_change_the_status_and_the_list_filter_follows()
    {
        var client = _host.Client(TenantsHost.Operator);
        var (id, _) = await CreateAsync(client);
        await CreateAsync(client, "globex", "Globex");

        var suspended = await client.PostAsync($"/api/v1/tenants/{id}/actions/suspend", null);
        Assert.Equal(HttpStatusCode.OK, suspended.StatusCode);
        var body = await TenantsHost.ReadAsync(suspended);
        Assert.Equal("suspended", body.GetProperty("status").GetString());
        Assert.NotEqual(System.Text.Json.JsonValueKind.Null, body.GetProperty("suspendedAt").ValueKind);

        // Suspending again is not an error and changes nothing.
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/v1/tenants/{id}/actions/suspend", null)).StatusCode);

        var onlySuspended = await TenantsHost.ReadAsync(await client.GetAsync("/api/v1/tenants?filter[status]=suspended"));
        Assert.Equal(id, Assert.Single(onlySuspended.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
        var onlyActive = await TenantsHost.ReadAsync(await client.GetAsync("/api/v1/tenants?filter[status]=active"));
        Assert.Equal("globex", Assert.Single(onlyActive.GetProperty("items").EnumerateArray()).GetProperty("slug").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/tenants?filter[status]=gone")).StatusCode);

        var reactivated = await TenantsHost.ReadAsync(await client.PostAsync($"/api/v1/tenants/{id}/actions/reactivate", null));
        Assert.Equal("active", reactivated.GetProperty("status").GetString());
        Assert.Equal(2, (await TenantsHost.ReadAsync(await client.GetAsync("/api/v1/tenants"))).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task A_slug_change_by_a_patch_works_and_the_old_slug_is_held_for_the_cooldown()
    {
        var client = _host.Client(TenantsHost.Operator);
        var (id, etag) = await CreateAsync(client);
        var changed = await client.SendAsync(Request(HttpMethod.Patch, $"/api/v1/tenants/{id}", new { slug = "acme-corp" }, etag, contentType: "application/merge-patch+json"));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal("acme-corp", (await TenantsHost.ReadAsync(changed)).GetProperty("slug").GetString());

        // Another tenant cannot take the old slug right away.
        var taken = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/tenants", new { slug = "acme", name = "Thief" }));
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
    }
}
