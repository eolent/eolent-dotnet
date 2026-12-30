using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.RecordAccess;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Identity.Tests;

/// <summary>The departments and their members over HTTP (hub spec/record-access.md section 5).</summary>
public sealed class DepartmentTests : IDisposable
{
    private readonly IdentityHost _host = new();

    public void Dispose() => _host.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private static HttpRequestMessage Request(HttpMethod method, string url, object? body = null, string? ifMatch = null, string? key = null, string contentType = "application/json")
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

        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        return request;
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode} instead of {(int)expected}: {await response.Content.ReadAsStringAsync()}");
        return expected == HttpStatusCode.NoContent ? default : await IdentityHost.ReadAsync(response);
    }

    private static async Task<string> CreateAsync(HttpClient admin, string name)
        => (await BodyAsync(await admin.SendAsync(Request(HttpMethod.Post, "/api/v1/departments", new { name }, key: Guid.NewGuid().ToString())), HttpStatusCode.Created)).GetProperty("id").GetString()!;

    private static async Task<string> InviteAsync(HttpClient admin, string email)
        => (await BodyAsync(await admin.SendAsync(Request(HttpMethod.Post, "/api/v1/users", new { email }, key: Guid.NewGuid().ToString())), HttpStatusCode.Created)).GetProperty("id").GetString()!;

    [Fact]
    public async Task An_import_row_names_an_active_department_that_the_caller_may_name()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var sales = Guid.Parse(await CreateAsync(admin, "Sales"));
        var support = Guid.Parse(await CreateAsync(admin, "Support"));
        var closed = await CreateAsync(admin, "Closed");
        var current = await BodyAsync(await admin.GetAsync(new Uri("/api/v1/departments/" + closed, UriKind.Relative)), HttpStatusCode.OK);
        await BodyAsync(await admin.SendAsync(Request(HttpMethod.Patch, "/api/v1/departments/" + closed, new { isActive = false }, ifMatch: $"\"{current.GetProperty("version").GetString()}\"", contentType: "application/merge-patch+json")), HttpStatusCode.OK);

        var reference = ImportReferences.Department("shop.Order");
        string[] names = ["sales", "support", "closed", "nobody"];

        async Task<Guid[]> FoundAsync(RecordScope? scope)
        {
            using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
            using var caller = AmbientRecordScope.Use(scope);
            await using var services = _host.Services.CreateAsyncScope();
            return [.. (await reference.Find(services.ServiceProvider, names, default)).Select(static m => (Guid)m.Id).Order()];
        }

        var none = new HashSet<string>();
        Assert.Equal([sales], await FoundAsync(new RecordScope(Guid.NewGuid(), [sales, Guid.Parse(closed)], none, none)));
        Assert.Equal(new[] { sales, support }.Order(), await FoundAsync(new RecordScope(Guid.NewGuid(), [sales], none, new HashSet<string> { "shop.Order" })));
        Assert.Empty(await FoundAsync(new RecordScope(Guid.NewGuid(), [], none, new HashSet<string> { "shop.Claim" })));
        Assert.Empty(await FoundAsync(null));
    }

    [Fact]
    public async Task A_department_is_created_listed_renamed_and_deactivated_never_deleted()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var id = await CreateAsync(admin, "Legal");
        var url = $"/api/v1/departments/{id}";
        var got = await admin.GetAsync(url);
        var etag = got.Headers.ETag!.Tag;
        Assert.True((await BodyAsync(got, HttpStatusCode.OK)).GetProperty("isActive").GetBoolean());

        Assert.Equal(HttpStatusCode.PreconditionRequired, (await admin.SendAsync(Request(HttpMethod.Patch, url, new { name = "Legal team" }, contentType: "application/merge-patch+json"))).StatusCode);
        var renamed = await BodyAsync(await admin.SendAsync(Request(HttpMethod.Patch, url, new { name = "Legal team", isActive = false }, etag, contentType: "application/merge-patch+json")), HttpStatusCode.OK);
        Assert.Equal("Legal team", renamed.GetProperty("name").GetString());
        Assert.False(renamed.GetProperty("isActive").GetBoolean());

        var list = await BodyAsync(await admin.GetAsync("/api/v1/departments"), HttpStatusCode.OK);
        Assert.Contains("Legal team", list.GetProperty("items").EnumerateArray().Select(static d => d.GetProperty("name").GetString()));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await admin.DeleteAsync(url)).StatusCode);
    }

    [Fact]
    public async Task A_department_name_is_unique_in_the_tenant_whatever_its_case()
    {
        var admin = _host.Client(IdentityHost.Admin);
        await CreateAsync(admin, "Sales");
        var again = await admin.SendAsync(Request(HttpMethod.Post, "/api/v1/departments", new { name = "SALES" }, key: "dup"));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task A_blank_or_missing_body_is_refused_not_stored()
    {
        var admin = _host.Client(IdentityHost.Admin);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.SendAsync(Request(HttpMethod.Post, "/api/v1/departments", new { name = "   " }, key: "blank"))).StatusCode);
        using var empty = Request(HttpMethod.Post, "/api/v1/departments", key: "empty");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.SendAsync(empty)).StatusCode);

        var id = await CreateAsync(admin, "Support");
        var etag = (await admin.GetAsync($"/api/v1/departments/{id}")).Headers.ETag!.Tag;
        using var emptyPatch = Request(HttpMethod.Patch, $"/api/v1/departments/{id}", ifMatch: etag, contentType: "application/merge-patch+json");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.SendAsync(emptyPatch)).StatusCode);
    }

    [Fact]
    public async Task Members_are_added_and_removed_idempotently_and_each_person_sees_its_active_departments()
    {
        var admin = _host.Client(IdentityHost.Admin);
        var id = await CreateAsync(admin, "Sales");
        var user = await InviteAsync(admin, "ann@alpha.example");
        var member = $"/api/v1/departments/{id}/members/{user}";

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsync(member, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsync(member, null)).StatusCode);
        var members = await BodyAsync(await admin.GetAsync($"/api/v1/departments/{id}/members"), HttpStatusCode.OK);
        Assert.Equal(user, Assert.Single(members.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());

        // The administrator is not a member: it has no department of its own.
        Assert.Empty((await BodyAsync(await admin.GetAsync("/api/v1/me/departments"), HttpStatusCode.OK)).GetProperty("items").EnumerateArray());

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync(member)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync(member)).StatusCode);
        Assert.Empty((await BodyAsync(await admin.GetAsync($"/api/v1/departments/{id}/members"), HttpStatusCode.OK)).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsync($"/api/v1/departments/{id}/members/{Guid.NewGuid()}", null)).StatusCode);
    }

    [Fact]
    public async Task A_caller_without_the_permissions_is_refused()
    {
        var reader = _host.Client(IdentityHost.Reader);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync("/api/v1/departments")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.SendAsync(Request(HttpMethod.Post, "/api/v1/departments", new { name = "X" }, key: "k"))).StatusCode);

        // Every signed-in caller may ask for its own departments.
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/me/departments")).StatusCode);
    }
}
