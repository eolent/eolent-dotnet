using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Identity.Contracts;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Identity.Tests;

/// <summary>
/// The names-only lookup of people (hub <c>spec/permissions.md</c> section 2, "Picking a person"; conformance cases 1 to 8 of the plan <c>people-picker</c>): <c>GET /api/v1/user-lookup</c>, <c>IPrincipalLookup.SearchAsync</c>
/// and the permission <c>Identity.People.Read</c>. The paging, the order and the matching are tested on the in-memory provider here and on PostgreSQL and SQL Server in the data contract.
/// </summary>
public sealed class PeopleTests : IAsyncDisposable
{
    private const string People = "Identity.People.Read";
    private static readonly Guid Granted = Guid.Parse("a0000000-0000-4000-8000-0000000000d2");
    private static readonly Guid Plain = Guid.Parse("a0000000-0000-4000-8000-0000000000d1");

    // Display names set on the seeded users, by number: ordinal order (upper case before lower case, U+FF21 before the emoji above U+FFFF, which UTF-16 would put after it).
    private static readonly string[] Names = ["zoe", "Alice Alpha", "alice lower", "Bob Builder", "Álvaro", "Ａ wide", "\U0001F600 smile", "ann@elsewhere.example", "Disabled Dora"];
    private static readonly Guid[] Ids = [.. Enumerable.Range(10, Names.Length).Select(static i => Guid.Parse($"a0000000-0000-4000-8000-0000000000{i:x2}"))];

    private readonly IdentityHost _host = new(settings =>
    {
        // An agent with no grant and an agent granted the permission explicitly (a principal that has a grant is how the seed makes one; the checker decides by the caller's kind).
        for (var i = 0; i < Names.Length; i++)
        {
            settings[$"Identity:Seed:Principals:{10 + i}:TenantId"] = ConformanceFixture.TenantA.ToString();
            settings[$"Identity:Seed:Principals:{10 + i}:PrincipalId"] = Ids[i].ToString();
            settings[$"Identity:Seed:Principals:{10 + i}:Email"] = $"person{i}@alpha.example";
        }

        settings["Identity:Seed:Principals:4:TenantId"] = ConformanceFixture.TenantA.ToString();
        settings["Identity:Seed:Principals:4:PrincipalId"] = Plain.ToString();
        settings["Identity:Seed:Principals:4:Email"] = "agent@alpha.example";
        settings["Identity:Seed:Principals:5:TenantId"] = ConformanceFixture.TenantA.ToString();
        settings["Identity:Seed:Principals:5:PrincipalId"] = Granted.ToString();
        settings["Identity:Seed:Principals:5:Email"] = "granted-agent@alpha.example";
        settings["Identity:Seed:Principals:5:Permissions:0"] = People;
    });

    private HttpClient Admin => _host.Client(IdentityHost.Admin);

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private async Task NameEverybodyAsync()
    {
        for (var i = 0; i < Names.Length; i++)
        {
            await SetNameAsync(Ids[i], Names[i]);
        }

        await SetNameAsync(IdentityHost.Reader, "Rita Reader");
        await Admin.PostAsync($"/api/v1/users/{Ids[^1]}/actions/disable", null);
        var invite = await Admin.PostAsync("/api/v1/users", IdentityHost.Json(new { email = "ivan@alpha.example", displayName = "Ivan Invited" }));
        Assert.Equal(HttpStatusCode.Created, invite.StatusCode);
    }

    private async Task SetNameAsync(Guid user, string name)
    {
        var current = await Admin.GetAsync($"/api/v1/users/{user}");
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/users/{user}") { Content = IdentityHost.Json(new { displayName = name }, "application/merge-patch+json") };
        request.Headers.TryAddWithoutValidation("If-Match", current.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK, (await Admin.SendAsync(request)).StatusCode);
    }

    private static async Task<JsonElement> ListAsync(HttpClient client, string query = "", HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await client.GetAsync("/api/v1/user-lookup" + query);
        Assert.Equal(expected, response.StatusCode);
        return await IdentityHost.ReadAsync(response);
    }

