using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Identity.Domain;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Eolent.Identity.Tests;

/// <summary>A clock that runs with the real one and can be moved ahead: the tokens of the test issuer stay valid while the module's time passes Until.</summary>
internal sealed class OffsetClock : TimeProvider
{
    public TimeSpan Offset { get; set; }

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
}

/// <summary>The former-issuer rule of the sign-in (hub ADR 0037, plan change-of-issuer section 3 and 12). The test issuer is the NEW issuer; the users are bound to <see cref="Former"/>.</summary>
public sealed class FormerIssuerTests : IDisposable
{
    internal const string Former = "https://old.example";
    private const string Boss = "boss@alpha.example";

    private readonly IdentityHost _host;
    private readonly OffsetClock _clock = new();
    private readonly List<string> _warnings = [];

    public FormerIssuerTests()
        : this(null)
    {
    }

    private FormerIssuerTests(Action<IDictionary<string, string?>>? more, (InMemoryDatabaseRoot Root, string Name)? store = null, bool autoProvision = false, Action<IServiceCollection>? services = null, bool singleTenant = false)
        => _host = new IdentityHost(
            settings =>
            {
                // The test issuer is the provider people move to: no pass-through issuer, so every token is mapped.
                settings.Remove("Identity:Issuers:0:Issuer");
                settings["Identity:PrincipalCacheDuration"] = "00:00:00";
                settings["Identity:AutoProvision"] = autoProvision ? "true" : "false";
                settings["Identity:FormerIssuer:Issuer"] = Former;
                settings["Identity:FormerIssuer:Until"] = DateTimeOffset.UtcNow.AddDays(30).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
                settings["Identity:FormerIssuer:Administrators:0"] = " Boss@Alpha.Example ";
                more?.Invoke(settings);
            },
            services: extra =>
            {
                services?.Invoke(extra);
                extra.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
                extra.AddLogging(b => b.AddProvider(new Warnings(_warnings)));
            },
            singleTenant: singleTenant,
            store: store);

    public void Dispose() => _host.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private sealed class Warnings(List<string> sink) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Sink(sink);

        public void Dispose()
        {
        }

