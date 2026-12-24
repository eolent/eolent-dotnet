using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Identity.Domain;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Identity.Tests;

/// <summary>The token of an external identity provider, as the module maps it: invited, bound by a verified address, auto-provisioned, disabled, refused. The tokens here have a subject that is not a UUID.</summary>
public sealed class SignInTests : IDisposable
{
    private readonly IdentityHost _host;

    public SignInTests()
        : this(autoProvision: false)
    {
    }

    private SignInTests(bool autoProvision, Action<IServiceCollection>? services = null)
        => _host = new IdentityHost(settings =>
        {
            // The test issuer is the external provider here: no pass-through issuer, so every token is mapped.
            settings.Remove("Identity:Issuers:0:Issuer");
            settings["Identity:AutoProvision"] = autoProvision ? "true" : "false";
        }, services: services);

    public void Dispose() => _host.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private static Dictionary<string, object> Token(string subject, string? email = null, bool? verified = null, Guid? tenant = null, string? name = null)
    {
        var claims = new Dictionary<string, object> { ["sub"] = subject };
        if (tenant != Guid.Empty)
        {
            claims["tenant_id"] = (tenant ?? ConformanceFixture.TenantA).ToString();
        }

        if (email is not null)
        {
            claims["email"] = email;
        }

        if (verified is { } value)
        {
            claims["email_verified"] = value ? "true" : "false";
        }

        if (name is not null)
        {
            claims["name"] = name;
        }

        return claims;
    }

    private async Task<HttpStatusCode> AccessAsync(Dictionary<string, object> claims) => (await _host.ClientWith(claims).GetAsync("/api/v1/me/access")).StatusCode;