    private static IReadOnlyList<string?> NamesOf(JsonElement page) => [.. page.GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("displayName").GetString())];

    private static Caller User(Guid id) => new(PrincipalKind.User, id, ConformanceFixture.TenantA);

    private async Task<bool> HasAsync(Caller caller)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPermissionChecker>().HasAsync(caller, People, CancellationToken.None);
    }

    // Case 1
    [Fact]
    public async Task Any_active_user_gets_the_active_users_as_an_id_and_a_display_name_and_nothing_else()
    {
        await NameEverybodyAsync();

        // Nobody holds no role at all; the lookup is open to every active user.
        var page = await ListAsync(_host.Client(IdentityHost.Nobody));
        var items = page.GetProperty("items").EnumerateArray().ToList();
        Assert.All(items, static item => Assert.Equal(["displayName", "id"], item.EnumerateObject().Select(static p => p.Name).Order(StringComparer.Ordinal)));
        Assert.Contains(items, item => item.GetProperty("id").GetGuid() == IdentityHost.Admin);
        Assert.Contains(items, item => item.GetProperty("id").GetGuid() == Ids[1] && item.GetProperty("displayName").GetString() == "Alice Alpha");
        Assert.DoesNotContain("@alpha.example", page.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("status", page.GetRawText(), StringComparison.OrdinalIgnoreCase);

        // The same for a user whose roles hold something else, and for the administrator.
        Assert.Equal(items.Count, (await ListAsync(_host.Client(IdentityHost.Reader))).GetProperty("items").GetArrayLength());
        Assert.Equal(items.Count, (await ListAsync(Admin)).GetProperty("items").GetArrayLength());
    }

    // Case 2
    [Fact]
    public async Task An_invited_user_a_disabled_user_and_an_agent_without_the_grant_hold_nothing_and_the_group_does_not_contain_it()
    {
        await NameEverybodyAsync();
        var invited = (await IdentityHost.ReadAsync(await Admin.GetAsync("/api/v1/users?filter[status]=invited"))).GetProperty("items")[0].GetProperty("id").GetGuid();
        Assert.False(await HasAsync(User(invited)));
        Assert.False(await HasAsync(User(Ids[^1])));
        Assert.False(await HasAsync(new Caller(PrincipalKind.Agent, Plain, ConformanceFixture.TenantA, IdentityHost.Nobody)));

        // A disabled user's token no longer gets in: the answer is a refusal, never the list.
        Assert.NotEqual(HttpStatusCode.OK, (await _host.Client(Ids[^1]).GetAsync("/api/v1/user-lookup")).StatusCode);

        // The permission has no parent: granting the whole group Identity.Users never gives it, and it is a tenant permission.
        var catalog = _host.Services.GetRequiredService<IPermissionCatalog>();
        Assert.Null(catalog.FindPermission(People)!.Parent);
        Assert.Equal(PermissionScope.Tenant, catalog.FindPermission(People)!.Scope);
        Assert.DoesNotContain(People, catalog.Below("Identity.Users", PermissionScope.Tenant));
        Assert.Contains(People, catalog.EveryonePermissions);
    }

    // Case 3
    [Fact]
    public async Task The_query_matches_the_display_name_without_regard_to_case_and_never_an_email_address()
    {
        await NameEverybodyAsync();
        var client = _host.Client(IdentityHost.Nobody);
        Assert.Equal(["Alice Alpha", "alice lower"], NamesOf(await ListAsync(client, "?q=ALICE")));
        Assert.Equal(["Alice Alpha"], NamesOf(await ListAsync(client, "?q=lpha")));

        // The e-mail addresses are all of alpha.example: no part of one finds anybody.
        Assert.Empty(NamesOf(await ListAsync(client, "?q=alpha.example")));
        Assert.Empty(NamesOf(await ListAsync(client, "?q=admin@alpha.example")));
        Assert.Empty(NamesOf(await ListAsync(client, "?q=person1%40")));
        Assert.Empty(NamesOf(await ListAsync(client, "?q=admin")));
    }

    // Case 4
    [Fact]
    public async Task An_invited_user_and_a_disabled_user_are_not_returned()
    {
        await NameEverybodyAsync();
        var page = await ListAsync(_host.Client(IdentityHost.Nobody), "?limit=200");
        Assert.DoesNotContain("Ivan Invited", NamesOf(page));
        Assert.DoesNotContain("Disabled Dora", NamesOf(page));
        Assert.Empty(NamesOf(await ListAsync(_host.Client(IdentityHost.Nobody), "?q=dora")));
        Assert.Empty(NamesOf(await ListAsync(_host.Client(IdentityHost.Nobody), "?q=ivan")));
    }

    // Case 5
    [Fact]
    public async Task Another_tenants_users_are_never_returned()
    {
        await NameEverybodyAsync();
        var theirs = await ListAsync(_host.Client(IdentityHost.OtherAdmin));
        var ids = theirs.GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("id").GetGuid()).ToList();
        Assert.Equal([IdentityHost.OtherAdmin], ids);
        Assert.Equal(1, (await ListAsync(_host.Client(IdentityHost.OtherAdmin), "?includeTotal=true")).GetProperty("totalCount").GetInt32());

        var ours = await ListAsync(_host.Client(IdentityHost.Nobody), "?limit=200");
        Assert.DoesNotContain(ours.GetProperty("items").EnumerateArray(), static i => i.GetProperty("id").GetGuid() == IdentityHost.OtherAdmin);
    }

    // Case 6
    [Fact]
    public async Task The_limit_is_checked_the_order_is_by_name_with_the_unnamed_last_and_a_page_carries_a_cursor_and_the_total_only_on_request()
    {
        await NameEverybodyAsync();
        var client = _host.Client(IdentityHost.Nobody);
        Assert.Equal("Eolent.Validation", (await ListAsync(client, "?limit=201", HttpStatusCode.BadRequest)).GetProperty("code").GetString());
        await ListAsync(client, "?limit=0", HttpStatusCode.BadRequest);
        await ListAsync(client, "?limit=200");

        // Descending, another sort, a filter, and a cursor that is not ours are all refused.
        await ListAsync(client, "?sort=-displayName", HttpStatusCode.BadRequest);
        await ListAsync(client, "?sort=createdAt", HttpStatusCode.BadRequest);
        await ListAsync(client, "?filter[status]=active", HttpStatusCode.BadRequest);
        await ListAsync(client, "?cursor=abc", HttpStatusCode.BadRequest);

        var all = await ListAsync(client, "?limit=200&sort=displayName");
        Assert.False(all.TryGetProperty("totalCount", out _));
        Assert.Equal(JsonValueKind.Null, all.GetProperty("nextCursor").ValueKind);
        var named = new[] { "Alice Alpha", "Bob Builder", "Rita Reader", "alice lower", "zoe", "Álvaro", "Ａ wide", "\U0001F600 smile" };
        var names = NamesOf(all);
        Assert.Equal(named, names.Take(named.Length));

        // The three seeded users and the two seeded agents have no name: they come after every named user, by id.
        var unnamed = all.GetProperty("items").EnumerateArray().Skip(named.Length).ToList();
        Assert.All(unnamed, static i => Assert.Equal(JsonValueKind.Null, i.GetProperty("displayName").ValueKind));
        var unnamedIds = unnamed.Select(static i => i.GetProperty("id").GetGuid().ToString("D")).ToList();
        Assert.Equal(unnamedIds.Order(StringComparer.Ordinal), unnamedIds);

        // Walk the same list two at a time: nothing skipped, nothing repeated, the total only when asked.
        var walked = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await ListAsync(client, "?limit=2&includeTotal=true" + (cursor is null ? string.Empty : "&cursor=" + Uri.EscapeDataString(cursor)));
            Assert.Equal(all.GetProperty("items").GetArrayLength(), page.GetProperty("totalCount").GetInt32());
            walked.AddRange(page.GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("id").GetGuid()));
            cursor = page.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);
        Assert.Equal(all.GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("id").GetGuid()), walked);

        // A cursor is bound to its query.
        var first = await ListAsync(client, "?limit=1");
        await ListAsync(client, "?limit=1&q=a&cursor=" + Uri.EscapeDataString(first.GetProperty("nextCursor").GetString()!), HttpStatusCode.BadRequest);
    }

    // Case 7
    [Fact]
    public async Task An_agent_holds_the_permission_only_when_it_was_granted_explicitly()
    {
        var acting = IdentityHost.Nobody;
        Assert.False(await HasAsync(new Caller(PrincipalKind.Agent, Plain, ConformanceFixture.TenantA, acting)));
        Assert.True(await HasAsync(new Caller(PrincipalKind.Agent, Granted, ConformanceFixture.TenantA, acting)));
        Assert.True(await HasAsync(User(acting)));
    }

    // Case 8
    [Fact]
    public async Task A_display_name_that_is_an_address_is_returned_as_no_name_and_is_found_by_no_query()
    {
        await NameEverybodyAsync();
        var client = _host.Client(IdentityHost.Nobody);

        // The name "ann@elsewhere.example" matches no query that would match its text, not even the whole address, and not the part before the @.
        foreach (var q in new[] { "ann@elsewhere.example", "ann@", "elsewhere", "ann", "@" })
        {
            Assert.Empty(NamesOf(await ListAsync(client, "?q=" + Uri.EscapeDataString(q))));
        }

        // Without a query the user is there, with a null name, among the unnamed.
        var page = await ListAsync(client, "?limit=200");
        var user = page.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == Ids[7]);
        Assert.Equal(JsonValueKind.Null, user.GetProperty("displayName").ValueKind);
        Assert.DoesNotContain("elsewhere", page.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_lookup_is_the_same_for_a_module_and_writes_no_name_to_the_log()
    {
        await NameEverybodyAsync();
        await using var scope = _host.Services.CreateAsyncScope();
        using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        var lookup = scope.ServiceProvider.GetRequiredService<IPrincipalLookup>();
        var page = await lookup.SearchAsync("bob", null, 10, CancellationToken.None);
        Assert.Equal(["Bob Builder"], page.Items.Select(static i => i.DisplayName));
        Assert.Equal(1, page.TotalCount);
        Assert.Null(page.NextCursor);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => lookup.SearchAsync(null, null, 201, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => lookup.SearchAsync(null, null, 0, CancellationToken.None));

        // Reading writes no event, and no name is in the error log.
        var before = (await _host.OutboxTypesAsync()).Count;
        _ = await ListAsync(_host.Client(IdentityHost.Nobody), "?q=bob");
        _ = await lookup.SearchAsync("bob", null, 10, CancellationToken.None);
        Assert.Equal(before, (await _host.OutboxTypesAsync()).Count);
        Assert.Empty(_host.Errors);
    }
}

