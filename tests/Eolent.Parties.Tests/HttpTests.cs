using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Eolent.Kernel.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Parties.Tests;

/// <summary>What the Parties endpoints do over HTTP in the real pipeline: the version precondition (X1), idempotency keys (X2), permissions, the tenant boundary (C5) and what a read shows (P2, D2, K2).</summary>
public sealed class HttpTests : IDisposable
{
    private readonly PartiesHost _host = new();

    public void Dispose() => _host.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private static HttpRequestMessage Request(HttpMethod method, string url, object? body = null, string? ifMatch = null, string? idempotencyKey = null, string contentType = "application/json")
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = PartiesHost.Json(body, contentType);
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

    private async Task<HttpResponseMessage> OkAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.Created)
    {
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode} instead of {(int)expected}: {await response.Content.ReadAsStringAsync()} {string.Join(Environment.NewLine, _host.Errors)}");
        return response;
    }

    private static async Task<(string Id, string ETag)> CreateCompanyAsync(HttpClient client, string name = "Acme")
    {
        var response = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/companies", new { name, kind = "legalEntity" }, idempotencyKey: Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return ((await PartiesHost.ReadAsync(response)).GetProperty("id").GetString()!, response.Headers.ETag!.Tag);
    }

    [Fact]
    [Trait("requirement", "X1")]
    public async Task A_change_needs_the_version_the_user_saw_and_a_stale_one_is_refused()
    {
        var client = _host.Client(PartiesHost.Admin);
        var (id, etag) = await CreateCompanyAsync(client);
        var url = $"/api/v1/companies/{id}";
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await client.SendAsync(Request(HttpMethod.Patch, url, new { name = "New" }, contentType: "application/merge-patch+json"))).StatusCode);

        var changed = await client.SendAsync(Request(HttpMethod.Patch, url, new { name = "New" }, etag, contentType: "application/merge-patch+json"));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.NotEqual(etag, changed.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await client.SendAsync(Request(HttpMethod.Patch, url, new { name = "Stale" }, etag, contentType: "application/merge-patch+json"))).StatusCode);

        // The other changes need it too: deactivating, adding an address, erasing.
        var current = changed.Headers.ETag.Tag;
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await client.SendAsync(Request(HttpMethod.Post, url + "/deactivate"))).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await client.SendAsync(Request(HttpMethod.Post, url + "/deactivate", ifMatch: etag))).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await client.SendAsync(Request(HttpMethod.Post, url + "/addresses", new { type = "postal", line1 = "x", city = "y", country = "CZ" }, idempotencyKey: "a1"))).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await client.SendAsync(Request(HttpMethod.Post, url + "/erase", idempotencyKey: "e1"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Post, url + "/deactivate", ifMatch: current))).StatusCode);
    }

    [Fact]
    [Trait("requirement", "X1")]
    public async Task The_precondition_is_answered_before_a_body_that_is_not_json()
    {
        var client = _host.Client(PartiesHost.Admin);
        var (id, etag) = await CreateCompanyAsync(client);
        var url = $"/api/v1/companies/{id}";
        foreach (var path in new[] { url, url + "/addresses/" + Guid.NewGuid() })
        {
            var stale = new HttpRequestMessage(HttpMethod.Patch, path) { Content = new StringContent("not json", System.Text.Encoding.UTF8, "application/merge-patch+json") };
            stale.Headers.TryAddWithoutValidation("If-Match", "\"stale\"");
            Assert.Equal(HttpStatusCode.PreconditionFailed, (await client.SendAsync(stale)).StatusCode);
            var missing = new HttpRequestMessage(HttpMethod.Patch, path) { Content = new StringContent("not json", System.Text.Encoding.UTF8, "application/merge-patch+json") };
            Assert.Equal(HttpStatusCode.PreconditionRequired, (await client.SendAsync(missing)).StatusCode);
        }

        var add = new HttpRequestMessage(HttpMethod.Post, url + "/addresses") { Content = new StringContent("not json", System.Text.Encoding.UTF8, "application/json") };
        add.Headers.TryAddWithoutValidation("If-Match", "\"stale\"");
        add.Headers.TryAddWithoutValidation("Idempotency-Key", "k-order");
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await client.SendAsync(add)).StatusCode);
        Assert.NotEmpty(etag);
    }

    [Fact]
    [Trait("requirement", "X2")]
    public async Task Creating_with_the_same_idempotency_key_twice_makes_one_company()
    {
        var client = _host.Client(PartiesHost.Admin);
        var body = new { name = "Once", kind = "legalEntity" };
        var first = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/companies", body, idempotencyKey: "same-key"));
        var second = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/companies", body, idempotencyKey: "same-key"));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal((await PartiesHost.ReadAsync(first)).GetProperty("id").GetString(), (await PartiesHost.ReadAsync(second)).GetProperty("id").GetString());
        var list = await PartiesHost.ReadAsync(await client.GetAsync("/api/v1/companies"));
        Assert.Equal(1, list.GetProperty("items").GetArrayLength());
        var different = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/companies", new { name = "Other", kind = "legalEntity" }, idempotencyKey: "same-key"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, different.StatusCode);
    }

    [Fact]
    [Trait("requirement", "C1")]
    public async Task A_user_without_the_permission_is_refused_and_a_reader_reads()
    {
        var reader = _host.Client(PartiesHost.Reader);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.SendAsync(Request(HttpMethod.Post, "/api/v1/companies", new { name = "X", kind = "legalEntity" }, idempotencyKey: "k"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/companies")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync("/api/v1/memberships")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _host.Client(PartiesHost.Admin).SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/v1/companies") { Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "nonsense") } })).StatusCode);
    }

    [Fact]
    [Trait("requirement", "C5")]
    public async Task Another_tenant_sees_none_of_the_parties_and_a_foreign_id_is_a_404()
    {
        var alpha = _host.Client(PartiesHost.Admin);
        var beta = _host.Client(ConformanceFixture.UserB.Subject, ConformanceFixture.TenantB);
        var (id, _) = await CreateCompanyAsync(alpha);
        Assert.Equal(HttpStatusCode.NotFound, (await beta.GetAsync($"/api/v1/companies/{id}")).StatusCode);
        Assert.Equal(0, (await PartiesHost.ReadAsync(await beta.GetAsync("/api/v1/companies"))).GetProperty("items").GetArrayLength());
        Assert.Equal(1, (await PartiesHost.ReadAsync(await alpha.GetAsync("/api/v1/companies"))).GetProperty("items").GetArrayLength());
    }

    [Fact]
    [Trait("requirement", "C3")]
    public async Task A_duplicate_number_is_a_validation_error_that_names_the_existing_company()
    {
        var client = _host.Client(PartiesHost.Admin);
        var first = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/companies", new { name = "One", kind = "legalEntity", registrationNumber = "123 456", country = "CZ" }, idempotencyKey: "k1"));
        var id = (await PartiesHost.ReadAsync(first)).GetProperty("id").GetString();
        var second = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/companies", new { name = "Two", kind = "legalEntity", registrationNumber = "123456", country = "cz" }, idempotencyKey: "k2"));
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        var text = await second.Content.ReadAsStringAsync();
        Assert.Contains("Parties.Company.RegistrationNumberExists", text, StringComparison.Ordinal);
        Assert.True(text.Contains(id!, StringComparison.Ordinal), text);
    }

    [Fact]
    [Trait("requirement", "P2")]
    [Trait("requirement", "D2")]
    public async Task A_found_person_shows_the_companies_they_are_in_today_and_D2_deactivating_the_company_keeps_the_membership()
    {
        var client = _host.Client(PartiesHost.Admin);
        var (companyId, companyTag) = await CreateCompanyAsync(client);
        var person = await OkAsync(await client.SendAsync(Request(HttpMethod.Post, "/api/v1/people", new { firstName = "Jan", lastName = "Nowak" }, idempotencyKey: "p1")));
        var personId = (await PartiesHost.ReadAsync(person)).GetProperty("id").GetString();
        var seeded = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/relationship-names/starting-set"));
        var names = await PartiesHost.ReadAsync(seeded);
        Assert.Equal(5, names.GetProperty("items").GetArrayLength());
        var director = names.GetProperty("items").EnumerateArray().Single(n => n.GetProperty("code").GetString() == "director").GetProperty("id").GetString();
        var membership = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/memberships", new { companyId, personId, relationshipNameId = director, validFrom = "2020-01-01" }, idempotencyKey: "m1"));
        Assert.Equal(HttpStatusCode.Created, membership.StatusCode);
        var membershipId = (await PartiesHost.ReadAsync(membership)).GetProperty("id").GetString();

        var found = await PartiesHost.ReadAsync(await client.GetAsync("/api/v1/people?q=nowak"));
        var item = Assert.Single(found.GetProperty("items").EnumerateArray());
        Assert.Equal(companyId, Assert.Single(item.GetProperty("companyIds").EnumerateArray()).GetString());

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/companies/{companyId}/deactivate", ifMatch: companyTag))).StatusCode);
        var after = await PartiesHost.ReadAsync(await client.GetAsync($"/api/v1/memberships/{membershipId}"));
        Assert.True(after.GetProperty("isCurrent").GetBoolean());
        Assert.Equal(JsonValueKindNull, after.GetProperty("validTo").ValueKind);
        Assert.Equal(0, (await PartiesHost.ReadAsync(await client.GetAsync("/api/v1/companies"))).GetProperty("items").GetArrayLength());
        Assert.Equal(1, (await PartiesHost.ReadAsync(await client.GetAsync("/api/v1/companies?filter[status]=active,deactivated"))).GetProperty("items").GetArrayLength());
    }

    private const System.Text.Json.JsonValueKind JsonValueKindNull = System.Text.Json.JsonValueKind.Null;

    [Fact]
    [Trait("requirement", "K2")]
    public async Task The_company_lookup_returns_the_facts_other_modules_keep_with_the_primary_address()
    {
        var client = _host.Client(PartiesHost.Admin);
        var (id, tag) = await CreateCompanyAsync(client, "Facts Ltd");
        var added = await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/companies/{id}/addresses", new { type = "registeredOffice", line1 = "Main 1", city = "Brno", country = "cz" }, tag, "a-1"));
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        var body = await PartiesHost.ReadAsync(added);
        Assert.True(body.GetProperty("addresses")[0].GetProperty("isPrimary").GetBoolean());
        Assert.Equal("CZ", body.GetProperty("addresses")[0].GetProperty("country").GetString());

        using var scope = _host.Services.CreateAsyncScope();
        using var tenant = Eolent.Kernel.Tenants.AmbientTenantContext.Use(ConformanceFixture.TenantA);
        var lookup = scope.ServiceProvider.GetRequiredService<Eolent.Parties.Contracts.ICompanyLookup>();
        var info = await lookup.GetAsync(Guid.Parse(id), default);
        Assert.Equal("Facts Ltd", info!.Name);
        Assert.Equal("Brno", info.PrimaryAddress!.City);
        Assert.Equal("active", info.Status);
        Assert.Empty(info.OtherAddresses);
    }

    [Fact]
    [Trait("requirement", "K3")]
    public async Task The_migration_side_needs_the_host_permission_and_ordinary_users_cannot_hold_it()
    {
        var (id, _) = await CreateCompanyAsync(_host.Client(PartiesHost.Admin));
        using (var scope = _host.Services.CreateAsyncScope())
        {
            using var tenant = Eolent.Kernel.Tenants.AmbientTenantContext.Use(ConformanceFixture.TenantA);
            using var caller = Eolent.Kernel.Authorization.AmbientCaller.Use(new Eolent.Kernel.Authorization.Caller(Eolent.Kernel.Authorization.PrincipalKind.User, PartiesHost.Admin, ConformanceFixture.TenantA));
            var migration = scope.ServiceProvider.GetRequiredService<Eolent.Parties.Contracts.IPartiesMigration>();

            // The tenant administrator holds every tenant permission, and this one is not a tenant permission.
            await Assert.ThrowsAsync<Eolent.Kernel.Errors.EolentException>(() => migration.ResolveAsync("company", "erp:1", default));
        }

        using (var scope = _host.Services.CreateAsyncScope())
        {
            using var tenant = Eolent.Kernel.Tenants.AmbientTenantContext.Use(ConformanceFixture.TenantA);
            using var caller = Eolent.Kernel.Authorization.AmbientCaller.Use(new Eolent.Kernel.Authorization.Caller(Eolent.Kernel.Authorization.PrincipalKind.Host, PartiesHost.Operator, ConformanceFixture.TenantA));
            var migration = scope.ServiceProvider.GetRequiredService<Eolent.Parties.Contracts.IPartiesMigration>();
            await migration.AttachLegacyIdAsync("company", Guid.Parse(id), "erp:1", default);
            Assert.Equal(Guid.Parse(id), (await migration.ResolveAsync("company", "erp:1", default)).Id);
        }
    }

    [Fact]
    [Trait("requirement", "M6")]
    public async Task Ending_a_membership_with_a_subordinate_is_a_validation_error_over_HTTP()
    {
        var client = _host.Client(PartiesHost.Admin);
        var (companyId, _) = await CreateCompanyAsync(client);
        var names = await PartiesHost.ReadAsync(await client.SendAsync(Request(HttpMethod.Post, "/api/v1/relationship-names/starting-set")));
        var role = names.GetProperty("items")[0].GetProperty("id").GetString();
        async Task<(string Id, string Tag)> LinkAsync(string first, string last, string? boss, string key)
        {
            var person = await PartiesHost.ReadAsync(await OkAsync(await client.SendAsync(Request(HttpMethod.Post, "/api/v1/people", new { firstName = first, lastName = last }, idempotencyKey: "p" + key))));
            var response = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/memberships", new { companyId, personId = person.GetProperty("id").GetString(), relationshipNameId = role, validFrom = "2026-01-01", reportsToMembershipId = boss }, idempotencyKey: "m" + key));
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return ((await PartiesHost.ReadAsync(response)).GetProperty("id").GetString()!, response.Headers.ETag!.Tag);
        }

        var (bossId, bossTag) = await LinkAsync("Anna", "Boss", null, "1");
        await LinkAsync("Bob", "Worker", bossId, "2");
        var refused = await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/memberships/{bossId}/end", new { validTo = "2026-06-30" }, bossTag));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("Parties.Membership.HasCurrentSubordinates", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var tree = await PartiesHost.ReadAsync(await client.GetAsync($"/api/v1/companies/{companyId}/hierarchy"));
        Assert.Equal(2, tree.GetProperty("items").GetArrayLength());
    }
}
