using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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

    private FormerIssuerTests(Action<IDictionary<string, string?>>? more, (InMemoryDatabaseRoot Root, string Name)? store = null, bool autoProvision = false, Action<IServiceCollection>? services = null)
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