/// <summary>The order, the match and the cursor of the search, without a host: they are the same on every database because they are computed here.</summary>
public sealed class PrincipalSearchTests
{
    private static PersonName Person(string? name, string id) => new(Guid.Parse(id), name);

    private static string Id(int n) => $"00000000-0000-4000-8000-{n:x12}";

    [Fact]
    public void Names_are_ordered_by_code_point_not_by_utf16_unit_and_not_by_case()
    {
        var people = new[] { Person("b", Id(1)), Person("\U0001F600", Id(2)), Person("Ａ", Id(3)), Person("B", Id(4)), Person("a", Id(5)), Person("á", Id(6)) };
        var page = PrincipalSearch.Page(people, null, null, 10);
        Assert.Equal(["B", "a", "b", "á", "Ａ", "\U0001F600"], page.Items.Select(static i => i.DisplayName));
        Assert.True(PrincipalSearch.CodePointOrder.Compare("Ａ", "\U0001F600") < 0);
        Assert.True(string.CompareOrdinal("Ａ", "\U0001F600") > 0);
    }

    [Fact]
    public void Equal_names_are_ordered_by_the_lowercase_id_and_unnamed_users_come_last_by_id()
    {
        var people = new[] { Person(null, Id(9)), Person("x", Id(11)), Person("x", Id(10)), Person("with@sign", Id(8)), Person("", Id(7)) };
        var page = PrincipalSearch.Page(people, null, null, 10);
        Assert.Equal([Id(10), Id(11), Id(7), Id(8), Id(9)], page.Items.Select(static i => i.Id.ToString("D")));
        Assert.All(page.Items.Skip(2), static i => Assert.Null(i.DisplayName));
    }