    private async Task<T> InTenantAsync<T>(Func<IdentityService, Task<T>> work)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        return await work(scope.ServiceProvider.GetRequiredService<IdentityService>());
    }

    private Task<Principal?> FindAsync(string email) => InTenantAsync(async service => (await service.ListUsersAsync(50, null, [], email, CancellationToken.None)).Items.SingleOrDefault(p => string.Equals(p.Email, email, StringComparison.OrdinalIgnoreCase)));

    [Fact]
    public async Task An_invitation_is_bound_by_the_verified_address_and_the_person_holds_the_roles_of_the_invitation()
    {
        await InTenantAsync(async service =>
        {
            await service.InviteAdministratorAsync("Anna@Alpha.Example", CancellationToken.None);
            return 0;
        });
        var invited = await FindAsync("anna@alpha.example");
        Assert.Equal(PrincipalStatus.Invited, invited!.Status);

        var response = await _host.ClientWith(Token("9000001", "anna@alpha.example", true, name: "Anna")).GetAsync("/api/v1/me/access");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Identity.Users.Invite", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var bound = await FindAsync("anna@alpha.example");
        Assert.Equal((invited.Id, PrincipalStatus.Active, "9000001", "Anna"), (bound!.Id, bound.Status, bound.Subject, bound.DisplayName));
        Assert.Equal(TestTokenIssuer.Issuer, bound.Issuer);
        Assert.NotNull(bound.LastSeenAt);

        // The same person again is the same principal, and a second sign-in creates nothing.
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("9000001", "anna@alpha.example", true)));
        Assert.Single((await InTenantAsync(service => service.ListUsersAsync(50, null, [], "anna", CancellationToken.None))).Items);
    }

    [Fact]
    public async Task An_address_that_the_provider_did_not_verify_never_binds_an_invitation()
    {
        await InTenantAsync(async service =>
        {
            await service.InviteAdministratorAsync("boss@alpha.example", CancellationToken.None);
            return 0;
        });
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(Token("9000002", "boss@alpha.example", false)));
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(Token("9000002", "boss@alpha.example")));
        Assert.Equal(PrincipalStatus.Invited, (await FindAsync("boss@alpha.example"))!.Status);
    }

    [Fact]
    public async Task A_person_with_no_invitation_is_refused_unless_the_tenant_auto_provisions()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(Token("9000003", "stranger@alpha.example", true)));
        Assert.Null(await FindAsync("stranger@alpha.example"));

        using var open = new SignInTests(autoProvision: true);
        var response = await open._host.ClientWith(Token("9000003", "stranger@alpha.example", true, name: "Stranger")).GetAsync("/api/v1/me/access");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("[\"Identity.People.Read\"]", System.Text.Json.JsonElement.Parse(await response.Content.ReadAsStringAsync()).GetProperty("permissions").GetRawText());
        await using var scope = open._host.Services.CreateAsyncScope();
        using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        var created = (await scope.ServiceProvider.GetRequiredService<IdentityService>().ListUsersAsync(50, null, [], "stranger", CancellationToken.None)).Items.Single();
        Assert.Equal((PrincipalSources.AutoProvisioned, PrincipalStatus.Active), (created.Source, created.Status));
    }

    [Fact]
    public async Task A_person_without_an_address_gets_a_placeholder_that_cannot_clash_with_a_real_one()
    {
        using var open = new SignInTests(autoProvision: true);
        Assert.Equal(HttpStatusCode.OK, await open.AccessAsync(Token("9000004")));
        await using var scope = open._host.Services.CreateAsyncScope();
        using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        Assert.Contains(
            SignInResolver.PlaceholderAddress(TestTokenIssuer.Issuer, "9000004"),
            (await scope.ServiceProvider.GetRequiredService<IdentityService>().ListUsersAsync(50, null, [], "no-email", CancellationToken.None)).Items.Select(static p => p.Email));
    }

    [Fact]
    public async Task Auto_provisioning_is_limited_per_tenant_and_minute()
    {
        using var limited = new SignInTests(autoProvision: true);
        var options = limited._host.Services.GetRequiredService<IdentityOptions>();
        options.AutoProvisionLimitPerMinute = 2;
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            statuses.Add(await limited.AccessAsync(Token("90100" + i, $"person{i}@alpha.example", true)));
        }

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized], statuses);
    }

    [Fact]
    public async Task A_disabled_person_is_refused_at_once_by_the_instance_that_disabled_it()
    {
        await InTenantAsync(async service =>
        {
            await service.InviteAdministratorAsync("first@alpha.example", CancellationToken.None);
            return 0;
        });
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("9000005", "first@alpha.example", true)));
        var second = await InTenantAsync(async service =>
        {
            await service.InviteAdministratorAsync("second@alpha.example", CancellationToken.None);
            return (await service.ListUsersAsync(50, null, [], "second", CancellationToken.None)).Items.Single();
        });
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("9000006", "second@alpha.example", true)));

        await InTenantAsync(async service =>
        {
            // Two administrators now: the second may be disabled.
            await service.DisableAsync(second.Id, CancellationToken.None);
            return 0;
        });
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(Token("9000006", "second@alpha.example", true)));
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("9000005", "first@alpha.example", true)));
    }

    [Fact]
    public async Task A_token_without_a_usable_tenant_or_of_an_agent_is_refused()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(Token("9000007", "x@alpha.example", true, tenant: Guid.Empty)));
        var notUuid = Token("9000007", "x@alpha.example", true);
        notUuid["tenant_id"] = "alpha";
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(notUuid));
        var agent = Token("9000008", "agent@alpha.example", true);
        agent["principal_type"] = "agent";
        agent["on_behalf_of"] = IdentityHost.Admin.ToString();
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(agent));
    }

    [Fact]
    public async Task One_person_can_belong_to_two_tenants_with_a_principal_in_each()
    {
        await InTenantAsync(async service =>
        {
            await service.InviteAdministratorAsync("both@alpha.example", CancellationToken.None);
            return 0;
        });
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantB);
            await scope.ServiceProvider.GetRequiredService<IdentityService>().InviteAdministratorAsync("both@beta.example", CancellationToken.None);
        }

        // The same subject at the provider signs in to tenant A with one address and to tenant B with another: two principals, two ids.
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("9000020", "both@alpha.example", true)));
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("9000020", "both@beta.example", true, tenant: ConformanceFixture.TenantB)));
        var inA = (await FindAsync("both@alpha.example"))!;
        Assert.Equal((PrincipalStatus.Active, "9000020"), (inA.Status, inA.Subject));
    }

    [Fact]
    public async Task An_address_that_the_provider_did_not_verify_is_not_stored_and_cannot_block_the_real_owner()
    {
        using var open = new SignInTests(autoProvision: true);
        Assert.Equal(HttpStatusCode.OK, await open.AccessAsync(Token("9000021", "owner@alpha.example", false)));

        // The address was not taken: an administrator can still invite it, and its owner binds the invitation after verifying it.
        await open.InTenantAsync(async service =>
        {
            await service.InviteAdministratorAsync("owner@alpha.example", CancellationToken.None);
            return 0;
        });
        Assert.Equal(HttpStatusCode.OK, await open.AccessAsync(Token("9000022", "owner@alpha.example", true)));
        var owner = (await open.FindAsync("owner@alpha.example"))!;
        Assert.Equal((PrincipalStatus.Active, "9000022"), (owner.Status, owner.Subject));
        Assert.NotNull(await open.FindAsync(SignInResolver.PlaceholderAddress(TestTokenIssuer.Issuer, "9000021")));
    }

    [Fact]
    public async Task An_invitation_that_waits_for_an_address_the_person_verifies_later_is_merged_and_retired()
    {
        using var open = new SignInTests(autoProvision: true);

        // The person signs in first with an address the provider did not verify (a placeholder), an administrator invites the address with a role, and the person then signs in with the verified address.
        Assert.Equal(HttpStatusCode.OK, await open.AccessAsync(Token("9000030", "late@alpha.example", false)));
        await open.InTenantAsync(async service =>
        {
            await service.InviteAdministratorAsync("late@alpha.example", CancellationToken.None);
            return 0;
        });
        var invitation = (await open.FindAsync("late@alpha.example"))!;

        // The instance remembers the person for a short time (the cache); a fresh start of the mapping shows what the next resolution does.
        var placeholder = (await open.FindAsync(SignInResolver.PlaceholderAddress(TestTokenIssuer.Issuer, "9000030")))!;
        open._host.Services.GetRequiredService<IPrincipalCache>().Invalidate(placeholder.Id);
        var response = await open._host.ClientWith(Token("9000030", "late@alpha.example", true)).GetAsync("/api/v1/me/access");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Identity.Users.Invite", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // The person holds the address and the roles; the invitation is still there (its id may be referenced) but disabled and without the address.
        var person = (await open.FindAsync("late@alpha.example"))!;
        Assert.Equal(("9000030", PrincipalStatus.Active), (person.Subject, person.Status));
        Assert.NotEqual(invitation.Id, person.Id);
        var retired = await open.InTenantAsync(async service => await service.GetAsync(invitation.Id, CancellationToken.None));
        Assert.NotNull(retired);
    }

    [Fact]
    public async Task Staging_an_administrator_invitation_saves_nothing_until_the_caller_commits()
    {
        await InTenantAsync(async service =>
        {
            await service.StageAdministratorInvitationAsync("staged@alpha.example", CancellationToken.None);
            return 0;
        });
        Assert.Null(await FindAsync("staged@alpha.example"));

        // The scope that staged it commits once, together with what else it wrote.
        await using var scope = _host.Services.CreateAsyncScope();
        using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        await scope.ServiceProvider.GetRequiredService<IdentityService>().StageAdministratorInvitationAsync("staged@alpha.example", CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        Assert.NotNull(await FindAsync("staged@alpha.example"));
    }

    [Fact]
    public async Task A_subject_or_name_longer_than_the_columns_is_refused_or_cut_and_an_unknown_tenant_gets_no_principal()
    {
        using var open = new SignInTests(autoProvision: true);
        Assert.Equal(HttpStatusCode.Unauthorized, await open.AccessAsync(Token(new string('9', 201), "long@alpha.example", true)));
        Assert.Equal(HttpStatusCode.OK, await open.AccessAsync(Token("9000031", "cut@alpha.example", true, name: new string('N', 400))));
        Assert.Equal(200, (await open.FindAsync("cut@alpha.example"))!.DisplayName!.Length);
        Assert.Equal(HttpStatusCode.Unauthorized, await open.AccessAsync(Token("9000032", "ghost@alpha.example", true, tenant: Guid.NewGuid())));
    }

    [Fact]
    public async Task Two_people_whose_subjects_differ_only_in_case_each_get_a_placeholder()
    {
        using var open = new SignInTests(autoProvision: true);
        Assert.Equal(HttpStatusCode.OK, await open.AccessAsync(Token("AbC9000040")));
        Assert.Equal(HttpStatusCode.OK, await open.AccessAsync(Token("abc9000040")));
        Assert.NotEqual(SignInResolver.PlaceholderAddress(TestTokenIssuer.Issuer, "AbC9000040"), SignInResolver.PlaceholderAddress(TestTokenIssuer.Issuer, "abc9000040"));
        Assert.NotEqual(SignInResolver.PlaceholderAddress("one", "42"), SignInResolver.PlaceholderAddress("two", "42"));
        Assert.NotNull(await open.FindAsync(SignInResolver.PlaceholderAddress(TestTokenIssuer.Issuer, "AbC9000040")));
        Assert.NotNull(await open.FindAsync(SignInResolver.PlaceholderAddress(TestTokenIssuer.Issuer, "abc9000040")));
    }

    [Fact]
    public async Task A_marker_claim_in_the_token_does_not_skip_the_mapping()
    {
        var claims = Token("9000023", "forged@alpha.example", true);
        claims["eolent_principal_mapped"] = "true";

        // A subject that is a UUID, with the marker: it must not be taken as an Eolent principal id.
        var forged = Token(IdentityHost.Admin.ToString(), "forged@alpha.example", true);
        forged["eolent_principal_mapped"] = "true";
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(claims));
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(forged));
    }

    [Fact]
    public async Task A_person_of_one_tenant_does_not_get_a_principal_of_another()
    {
        await InTenantAsync(async service =>
        {
            await service.InviteAdministratorAsync("both@alpha.example", CancellationToken.None);
            return 0;
        });

        // The same address in tenant B has no invitation there.
        Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(Token("9000009", "both@alpha.example", true, tenant: ConformanceFixture.TenantB)));
        Assert.Equal(HttpStatusCode.OK, await AccessAsync(Token("9000009", "both@alpha.example", true)));
    }

    [Fact]
    public async Task The_first_requests_of_a_new_person_that_race_end_with_one_principal()
    {
        // The first attempt of a request loses to another request's insert (the unique index says so on a real database): the transformation repeats in a fresh scope and finds the winner.
        using var racing = new SignInTests(autoProvision: true, services => services.AddScoped<SignInResolver, FlakyResolver>());
        Assert.Equal(HttpStatusCode.OK, await racing.AccessAsync(Token("9000010", "racer@alpha.example", true)));
        await using var scope = racing._host.Services.CreateAsyncScope();
        using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        Assert.Single((await scope.ServiceProvider.GetRequiredService<IdentityService>().ListUsersAsync(50, null, [], "racer", CancellationToken.None)).Items);
        Assert.True(FlakyResolver.Failures >= 1);
    }

    private sealed class FlakyResolver(IIdentityStore store, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, IOutbox outbox, IdentityOptions options, AutoProvisionLimiter limiter, ITenantContext tenant)
        : SignInResolver(store, unit, ids, time, outbox, options, limiter, tenant)
    {
        private static int _failures;

        public static int Failures => Volatile.Read(ref _failures);

        public override Task<SignInResult> ResolveAsync(SignIn signIn, CancellationToken cancellationToken)
            => Interlocked.Increment(ref _failures) == 1 ? throw new UniqueViolationException() : base.ResolveAsync(signIn, cancellationToken);
    }
}