        private sealed class Sink(List<string> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => sink.Add(formatter(state, exception));
        }
    }

    private static Dictionary<string, object> Token(string subject, string? email, bool verified = true, Guid? tenant = null, object? groups = null, long? iat = null)
    {
        var claims = new Dictionary<string, object> { ["sub"] = subject, ["tenant_id"] = (tenant ?? ConformanceFixture.TenantA).ToString() };
        if (email is not null)
        {
            claims["email"] = email;
            claims["email_verified"] = verified ? "true" : "false";
        }

        if (groups is not null)
        {
            claims["groups"] = groups;
            claims["iat"] = iat ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }

        return claims;
    }

    private async Task<HttpStatusCode> AccessAsync(Dictionary<string, object> claims)
    {
        var status = (await _host.ClientWith(claims, TimeSpan.FromSeconds(50)).GetAsync("/api/v1/me/access")).StatusCode;
        Assert.True(status != HttpStatusCode.InternalServerError, string.Join("\n", _host.Errors));
        return status;
    }

    // A user of the tenant bound to the issuer, with optional roles: the administrator role, a role of its own, or the administrator role held only from groups.
    private async Task<Guid> BoundAsync(string email, string subject, string? issuer = Former, PrincipalStatus status = PrincipalStatus.Active, bool administrator = false, bool fromGroupsOnly = false, Guid? tenant = null, string? roleName = null)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        using var established = AmbientTenantContext.Use(tenant ?? ConformanceFixture.TenantA);
        var store = scope.ServiceProvider.GetRequiredService<IIdentityStore>();
        var service = scope.ServiceProvider.GetRequiredService<IdentityService>();
        var now = DateTimeOffset.UtcNow;
        var principal = new Principal { Id = Guid.CreateVersion7(), Issuer = issuer, Subject = subject, Email = email, DisplayName = "Kept " + email, Status = status, Source = PrincipalSources.Invited, CreatedAt = now, UpdatedAt = now };
        store.AddPrincipal(principal);
        Role? role = null;
        if (administrator)
        {
            role = await service.EnsureAdministratorRoleAsync(CancellationToken.None);
        }
        else if (roleName is not null)
        {
            role = (await store.FindRoleByNameAsync(roleName.ToLowerInvariant(), CancellationToken.None)) ?? new Role { Id = Guid.CreateVersion7(), Name = roleName, NormalizedName = roleName.ToLowerInvariant(), CreatedAt = now, UpdatedAt = now };
            if (await store.GetRoleAsync(role.Id, CancellationToken.None) is null)
            {
                store.AddRole(role);
            }
        }

        if (role is not null)
        {
            store.AddAssignment(new RoleAssignment { Id = Guid.CreateVersion7(), PrincipalId = principal.Id, RoleId = role.Id, CreatedAt = now, FromGroups = fromGroupsOnly, GroupsOnly = fromGroupsOnly });
        }

        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        return principal.Id;
    }

    private async Task<(Principal User, IReadOnlyList<Guid> Roles)> LoadAsync(Guid id, Guid? tenant = null)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        using var established = AmbientTenantContext.Use(tenant ?? ConformanceFixture.TenantA);
        var store = scope.ServiceProvider.GetRequiredService<IIdentityStore>();
        var user = (await store.GetPrincipalAsync(id, CancellationToken.None))!;
        return (user, [.. (await store.GetAssignmentsOfPrincipalAsync(id, CancellationToken.None)).Select(static a => a.RoleId)]);
    }

    private async Task<Principal> FindAsync(string email)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        using var established = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        return (await scope.ServiceProvider.GetRequiredService<IIdentityStore>().FindPrincipalByEmailAsync(email, CancellationToken.None))!;
    }

    private async Task AssertUntouchedAsync(Guid id, string issuer, string subject, int moves = 0)
    {
        var (user, _) = await LoadAsync(id);
        Assert.Equal((issuer, subject), (user.Issuer, user.Subject));
        Assert.Equal(moves, (await _host.OutboxTypesAsync()).Count(static t => t == "identity.user.moved"));
    }

    [Fact]
    public async Task The_same_person_at_the_new_issuer_with_a_verified_address_keeps_id_status_roles_and_name_and_is_audited_once()
    {
        var boss = await BoundAsync(Boss, "old-1", administrator: true);
        var clerk = await BoundAsync("clerk@alpha.example", "old-2", roleName: "Clerk");
        var before = await LoadAsync(clerk);

        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("new-2", "clerk@alpha.example")));
        var (user, roles) = await LoadAsync(clerk);
        Assert.Equal((clerk, PrincipalStatus.Active, TestTokenIssuer.Issuer, "new-2", "Kept clerk@alpha.example"), (user.Id, user.Status, user.Issuer, user.Subject, user.DisplayName));
        Assert.Equal(before.Roles, roles);
        Assert.Single(await _host.OutboxTypesAsync(), static t => t == "identity.user.moved");

        // Signing in again is the same person and moves nothing again.
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("new-2", "clerk@alpha.example")));
        Assert.Single(await _host.OutboxTypesAsync(), static t => t == "identity.user.moved");

        // The listed administrator moves and reads the audit entry: one explicit entry names the old and the new binding and the address (the entry of the row's own change keeps the address redacted).
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("new-1", Boss)));
        Assert.Equal(boss, (await LoadAsync(boss)).User.Id);
        var entries = await MoveEntriesAsync(Token("new-1", Boss), clerk);
        Assert.True(entries.Count == 1, string.Join("\n", entries));
        var entry = entries[0];
        var changes = entry.GetProperty("changes").EnumerateArray().ToDictionary(static c => c.GetProperty("path").GetString()!);
        Assert.Equal((Former, TestTokenIssuer.Issuer), (changes["/issuer"].GetProperty("old").GetString(), changes["/issuer"].GetProperty("new").GetString()));
        Assert.Equal(("old-2", "new-2"), (changes["/subject"].GetProperty("old").GetString(), changes["/subject"].GetProperty("new").GetString()));
        Assert.Equal("clerk@alpha.example", changes["/email"].GetProperty("new").GetString());
    }

    private async Task<List<JsonElement>> MoveEntriesAsync(Dictionary<string, object> admin, Guid user)
    {
        var dispatcher = new Eolent.Kernel.Outbox.OutboxDispatcher(_host.Services.GetRequiredService<IServiceScopeFactory>(), new Eolent.Kernel.Outbox.OutboxOptions(), TimeProvider.System, _host.Services.GetRequiredService<ILogger<Eolent.Kernel.Outbox.OutboxDispatcher>>());
        await dispatcher.DispatchDueAsync(default);
        var log = await IdentityHost.ReadAsync(await _host.ClientWith(admin, TimeSpan.FromSeconds(50)).GetAsync($"/api/v1/audit-logs?filter[resource.type]=Identity.Principal&limit=100"));
        return [.. log.GetProperty("items").EnumerateArray().Where(e => e.GetProperty("resource").GetProperty("id").GetString() == user.ToString() && e.TryGetProperty("changes", out var c) && c.EnumerateArray().Any(static x => x.GetProperty("path").GetString() == "/email" && x.TryGetProperty("new", out _)))];
    }

    [Fact]
    public async Task An_address_that_the_provider_did_not_verify_or_did_not_send_moves_nobody()
    {
        var id = await BoundAsync("a@alpha.example", "old-3");
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(Token("new-3", "a@alpha.example", verified: false)));
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(Token("new-3", null)));
        await AssertUntouchedAsync(id, Former, "old-3");
    }

    [Fact]
    public async Task An_address_that_is_not_the_users_moves_nobody()
    {
        var id = await BoundAsync("a@alpha.example", "old-4");
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(Token("new-4", "other@alpha.example")));
        await AssertUntouchedAsync(id, Former, "old-4");
    }

    [Fact]
    public async Task A_user_bound_to_a_third_issuer_or_to_no_issuer_is_not_moved()
    {
        var third = await BoundAsync("third@alpha.example", "old-5", issuer: "https://third.example");
        var trailing = await BoundAsync("slash@alpha.example", "old-6", issuer: Former + "/");
        var invited = await BoundAsync("invited@alpha.example", "ignored", issuer: null, status: PrincipalStatus.Invited);
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(Token("new-5", "third@alpha.example")));

        // The former issuer differs from the user's only by a trailing slash: another string, so no move.
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(Token("new-6", "slash@alpha.example")));
        await AssertUntouchedAsync(third, "https://third.example", "old-5");
        await AssertUntouchedAsync(trailing, Former + "/", "old-6");
        Assert.Equal(PrincipalStatus.Invited, (await LoadAsync(invited)).User.Status);
    }

    [Fact]
    public async Task A_token_one_second_after_Until_and_an_unlisted_administrator_and_a_disabled_user_are_refused_and_nothing_is_written()
    {
        var unlisted = await BoundAsync("other-admin@alpha.example", "old-7", administrator: true);
        var off = await BoundAsync("off@alpha.example", "old-8", status: PrincipalStatus.Disabled);
        var late = await BoundAsync("late@alpha.example", "old-9");
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(Token("new-7", "other-admin@alpha.example")));
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(Token("new-8", "off@alpha.example")));
        await AssertUntouchedAsync(unlisted, Former, "old-7");
        await AssertUntouchedAsync(off, Former, "old-8");
        Assert.Equal(PrincipalStatus.Disabled, (await LoadAsync(off)).User.Status);

        // Until is 30 days ahead of the real time: one second before it the rule is on, one second after it is off.
        _clock.Offset = TimeSpan.FromDays(30) - TimeSpan.FromSeconds(5);
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("new-9", "late@alpha.example")));
        var second = await BoundAsync("second@alpha.example", "old-10");
        _clock.Offset = TimeSpan.FromDays(30) + TimeSpan.FromSeconds(1);
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(Token("new-10", "second@alpha.example")));
        await AssertUntouchedAsync(second, Former, "old-10", moves: 1);
        Assert.Equal(TestTokenIssuer.Issuer, (await LoadAsync(late)).User.Issuer);
    }

    [Fact]
    public async Task The_address_in_other_letter_case_or_with_spaces_moves()
    {
        var id = await BoundAsync("anna@alpha.example", "old-11");
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("new-11", "  ANNA@Alpha.Example ")));
        Assert.Equal((TestTokenIssuer.Issuer, "new-11"), ((await LoadAsync(id)).User.Issuer, (await LoadAsync(id)).User.Subject));
    }

    [Fact]
    public async Task A_disabled_user_who_is_enabled_before_Until_moves_and_after_Until_is_refused()
    {
        var early = await BoundAsync("early@alpha.example", "old-12", status: PrincipalStatus.Disabled);
        var late = await BoundAsync("later@alpha.example", "old-13", status: PrincipalStatus.Disabled);
        await EnableAsync(early);
        await EnableAsync(late);
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("new-12", "early@alpha.example")));
        _clock.Offset = TimeSpan.FromDays(31);
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(Token("new-13", "later@alpha.example")));
        Assert.Equal((PrincipalStatus.Active, Former), ((await LoadAsync(late)).User.Status, (await LoadAsync(late)).User.Issuer));
    }

    private async Task EnableAsync(Guid id)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        using var established = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        var service = scope.ServiceProvider.GetRequiredService<IdentityService>();
        await service.EnableAsync(await service.GetUserAsync(id, CancellationToken.None), CancellationToken.None);
    }

    [Fact]
    public async Task A_user_already_bound_to_the_token_pair_is_that_user_and_no_other_is_moved()
    {
        var bound = await BoundAsync("one@alpha.example", "new-14", issuer: TestTokenIssuer.Issuer);
        var waiting = await BoundAsync("two@alpha.example", "old-14");

        // The pair is known, so the address in the token is not looked at: the first rule decides.
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("new-14", "two@alpha.example")));
        await AssertUntouchedAsync(waiting, Former, "old-14");
        Assert.Equal("new-14", (await LoadAsync(bound)).User.Subject);
    }

    [Fact]
    public async Task The_same_address_in_two_tenants_moves_only_the_user_of_the_tokens_tenant()
    {
        var inA = await BoundAsync("shared@alpha.example", "old-15");
        var inB = await BoundAsync("shared@alpha.example", "old-15", tenant: ConformanceFixture.TenantB);
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("new-15", "shared@alpha.example")));
        Assert.Equal(TestTokenIssuer.Issuer, (await LoadAsync(inA)).User.Issuer);
        Assert.Equal((Former, "old-15"), ((await LoadAsync(inB, ConformanceFixture.TenantB)).User.Issuer, (await LoadAsync(inB, ConformanceFixture.TenantB)).User.Subject));
    }

    [Fact]
    public async Task An_invitation_and_auto_provisioning_work_as_before_while_the_rule_is_on()
    {
        using var open = new FormerIssuerTests(null, autoProvision: true);
        await using (var scope = open._host.Services.CreateAsyncScope())
        {
            using var established = AmbientTenantContext.Use(ConformanceFixture.TenantA);
            await scope.ServiceProvider.GetRequiredService<IdentityService>().InviteAdministratorAsync("invited@alpha.example", CancellationToken.None);
        }

        Assert.Equal(HttpStatusCode.OK, await open.AccessAsync(Token("new-16", "invited@alpha.example")));
        Assert.Equal(HttpStatusCode.OK, await open.AccessAsync(Token("new-17", "newcomer@alpha.example")));
        Assert.DoesNotContain("identity.user.moved", await open._host.OutboxTypesAsync());
        Assert.Contains("identity.user.activated", await open._host.OutboxTypesAsync());
    }

    [Fact]
    public async Task An_administrator_only_through_a_group_who_is_not_listed_is_refused_and_keeps_the_role_and_a_listed_one_moves_and_loses_it()
    {
        using var grouped = new FormerIssuerTests(settings => settings["Identity:GroupRoles:TenantRoles:admins"] = "@administrator");
        var unlisted = await grouped.BoundAsync("g1@alpha.example", "old-18", administrator: true, fromGroupsOnly: true);
        var listed = await grouped.BoundAsync(Boss, "old-19", administrator: true, fromGroupsOnly: true);

        // The groups of the token no longer give the role: not listed, refused, nothing reconciled.
        var none = Array.Empty<string>();
        Assert.Equal(HttpStatusCode.Unauthorized, await grouped.AccessAsync(Token("new-18", "g1@alpha.example", groups: none)));
        Assert.Single((await grouped.LoadAsync(unlisted)).Roles);

        // Listed: moved, then the role is taken away by the groups of the same token.
        Assert.Equal(HttpStatusCode.OK, await grouped.AccessAsync(Token("new-19", Boss, groups: none)));
        var (user, roles) = await grouped.LoadAsync(listed);
        Assert.Equal(TestTokenIssuer.Issuer, user.Issuer);
        Assert.Empty(roles);
    }

    [Fact]
    public async Task Going_back_moves_a_moved_user_back_and_lets_an_unmoved_one_in_as_before()
    {
        // The test issuer is the OLD issuer again and the new one is named the former.
        using var back = new FormerIssuerTests(settings => settings["Identity:FormerIssuer:Issuer"] = "https://new.example");
        var unmoved = await back.BoundAsync("stay@alpha.example", "s-1", issuer: TestTokenIssuer.Issuer);
        var moved = await back.BoundAsync("gone@alpha.example", "n-1", issuer: "https://new.example");
        Assert.Equal(HttpStatusCode.OK, await back.AccessAsync(Token("s-1", "stay@alpha.example")));
        Assert.Equal(HttpStatusCode.OK, await back.AccessAsync(Token("s-2", "gone@alpha.example")));
        Assert.Equal((TestTokenIssuer.Issuer, "s-2"), ((await back.LoadAsync(moved)).User.Issuer, (await back.LoadAsync(moved)).User.Subject));
        Assert.Equal("s-1", (await back.LoadAsync(unmoved)).User.Subject);
    }

    [Fact]
    public async Task Listing_an_administrator_and_restarting_lets_that_administrator_in()
    {
        var root = new InMemoryDatabaseRoot();
        var name = Guid.NewGuid().ToString();
        using (var first = new FormerIssuerTests(settings => settings.Remove("Identity:FormerIssuer:Administrators:0"), (root, name)))
        {
            Assert.Contains(first._warnings, static w => w.Contains("lists no address", StringComparison.Ordinal));
            var id = await first.BoundAsync("chief@alpha.example", "old-20", administrator: true);
            Assert.Equal(HttpStatusCode.Unauthorized, await first.AccessAsync(Token("new-20", "chief@alpha.example")));
            Assert.Equal(Former, (await first.LoadAsync(id)).User.Issuer);
        }

        using var second = new FormerIssuerTests(settings => settings["Identity:FormerIssuer:Administrators:0"] = "chief@alpha.example", (root, name));
        Assert.Equal(HttpStatusCode.OK, await second.AccessAsync(Token("new-20", "chief@alpha.example")));
    }

    [Fact]
    public async Task A_move_that_loses_to_another_request_of_the_same_person_is_repeated_and_answers_as_that_person()
    {
        using var racing = new FormerIssuerTests(null, services: services =>
            {
                services.AddSingleton<ConflictCounter>();
                services.AddScoped<SignInResolver, ConflictingResolver>();
            });
        var id = await racing.BoundAsync("race@alpha.example", "old-21");
        Assert.Equal(HttpStatusCode.OK, await racing.AccessAsync(Token("new-21", "race@alpha.example")));
        Assert.True(racing._host.Services.GetRequiredService<ConflictCounter>().Calls >= 2, "the first resolution of this host's request lost and was repeated");
        Assert.Equal("new-21", (await racing.LoadAsync(id)).User.Subject);
    }

    // Counts the resolutions of one host (never shared between hosts, so another test cannot satisfy the assertion).
    private sealed class ConflictCounter
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public int Next() => Interlocked.Increment(ref _calls);
    }

    private sealed class ConflictingResolver(IIdentityStore store, IUnitOfWork unit, Eolent.Kernel.Identifiers.IIdGenerator ids, TimeProvider time, Eolent.Kernel.Outbox.IOutbox outbox, IdentityOptions options, AutoProvisionLimiter limiter, ITenantContext tenant, Eolent.Kernel.Audit.IAuditTrail audit, ConflictCounter counter)
        : SignInResolver(store, unit, ids, time, outbox, options, limiter, tenant, audit)
    {
        public override Task<SignInResult> ResolveAsync(SignIn signIn, CancellationToken cancellationToken)
            => counter.Next() == 1 ? throw new Eolent.Kernel.Errors.ConcurrencyConflictException("lost", new InvalidOperationException()) : base.ResolveAsync(signIn, cancellationToken);
    }

    // ----- the reset of one person's sign-in (plan section 4)

    // The listed administrator moves and signs in with the new issuer's token: the caller of the API calls below.
    private static Dictionary<string, object> BossToken => Token("new-boss", Boss);

    private async Task<Guid> BossAsync()
    {
        var boss = await BoundAsync(Boss, "old-boss", administrator: true);
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(BossToken));
        return boss;
    }

    private HttpClient As(Dictionary<string, object> claims) => _host.ClientWith(claims, TimeSpan.FromSeconds(50));

    private async Task<HttpResponseMessage> ResetAsync(Dictionary<string, object> caller, Guid user, object? body = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/users/{user}/actions/reset-sign-in");
        if (body is not null)
        {
            request.Content = IdentityHost.Json(body);
        }

        return await As(caller).SendAsync(request);
    }

    private async Task<string> RoleWithAsync(Dictionary<string, object> admin, string name, params string[] permissions)
    {
        var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/roles") { Content = IdentityHost.Json(new { name }) };
        create.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var role = (await IdentityHost.ReadAsync(await As(admin).SendAsync(create))).GetProperty("id").GetString()!;
        if (permissions.Length > 0)
        {
            Assert.Equal(HttpStatusCode.OK, (await As(admin).PostAsync($"/api/v1/roles/{role}/grants", IdentityHost.Json(new { permissions }))).StatusCode);
        }

        return role;
    }

    private async Task GiveAsync(Dictionary<string, object> admin, Guid user, string role)
        => Assert.Equal(HttpStatusCode.OK, (await As(admin).PutAsync($"/api/v1/users/{user}/roles/{role}", null)).StatusCode);

    private static async Task<string?> CodeAsync(HttpResponseMessage response)
    {
        var body = await IdentityHost.ReadAsync(response);
        return body.TryGetProperty("type", out var type) ? type.GetString()?.Replace("urn:eolent:error:", string.Empty, StringComparison.Ordinal) : "no type: " + body.GetRawText();
    }

    [Fact]
    public async Task A_reset_without_an_address_invites_the_user_again_with_the_same_id_and_roles_and_the_old_token_gets_in_only_through_its_verified_address()
    {
        await BossAsync();
        var clerk = await BoundAsync("clerk@alpha.example", "old-2", roleName: "Clerk");
        var before = await LoadAsync(clerk);

        var response = await ResetAsync(BossToken, clerk);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var shown = await IdentityHost.ReadAsync(response);
        Assert.Equal(("invited", clerk.ToString()), (shown.GetProperty("status").GetString(), shown.GetProperty("id").GetString()));
        var (user, roles) = await LoadAsync(clerk);
        Assert.Equal((null, null, PrincipalStatus.Invited, "clerk@alpha.example"), (user.Issuer, user.Subject, user.Status, user.Email));
        Assert.Equal(before.Roles, roles);
        Assert.Equal(1, (await _host.OutboxTypesAsync()).Count(static t => t == "identity.user.sign-in-reset"));

        // A token with another address is refused; the person with the verified address the reset left accepts the invitation as anybody does, with the old roles.
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(Token("new-9", "elsewhere@alpha.example")));
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("new-2", "clerk@alpha.example")));
        var accepted = await LoadAsync(clerk);
        Assert.Equal((PrincipalStatus.Active, "new-2", TestTokenIssuer.Issuer), (accepted.User.Status, accepted.User.Subject, accepted.User.Issuer));
        Assert.Equal(before.Roles, accepted.Roles);
    }

    [Fact]
    public async Task A_reset_with_a_new_address_by_a_tenant_administrator_hands_the_person_to_that_address_and_is_audited_with_both_addresses()
    {
        await BossAsync();
        var clerk = await BoundAsync("clerk@alpha.example", "old-2", roleName: "Clerk");

        var response = await ResetAsync(BossToken, clerk, new { email = "  New.Clerk@Alpha.Example " });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("new.clerk@alpha.example", (await IdentityHost.ReadAsync(response)).GetProperty("email").GetString());

        // The token the person had before no longer gets in: its address is not theirs now.
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(Token("new-2", "clerk@alpha.example")));
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("new-3", "new.clerk@alpha.example")));
        Assert.Equal((clerk, PrincipalStatus.Active), ((await LoadAsync(clerk)).User.Id, (await LoadAsync(clerk)).User.Status));

        var dispatcher = new Eolent.Kernel.Outbox.OutboxDispatcher(_host.Services.GetRequiredService<IServiceScopeFactory>(), new Eolent.Kernel.Outbox.OutboxOptions(), TimeProvider.System, _host.Services.GetRequiredService<ILogger<Eolent.Kernel.Outbox.OutboxDispatcher>>());
        await dispatcher.DispatchDueAsync(default);
        var log = await IdentityHost.ReadAsync(await As(BossToken).GetAsync("/api/v1/audit-logs?filter[resource.type]=Identity.Principal&limit=100"));
        var entry = Assert.Single(
            log.GetProperty("items").EnumerateArray(),
            e => e.GetProperty("resource").GetProperty("id").GetString() == clerk.ToString()
                && e.TryGetProperty("changes", out var c) && c.EnumerateArray().Any(static x => x.GetProperty("path").GetString() == "/email" && x.TryGetProperty("old", out _)));
        var changes = entry.GetProperty("changes").EnumerateArray().ToDictionary(static c => c.GetProperty("path").GetString()!);
        Assert.Equal(("clerk@alpha.example", "new.clerk@alpha.example"), (changes["/email"].GetProperty("old").GetString(), changes["/email"].GetProperty("new").GetString()));
        Assert.Equal((Former, "old-2"), (changes["/issuer"].GetProperty("old").GetString(), changes["/subject"].GetProperty("old").GetString()));
    }

    [Fact]
    public async Task A_caller_without_the_new_address_permission_cannot_give_a_new_address_and_one_without_a_permission_of_the_users_roles_cannot_reset()
    {
        var boss = await BossAsync();
        var plain = await BoundAsync("plain@alpha.example", "old-30");
        var clerk = await BoundAsync("clerk@alpha.example", "old-31", roleName: "Clerk");
        var clerkRole = await RoleWithAsync(BossToken, "Disabler", "Identity.Users.Disable");
        await GiveAsync(BossToken, clerk, clerkRole);
        var helperRole = await RoleWithAsync(BossToken, "Resetter", "Identity.Users.ResetSignIn", "Identity.Users.Read");
        var helper = await BoundAsync("helper@alpha.example", "new-helper", issuer: TestTokenIssuer.Issuer);
        await GiveAsync(BossToken, helper, helperRole);
        var helperToken = Token("new-helper", "helper@alpha.example");

        // The resetter holds the permission, so a user with no roles can be reset, but not given a new address.
        var withAddress = await ResetAsync(helperToken, plain, new { email = "taken-over@alpha.example" });
        await AssertNewAddressRefusedAsync(withAddress);
        Assert.Equal(Former, (await LoadAsync(plain)).User.Issuer);
        Assert.Equal(HttpStatusCode.OK, (await ResetAsync(helperToken, plain)).StatusCode);

        // The clerk's role gives Identity.Users.Disable, which the resetter does not hold.
        var notHeld = await ResetAsync(helperToken, clerk);
        Assert.Equal((HttpStatusCode.Forbidden, "Eolent.PermissionNotHeld"), (notHeld.StatusCode, await CodeAsync(notHeld)));
        Assert.Contains("Identity.Users.Disable", await notHeld.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(Former, (await LoadAsync(clerk)).User.Issuer);

        // A caller without the permission of the operation at all: 403 as for any operation.
        var nobody = await BoundAsync("nobody@alpha.example", "new-nobody", issuer: TestTokenIssuer.Issuer);
        Assert.Equal(HttpStatusCode.Forbidden, (await ResetAsync(Token("new-nobody", "nobody@alpha.example"), clerk)).StatusCode);
        _ = (boss, nobody);
    }

    [Fact]
    public async Task A_reset_of_oneself_the_last_active_administrator_a_disabled_user_and_a_taken_address_are_refused_with_409()
    {
        var boss = await BossAsync();

        // The seeded administrator is an active one too: only the listed one is left.
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            using var established = AmbientTenantContext.Use(ConformanceFixture.TenantA);
            await scope.ServiceProvider.GetRequiredService<IdentityService>().DisableAsync(IdentityHost.Admin, CancellationToken.None);
        }

        var plain = await BoundAsync("plain@alpha.example", "old-32");
        var off = await BoundAsync("off@alpha.example", "old-33", status: PrincipalStatus.Disabled);
        await BoundAsync("holder@alpha.example", "old-34");

        var self = await ResetAsync(BossToken, boss);
        Assert.Equal((HttpStatusCode.Conflict, "Identity.Users.ResetSelf"), (self.StatusCode, await CodeAsync(self)));
        var disabled = await ResetAsync(BossToken, off);
        Assert.Equal((HttpStatusCode.Conflict, "Identity.Users.ResetDisabled"), (disabled.StatusCode, await CodeAsync(disabled)));
        var taken = await ResetAsync(BossToken, plain, new { email = "HOLDER@alpha.example" });
        Assert.Equal((HttpStatusCode.Conflict, "Identity.Users.EmailTaken"), (taken.StatusCode, await CodeAsync(taken)));
        Assert.Equal(HttpStatusCode.BadRequest, (await ResetAsync(BossToken, plain, new { email = "not an address" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ResetAsync(BossToken, Guid.NewGuid())).StatusCode);

        // A deputy who holds everything the administrator role gives may reset the only active administrator: refused, the tenant would be left with none.
        var permissions = (await IdentityHost.ReadAsync(await As(BossToken).GetAsync("/api/v1/permissions"))).GetProperty("items").EnumerateArray().Select(static p => p.GetProperty("name").GetString()!).ToArray();
        var everything = await RoleWithAsync(BossToken, "Everything", permissions);
        var deputy = await BoundAsync("deputy@alpha.example", "new-deputy", issuer: TestTokenIssuer.Issuer);
        await GiveAsync(BossToken, deputy, everything);
        var last = await ResetAsync(Token("new-deputy", "deputy@alpha.example"), boss);
        Assert.Equal((HttpStatusCode.Conflict, "Identity.Roles.LastAdministrator"), (last.StatusCode, await CodeAsync(last)));
        Assert.Equal(TestTokenIssuer.Issuer, (await LoadAsync(boss)).User.Issuer);
        Assert.Equal(Former, (await LoadAsync(plain)).User.Issuer);
    }

    private const string NewAddress = "Identity.Users.ResetSignIn.NewAddress";

    // 403 Eolent.PermissionNotHeld with one item at /email that names the new-address permission.
    private static async Task AssertNewAddressRefusedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await IdentityHost.ReadAsync(response);
        Assert.Equal("urn:eolent:error:Eolent.PermissionNotHeld", body.GetProperty("type").GetString());
        var item = Assert.Single(body.GetProperty("errors").EnumerateArray());
        Assert.Equal(("Eolent.PermissionNotHeld", "/email"), (item.GetProperty("code").GetString(), item.GetProperty("pointer").GetString()));
        Assert.Contains(NewAddress, item.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    // Plan reset-new-address-permission, conformance case 1: the administrator role holds the permission with no stored grant, also for an administrator that existed before an upgrade added it.
    [Fact]
    public async Task The_administrator_gives_a_new_address_with_no_stored_grant_of_the_new_permission()
    {
        await BossAsync();
        var clerk = await BoundAsync("clerk@alpha.example", "old-2", roleName: "Clerk");
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            using var established = AmbientTenantContext.Use(ConformanceFixture.TenantA);
            var store = scope.ServiceProvider.GetRequiredService<IIdentityStore>();
            var admin = await store.GetAdministratorRoleAsync(CancellationToken.None);
            Assert.NotNull(admin);
            Assert.DoesNotContain(NewAddress, (await store.GetGrantsOfRolesAsync([admin.Id], CancellationToken.None)).Select(static g => g.Permission));
        }

        var access = await IdentityHost.ReadAsync(await As(BossToken).GetAsync("/api/v1/me/access"));
        Assert.Contains(NewAddress, access.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await ResetAsync(BossToken, clerk, new { email = "moved@alpha.example" })).StatusCode);
    }

    // Case 3: a role that was given the permission passes. (Case 2, a role with only ResetSignIn, is in the test before the one for the 409 codes.)
    [Fact]
    public async Task A_role_given_the_new_address_permission_by_a_caller_who_holds_it_passes_and_one_who_does_not_hold_it_cannot_give_it()
    {
        await BossAsync();
        var plain = await BoundAsync("plain@alpha.example", "old-50");
        var role = await RoleWithAsync(BossToken, "Help desk", "Identity.Users.ResetSignIn", NewAddress);
        var helper = await BoundAsync("helper@alpha.example", "new-helper", issuer: TestTokenIssuer.Issuer);
        await GiveAsync(BossToken, helper, role);
        var helperToken = Token("new-helper", "helper@alpha.example");
        Assert.Equal(HttpStatusCode.OK, (await ResetAsync(helperToken, plain, new { email = "moved@alpha.example" })).StatusCode);

        // A role manager who lacks the permission cannot hand it on (ADR 0011).
        var managerRole = await RoleWithAsync(BossToken, "Role manager", "Identity.Roles.Create", "Identity.Roles.Grant");
        var manager = await BoundAsync("manager@alpha.example", "new-manager", issuer: TestTokenIssuer.Issuer);
        await GiveAsync(BossToken, manager, managerRole);
        var target = await RoleWithAsync(BossToken, "Another", "Identity.Users.ResetSignIn");
        var refused = await As(Token("new-manager", "manager@alpha.example")).SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/api/v1/roles/{target}/grants") { Content = IdentityHost.Json(new { permissions = new[] { NewAddress } }) });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains(NewAddress, await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    // Case 4: an agent acting for the administrator passes only when it was granted the permission explicitly.
    [Fact]
    public async Task An_agent_acting_for_the_administrator_gives_a_new_address_only_when_it_was_granted_the_permission()
    {
        var boss = await BossAsync();
        var plain = await BoundAsync("plain@alpha.example", "old-60");
        var neither = await AgentAsync(boss);
        var operationOnly = await AgentAsync(boss, "Identity.Users.ResetSignIn");
        var both = await AgentAsync(boss, "Identity.Users.ResetSignIn", NewAddress);

        await using var scope = _host.Services.CreateAsyncScope();
        using var established = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        var checker = scope.ServiceProvider.GetRequiredService<Eolent.Kernel.Authorization.IPermissionChecker>();
        var service = scope.ServiceProvider.GetRequiredService<IdentityService>();

        // Granted neither: the operation permission is not held, so the endpoint answers 403 Eolent.Forbidden whatever the body holds.
        var held = await checker.GetEffectivePermissionsAsync(neither, CancellationToken.None);
        Assert.DoesNotContain("Identity.Users.ResetSignIn", held);
        Assert.DoesNotContain(NewAddress, held);

        // Granted the operation only: the reset without an address passes the operation check, and one with an address is refused at /email.
        Assert.Contains("Identity.Users.ResetSignIn", await checker.GetEffectivePermissionsAsync(operationOnly, CancellationToken.None));
        using (Eolent.Kernel.Authorization.AmbientCaller.Use(operationOnly))
        {
            var refused = await Assert.ThrowsAsync<Eolent.Kernel.Errors.EolentPermissionNotHeldException>(() => service.ResetSignInAsync(plain, "moved@alpha.example", CancellationToken.None));
            var item = Assert.Single(refused.Items);
            Assert.Equal(("/email", NewAddress), (item.BodyPath, item.Arguments!["permission"]));
            Assert.Equal(Former, (await LoadAsync(plain)).User.Issuer);
        }

        using (Eolent.Kernel.Authorization.AmbientCaller.Use(both))
        {
            var reset = await service.ResetSignInAsync(plain, "moved@alpha.example", CancellationToken.None);
            Assert.Equal("moved@alpha.example", reset.Email);
        }
    }

    private async Task<Eolent.Kernel.Authorization.Caller> AgentAsync(Guid user, params string[] permissions)
    {
        var agent = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        await using var scope = _host.Services.CreateAsyncScope();
        using var established = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        var store = scope.ServiceProvider.GetRequiredService<IIdentityStore>();
        store.AddPrincipal(new Principal { Id = agent, Kind = "agent", Email = $"agent-{agent:N}@alpha.example", Status = PrincipalStatus.Active, CreatedAt = now, UpdatedAt = now });
        if (permissions.Length > 0)
        {
            var role = new Role { Id = Guid.CreateVersion7(), Name = "Agent " + agent, NormalizedName = "agent " + agent, CreatedAt = now, UpdatedAt = now };
            store.AddRole(role);
            foreach (var permission in permissions)
            {
                store.AddGrant(new RoleGrant { Id = Guid.CreateVersion7(), RoleId = role.Id, Permission = permission, CreatedAt = now });
            }

            store.AddAssignment(new RoleAssignment { Id = Guid.CreateVersion7(), PrincipalId = agent, RoleId = role.Id, CreatedAt = now });
        }

        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        return new Eolent.Kernel.Authorization.Caller(Eolent.Kernel.Authorization.PrincipalKind.Agent, agent, ConformanceFixture.TenantA, user);
    }

    // Case 5: without the operation permission the answer is 403 Eolent.Forbidden whatever the body holds.
    [Fact]
    public async Task A_caller_without_the_operation_permission_is_forbidden_whatever_the_body_holds_even_with_the_new_permission()
    {
        await BossAsync();
        var plain = await BoundAsync("plain@alpha.example", "old-70");
        var role = await RoleWithAsync(BossToken, "Only new address", NewAddress);
        var caller = await BoundAsync("caller@alpha.example", "new-caller", issuer: TestTokenIssuer.Issuer);
        await GiveAsync(BossToken, caller, role);
        foreach (var body in new object?[] { null, new { email = "moved@alpha.example" }, new { email = "not an address" } })
        {
            var response = await ResetAsync(Token("new-caller", "caller@alpha.example"), plain, body);
            Assert.Equal((HttpStatusCode.Forbidden, "Eolent.Forbidden"), (response.StatusCode, await CodeAsync(response)));
        }

        Assert.Equal(Former, (await LoadAsync(plain)).User.Issuer);
    }

    // Case 6: the new permission has no parent, so a group grant never expands to it.
    [Fact]
    public async Task Granting_the_group_Identity_Users_does_not_give_the_new_address_permission()
    {
        var catalog = _host.Services.GetRequiredService<Eolent.Kernel.Authorization.IPermissionCatalog>();
        Assert.Null(catalog.FindPermission(NewAddress)!.Parent);
        Assert.Equal(Eolent.Kernel.Manifests.PermissionScope.Tenant, catalog.FindPermission(NewAddress)!.Scope);
        var below = catalog.Below("Identity.Users", Eolent.Kernel.Manifests.PermissionScope.Tenant);
        Assert.Contains("Identity.Users.ResetSignIn", below);
        Assert.DoesNotContain(NewAddress, below);

        // A role that holds every permission below the group, as an interface that grants the group would give, cannot give a new address.
        await BossAsync();
        var plain = await BoundAsync("plain@alpha.example", "old-80");
        var role = await RoleWithAsync(BossToken, "Whole group", [.. below]);
        var holder = await BoundAsync("holder@alpha.example", "new-holder", issuer: TestTokenIssuer.Issuer);
        await GiveAsync(BossToken, holder, role);
        await AssertNewAddressRefusedAsync(await ResetAsync(Token("new-holder", "holder@alpha.example"), plain, new { email = "moved@alpha.example" }));

        var listed = (await IdentityHost.ReadAsync(await As(BossToken).GetAsync("/api/v1/permissions"))).GetProperty("items").EnumerateArray().Single(static p => p.GetProperty("name").GetString() == NewAddress);
        Assert.False(listed.TryGetProperty("parent", out var parent) && parent.ValueKind != JsonValueKind.Null);
    }

    // Case 7: the order of the refusals.
    [Fact]
    public async Task The_new_address_refusal_comes_after_404_and_the_roles_the_caller_lacks_and_before_every_409()
    {
        var boss = await BossAsync();
        var plain = await BoundAsync("plain@alpha.example", "old-90");
        var disabled = await BoundAsync("off@alpha.example", "old-91", status: PrincipalStatus.Disabled);
        await BoundAsync("holder@alpha.example", "old-92");
        var clerk = await BoundAsync("clerk@alpha.example", "old-93", roleName: "Clerk");
        await GiveAsync(BossToken, clerk, await RoleWithAsync(BossToken, "Disabler", "Identity.Users.Disable"));

        // Everything but the new permission: it holds every permission of the administrator role, so the guard on roles passes for the administrator.
        var permissions = (await IdentityHost.ReadAsync(await As(BossToken).GetAsync("/api/v1/permissions"))).GetProperty("items").EnumerateArray().Select(static p => p.GetProperty("name").GetString()!).Where(static p => p != NewAddress).ToArray();
        var deputy = await BoundAsync("deputy@alpha.example", "new-deputy", issuer: TestTokenIssuer.Issuer);
        await GiveAsync(BossToken, deputy, await RoleWithAsync(BossToken, "Nearly everything", permissions));
        var helperRole = await RoleWithAsync(BossToken, "Resetter", "Identity.Users.ResetSignIn");
        var helper = await BoundAsync("helper@alpha.example", "new-helper", issuer: TestTokenIssuer.Issuer);
        await GiveAsync(BossToken, helper, helperRole);
        var deputyToken = Token("new-deputy", "deputy@alpha.example");
        var helperToken = Token("new-helper", "helper@alpha.example");
        var email = new { email = "moved@alpha.example" };

        // 404 first.
        Assert.Equal(HttpStatusCode.NotFound, (await ResetAsync(helperToken, Guid.NewGuid(), email)).StatusCode);

        // A permission of the user's roles that the caller lacks next: the item names that permission, not the new address.
        var lacking = await ResetAsync(helperToken, clerk, email);
        Assert.Equal(HttpStatusCode.Forbidden, lacking.StatusCode);
        var lackingBody = await lacking.Content.ReadAsStringAsync();
        Assert.Contains("Identity.Users.Disable", lackingBody, StringComparison.Ordinal);
        Assert.DoesNotContain(NewAddress, lackingBody, StringComparison.Ordinal);

        // The new address before the 409 cases: oneself, a disabled user, a taken address, the last administrator.
        await AssertNewAddressRefusedAsync(await ResetAsync(helperToken, helper, email));
        await AssertNewAddressRefusedAsync(await ResetAsync(helperToken, disabled, email));
        await AssertNewAddressRefusedAsync(await ResetAsync(helperToken, plain, new { email = "holder@alpha.example" }));

        // The last administrator: the administrator role gives the new permission too, so a caller without it is refused by the guard on the roles (403 naming it), never 409.
        var last = await ResetAsync(deputyToken, boss, email);
        Assert.Equal(HttpStatusCode.Forbidden, last.StatusCode);
        Assert.Contains(NewAddress, await last.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(TestTokenIssuer.Issuer, (await LoadAsync(boss)).User.Issuer);

        // The same callers without an address reach the 409.
        var self = await ResetAsync(helperToken, helper);
        Assert.Equal((HttpStatusCode.Conflict, "Identity.Users.ResetSelf"), (self.StatusCode, await CodeAsync(self)));
    }

    [Fact]
    public async Task A_reset_stays_available_where_roles_are_managed_externally()
    {
        using var external = new FormerIssuerTests(settings =>
        {
            settings["Identity:ExternalGrants:CheckUri"] = "https://perm.example/check?subject={subject}&resource={resource}&verb={verb}";
            settings["Identity:ExternalGrants:Mapping:0:Resource"] = "users";
            settings["Identity:ExternalGrants:Mapping:0:Verb"] = "view";
            settings["Identity:ExternalGrants:Mapping:0:Grants:0"] = "Identity.Users.Read";
        }, services: static services => services.AddSingleton<IExternalGrantSource>(new Nothing()));
        await external.BossAsync();
        var clerk = await external.BoundAsync("clerk@alpha.example", "old-2", roleName: "Clerk");
        Assert.Equal(HttpStatusCode.OK, (await external.ResetAsync(BossToken, clerk)).StatusCode);
        Assert.Equal(PrincipalStatus.Invited, (await external.LoadAsync(clerk)).User.Status);
    }

    [Fact]
    public async Task A_reset_after_Until_lets_a_person_in_whom_the_rule_would_refuse()
    {
        await BossAsync();
        var late = await BoundAsync("later@alpha.example", "old-13", status: PrincipalStatus.Disabled);
        await EnableAsync(late);
        _clock.Offset = TimeSpan.FromDays(31);
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(Token("new-13", "later@alpha.example")));
        Assert.Equal(HttpStatusCode.OK, (await ResetAsync(BossToken, late)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("new-13", "later@alpha.example")));
    }

    [Fact]
    public async Task A_bootstrap_administrator_of_a_single_deployment_gets_in_and_resets_the_old_unlisted_one()
    {
        var root = new InMemoryDatabaseRoot();
        var name = Guid.NewGuid().ToString();
        using (var seeding = new FormerIssuerTests(null, (root, name)))
        {
            await seeding.BoundAsync("old-admin@alpha.example", "old-40", administrator: true);
        }

        // The deployment is single, the old administrator has another address at the new issuer and is not listed; the one named under the bootstrap setting is invited with the administrator role.
        using var single = new FormerIssuerTests(
            settings =>
            {
                settings["Identity:Bootstrap:TenantAdministrators:0"] = "new-admin@alpha.example";
                settings.Remove("Identity:FormerIssuer:Administrators:0");
            },
            (root, name),
            singleTenant: true);
        var oldAdmin = (await single.FindAsync("old-admin@alpha.example")).Id;
        Assert.Equal(HttpStatusCode.Unauthorized, await single.AccessAsync(Token("new-40", "someone-else@alpha.example")));
        var newAdmin = Token("new-41", "new-admin@alpha.example");
        Assert.Equal(HttpStatusCode.OK, await single.AccessAsync(newAdmin));
        Assert.Equal(HttpStatusCode.OK, (await single.ResetAsync(newAdmin, oldAdmin, new { email = "someone-else@alpha.example" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await single.AccessAsync(Token("new-40", "someone-else@alpha.example")));
    }

    // The company's permission service, which allows nothing: only the administrators of the module hold anything.
    private sealed class Nothing : IExternalGrantSource
    {
        public Task<IReadOnlySet<ExternalCheck>> AllowedAsync(ExternalSubject subject, IReadOnlyCollection<ExternalCheck> checks, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlySet<ExternalCheck>>(new HashSet<ExternalCheck>());
    }

    // ----- awaitingMove (plan section 7)

    private async Task<JsonElement> UsersAsync(Dictionary<string, object> caller, string query = "")
        => await IdentityHost.ReadAsync(await As(caller).GetAsync("/api/v1/users?limit=100" + query));

    [Fact]
    public async Task The_users_who_wait_are_shown_and_can_be_filtered_while_the_rule_is_on_and_nobody_waits_afterwards()
    {
        var boss = await BossAsync();
        var waiting = await BoundAsync("waiting@alpha.example", "old-50");
        var moved = await BoundAsync("moved@alpha.example", "old-51");
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("new-51", "moved@alpha.example")));
        await BoundAsync("invited@alpha.example", "ignored", issuer: null, status: PrincipalStatus.Invited);

        static Dictionary<string, bool> Flags(JsonElement list) => list.GetProperty("items").EnumerateArray().ToDictionary(static u => u.GetProperty("email").GetString()!, static u => u.GetProperty("awaitingMove").GetBoolean());
        var all = Flags(await UsersAsync(BossToken));
        Assert.True(all["waiting@alpha.example"]);
        Assert.False(all["moved@alpha.example"]);
        Assert.False(all[Boss]);
        Assert.False(all["invited@alpha.example"]);

        Assert.Equal(["waiting@alpha.example"], Flags(await UsersAsync(BossToken, "&filter[awaitingMove]=true")).Keys);
        Assert.DoesNotContain("waiting@alpha.example", Flags(await UsersAsync(BossToken, "&filter[awaitingMove]=false")).Keys);
        Assert.Equal(HttpStatusCode.BadRequest, (await As(BossToken).GetAsync("/api/v1/users?filter[awaitingMove]=maybe")).StatusCode);

        // The single user representation says it too.
        Assert.True((await IdentityHost.ReadAsync(await As(BossToken).GetAsync($"/api/v1/users/{waiting}"))).GetProperty("awaitingMove").GetBoolean());
        Assert.False((await IdentityHost.ReadAsync(await As(BossToken).GetAsync($"/api/v1/users/{moved}"))).GetProperty("awaitingMove").GetBoolean());

        // After Until the rule is off: nobody waits, the filter finds nobody, and the field is false for everybody.
        _clock.Offset = TimeSpan.FromDays(31);
        Assert.Empty(Flags(await UsersAsync(BossToken, "&filter[awaitingMove]=true")));
        Assert.DoesNotContain(true, Flags(await UsersAsync(BossToken)).Values);
        Assert.Equal(boss, (await LoadAsync(boss)).User.Id);
    }

    // ----- start-up checks

    private static void Refuses(Action<IDictionary<string, string?>> change, string expected, Action<IServiceCollection>? services = null)
    {
        var failure = Assert.Throws<InvalidOperationException>(() => new IdentityHost(
            settings =>
            {
                settings.Remove("Identity:Issuers:0:Issuer");
                settings["Identity:FormerIssuer:Issuer"] = Former;
                settings["Identity:FormerIssuer:Until"] = DateTimeOffset.UtcNow.AddDays(30).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
                change(settings);
            },
            services: services));
        Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_host_does_not_start_with_only_one_of_Issuer_and_Until()
    {
        Refuses(static s => s.Remove("Identity:FormerIssuer:Until"), "set together");
        Refuses(static s => s.Remove("Identity:FormerIssuer:Issuer"), "set together");
    }

    [Fact]
    public async Task The_host_does_not_start_when_Until_is_more_than_90_days_ahead_and_starts_at_90()
    {
        Refuses(static s => s["Identity:FormerIssuer:Until"] = DateTimeOffset.UtcNow.AddDays(91).ToString("O", System.Globalization.CultureInfo.InvariantCulture), "more than 90 days");
        Refuses(static s => s["Identity:FormerIssuer:Until"] = "not a time", "not a time");
        await using var host = new IdentityHost(static s =>
        {
            s.Remove("Identity:Issuers:0:Issuer");
            s["Identity:FormerIssuer:Issuer"] = Former;
            s["Identity:FormerIssuer:Until"] = DateTimeOffset.UtcNow.AddDays(89).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        });
        Assert.NotNull(host.Services);
    }

    [Fact]
    public void The_host_does_not_start_when_the_former_issuer_is_the_configured_one()
        => Refuses(static s => s["Identity:FormerIssuer:Issuer"] = TestTokenIssuer.Issuer, "not the one they move to");

    [Fact]
    public void The_host_does_not_start_when_the_issuer_of_tokens_is_not_verified()
        => Refuses(static _ => { }, "not verified", static services => services.PostConfigure<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>("Bearer", static o => o.TokenValidationParameters.ValidateIssuer = false));

    [Fact]
    public async Task An_Until_that_has_passed_starts_with_a_warning_and_the_rule_is_off()
    {
        var warnings = new List<string>();
        await using var host = new IdentityHost(
            static s =>
            {
                s.Remove("Identity:Issuers:0:Issuer");
                s["Identity:FormerIssuer:Issuer"] = Former;
                s["Identity:FormerIssuer:Until"] = DateTimeOffset.UtcNow.AddDays(-1).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            },
            services: services => services.AddLogging(b => b.AddProvider(new Warnings(warnings))));
        Assert.Contains(warnings, static w => w.Contains("has passed", StringComparison.Ordinal));
        Assert.False(host.Services.GetRequiredService<IdentityOptions>().FormerIssuer.IsOn(DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Without_a_former_issuer_nothing_is_checked_and_nothing_is_warned()
    {
        var warnings = new List<string>();
        await using var host = new IdentityHost(services: services => services.AddLogging(b => b.AddProvider(new Warnings(warnings))));
        Assert.DoesNotContain(warnings, static w => w.Contains("FormerIssuer", StringComparison.Ordinal));
    }
}