    [Fact]
    public void A_query_never_matches_an_unnamed_user_or_a_name_with_an_at_sign_and_an_empty_query_is_none()
    {
        var people = new[] { Person("Ann", Id(1)), Person("ann@x.example", Id(2)), Person(null, Id(3)) };
        Assert.Equal(["Ann"], PrincipalSearch.Page(people, "AN", null, 10).Items.Select(static i => i.DisplayName));
        Assert.Empty(PrincipalSearch.Page(people, "@", null, 10).Items);
        Assert.Equal(3, PrincipalSearch.Page(people, string.Empty, null, 10).TotalCount);
    }

    [Fact]
    public void Paging_walks_every_row_once_and_survives_a_row_that_disappeared()
    {
        var people = Enumerable.Range(1, 25).Select(n => Person(n % 7 == 0 ? null : "n" + (n % 5), Id(n))).ToList();
        var everything = PrincipalSearch.Page(people, null, null, 200).Items.Select(static i => i.Id).ToList();
        var walked = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = PrincipalSearch.Page(people, null, cursor, 4);
            walked.AddRange(page.Items.Select(static i => i.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);
        Assert.Equal(everything, walked);

        // The row the cursor points at is gone (disabled): the page still starts after its position.
        var firstPage = PrincipalSearch.Page(people, null, null, 4);
        var gone = firstPage.Items[^1].Id;
        var rest = PrincipalSearch.Page([.. people.Where(p => p.Id != gone)], null, firstPage.NextCursor, 200);
        Assert.Equal(everything.Skip(4), rest.Items.Select(static i => i.Id));
    }

    [Theory]
    [InlineData("")]
    [InlineData("N")]
    [InlineData("Nnot-a-guid|x")]
    [InlineData("U00000000-0000-4000-8000-000000000001x")]
    [InlineData("N00000000-0000-4000-8000-000000000001|a@b")]
    [InlineData("N00000000-0000-4000-8000-000000000001x")]
    [InlineData("N00000000-0000-4000-8000-00000000000A|x")]
    public void A_cursor_that_was_not_issued_here_is_a_validation_error(string cursor)
        => Assert.Throws<Eolent.Kernel.Errors.EolentValidationException>(() => PrincipalSearch.Page([Person("a", Id(1))], null, cursor, 10));
}
