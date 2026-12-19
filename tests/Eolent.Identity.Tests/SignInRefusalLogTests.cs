using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Identity.Domain;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Identity.Tests;

/// <summary>A refused sign-in writes one Information line that names the reason (a <see cref="SignInRefusal"/> code), the issuer, the tenant and the user id, and nothing personal; the answer stays the plain 401.</summary>
public sealed class SignInRefusalLogTests
{
    private const string Former = "https://old.example";
    private const string ThirdIssuer = "https://third.example";

    private sealed record Line(LogLevel Level, string Text, IReadOnlyDictionary<string, object?> Values)
    {
        public string Reason => (string)Values["Reason"]!;
    }

    private sealed class Lines : ILoggerProvider
    {
        private readonly List<Line> _lines = [];

        public IReadOnlyList<Line> Refusals
        {
            get
            {
                lock (_lines)
                {
                    return [.. _lines];
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Sink(Lines owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (!category.EndsWith("IdentitySignInTransformation", StringComparison.Ordinal) || state is not IReadOnlyList<KeyValuePair<string, object?>> values)
                {
                    return;
                }

                lock (owner._lines)
                {
                    owner._lines.Add(new Line(logLevel, formatter(state, exception), values.ToDictionary(static p => p.Key, static p => p.Value)));
                }
            }
        }
    }

    private sealed class Rig : IDisposable
    {
        public Rig(bool autoProvision = false, string? formerUntil = null, string cache = "00:00:00", int? limit = null)
        {
            Lines = new Lines();
            Host = new IdentityHost(
                settings =>
                {
                    // The test issuer is the external provider: no pass-through issuer, so every token is mapped.
                    settings.Remove("Identity:Issuers:0:Issuer");
                    settings["Identity:AutoProvision"] = autoProvision ? "true" : "false";
                    settings["Identity:PrincipalCacheDuration"] = cache;
                    if (limit is { } perMinute)
                    {
                        settings["Identity:AutoProvisionLimitPerMinute"] = perMinute.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    }

                    if (formerUntil is not null)
                    {
                        settings["Identity:FormerIssuer:Issuer"] = Former;
                        settings["Identity:FormerIssuer:Until"] = formerUntil;
                        settings["Identity:FormerIssuer:Administrators:0"] = "boss@alpha.example";
                    }
                },
                services: extra => extra.AddLogging(b => b.SetMinimumLevel(LogLevel.Information).AddProvider(Lines)));
        }

        public IdentityHost Host { get; }

        public Lines Lines { get; }

        public void Dispose() => Host.DisposeAsync().AsTask().GetAwaiter().GetResult();

        public async Task<HttpResponseMessage> GetAsync(Dictionary<string, object> claims) => await Host.ClientWith(claims).GetAsync("/api/v1/me/access");

        public async Task<Guid> BoundAsync(string email, string subject, string? issuer = null, PrincipalStatus status = PrincipalStatus.Active, bool administrator = false)
        {
            await using var scope = Host.Services.CreateAsyncScope();
            using var established = AmbientTenantContext.Use(ConformanceFixture.TenantA);
            var store = scope.ServiceProvider.GetRequiredService<IIdentityStore>();
            var now = DateTimeOffset.UtcNow;
            var principal = new Principal { Id = Guid.CreateVersion7(), Issuer = issuer ?? TestTokenIssuer.Issuer, Subject = subject, Email = email, Status = status, Source = PrincipalSources.Invited, CreatedAt = now, UpdatedAt = now };
            store.AddPrincipal(principal);
            if (administrator)
            {
                var role = await scope.ServiceProvider.GetRequiredService<IdentityService>().EnsureAdministratorRoleAsync(CancellationToken.None);
                store.AddAssignment(new RoleAssignment { Id = Guid.CreateVersion7(), PrincipalId = principal.Id, RoleId = role.Id, CreatedAt = now });
            }

            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            return principal.Id;
        }

        /// <summary>Signs in, expects 401 and the one line, and returns the line.</summary>
        public async Task<Line> RefusedAsync(Dictionary<string, object> claims, string reason, Guid? user = null, Guid? tenant = null, bool noTenant = false)
        {
            Guid? expectedTenant = noTenant ? null : tenant ?? ConformanceFixture.TenantA;
            var before = Lines.Refusals.Count;
            Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(claims)).StatusCode);
            var added = Lines.Refusals.Skip(before).ToList();
            var line = Assert.Single(added);
            Assert.Equal(reason, line.Reason);
            Assert.Equal(LogLevel.Information, line.Level);
            Assert.Equal(TestTokenIssuer.Issuer, line.Values["Issuer"]);
            Assert.Equal((object?)expectedTenant, line.Values["TenantId"]);
            Assert.Equal((object?)user, line.Values["UserId"]);
            Assert.StartsWith("Sign-in refused: reason " + reason + ", issuer ", line.Text, StringComparison.Ordinal);
            return line;
        }
    }

    private static Dictionary<string, object> Token(string subject, string? email = null, bool? verified = null, Guid? tenant = null)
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

        return claims;
    }

    private static string FarAhead => DateTimeOffset.UtcNow.AddDays(30).ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task A_person_with_no_user_and_no_invitation_is_refused_with_the_reason_that_names_what_the_token_lacked()
    {
        using var rig = new Rig();
        await rig.RefusedAsync(Token("5000001", "stranger@alpha.example", true), SignInRefusal.NoUserNoInvitation);
        await rig.RefusedAsync(Token("5000002", "unverified@alpha.example", false), SignInRefusal.AddressNotVerified);
        await rig.RefusedAsync(Token("5000003", "unknown-flag@alpha.example"), SignInRefusal.AddressNotVerified);
        await rig.RefusedAsync(Token("5000004"), SignInRefusal.NoAddress);
    }

    [Fact]
    public async Task A_disabled_user_is_refused_by_the_resolver_and_again_from_the_cache_with_the_user_id()
    {
        using var rig = new Rig(cache: "00:00:30");
        var id = await rig.BoundAsync("off@alpha.example", "5000010", status: PrincipalStatus.Disabled);
        await rig.RefusedAsync(Token("5000010", "off@alpha.example", true), SignInRefusal.UserDisabled, id);

        // The second answer comes from the cache; the line is written for it too (one per refused request).
        await rig.RefusedAsync(Token("5000010", "off@alpha.example", true), SignInRefusal.UserDisabled, id);
        Assert.Equal(2, rig.Lines.Refusals.Count);
    }

    [Fact]
    public async Task A_user_who_holds_the_address_but_is_bound_to_another_sign_in_is_refused_with_the_reason()
    {
        using var rig = new Rig();
        await rig.BoundAsync("third@alpha.example", "old-1", issuer: ThirdIssuer);
        await rig.BoundAsync("same@alpha.example", "old-2");
        await rig.RefusedAsync(Token("5000020", "third@alpha.example", true), SignInRefusal.BoundToOtherIssuer);
        await rig.RefusedAsync(Token("5000021", "same@alpha.example", true), SignInRefusal.BoundToOtherSubject);
    }

    [Fact]
    public async Task A_disabled_user_who_holds_the_address_is_refused_as_disabled_with_the_user_id()
    {
        using var rig = new Rig();
        var id = await rig.BoundAsync("held@alpha.example", "old-3", status: PrincipalStatus.Disabled);
        await rig.RefusedAsync(Token("5000022", "held@alpha.example", true), SignInRefusal.UserDisabled, id);
    }

    [Fact]
    public async Task The_former_issuer_rule_names_the_condition_that_failed()
    {
        using var rig = new Rig(formerUntil: FarAhead);
        var off = await rig.BoundAsync("off@alpha.example", "old-4", issuer: Former, status: PrincipalStatus.Disabled);
        await rig.BoundAsync("gone@alpha.invalid", "old-5", issuer: Former);
        await rig.BoundAsync("chief@alpha.example", "old-6", issuer: Former, administrator: true);
        await rig.BoundAsync("third@alpha.example", "old-7", issuer: ThirdIssuer);
        await rig.RefusedAsync(Token("5000030", "off@alpha.example", true), SignInRefusal.FormerIssuerUserNotActive, off);
        await rig.RefusedAsync(Token("5000031", "gone@alpha.invalid", true), SignInRefusal.FormerIssuerAddressNotUsers);
        await rig.RefusedAsync(Token("5000032", "chief@alpha.example", true), SignInRefusal.FormerIssuerAdministratorNotListed);

        // A user of a third issuer is not the rule's business, even while it is on.
        await rig.RefusedAsync(Token("5000033", "third@alpha.example", true), SignInRefusal.BoundToOtherIssuer);
    }

    [Fact]
    public async Task A_former_issuer_user_after_Until_is_refused_with_the_reason_until_passed()
    {
        using var rig = new Rig(formerUntil: DateTimeOffset.UtcNow.AddDays(-1).ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        await rig.BoundAsync("late@alpha.example", "old-8", issuer: Former);
        await rig.RefusedAsync(Token("5000040", "late@alpha.example", true), SignInRefusal.FormerIssuerUntilPassed);
    }

    [Fact]
    public async Task An_address_that_another_user_holds_is_refused_with_address_taken_and_the_limit_with_its_own_reason()
    {
        using var rig = new Rig(autoProvision: true, limit: 1);

        // The placeholder address of a person without a verified address is held by another user.
        await rig.BoundAsync(SignInResolver.PlaceholderAddress(TestTokenIssuer.Issuer, "5000050"), "other-subject", issuer: ThirdIssuer);
        await rig.RefusedAsync(Token("5000050"), SignInRefusal.AddressTaken);

        Assert.Equal(HttpStatusCode.OK, (await rig.GetAsync(Token("5000051", "first@alpha.example", true))).StatusCode);
        await rig.RefusedAsync(Token("5000052", "second@alpha.example", true), SignInRefusal.AutoProvisionLimit);
    }

    [Fact]
    public async Task A_token_that_cannot_be_mapped_to_a_tenant_or_is_too_long_or_an_agents_is_refused_with_the_reason()
    {
        using var rig = new Rig(autoProvision: true);
        var ghost = Guid.NewGuid();
        await rig.RefusedAsync(Token("5000060", "x@alpha.example", true, tenant: ghost), SignInRefusal.UnknownTenant, tenant: ghost);
        await rig.RefusedAsync(Token("5000061", "x@alpha.example", true, tenant: Guid.Empty), SignInRefusal.NoTenantClaimNoHostOperator, noTenant: true);
        var notUuid = Token("5000062", "x@alpha.example", true);
        notUuid["tenant_id"] = "alpha";
        await rig.RefusedAsync(notUuid, SignInRefusal.TenantClaimInvalid, noTenant: true);
        var agent = Token("5000063", "agent@alpha.example", true);
        agent["principal_type"] = "agent";
        agent["on_behalf_of"] = IdentityHost.Admin.ToString();
        await rig.RefusedAsync(agent, SignInRefusal.AgentToken);
        await rig.RefusedAsync(Token(new string('9', 201), "long@alpha.example", true), SignInRefusal.IdentifierTooLong);
    }

    [Fact]
    public async Task The_line_carries_no_address_subject_or_name_and_a_person_who_signs_in_is_not_logged()
    {
        using var rig = new Rig(autoProvision: false);
        var claims = Token("5000070-secret-subject", "private.person@alpha.example", true);
        claims["name"] = "Private Person";
        await rig.RefusedAsync(claims, SignInRefusal.NoUserNoInvitation);
        foreach (var line in rig.Lines.Refusals)
        {
            var everything = line.Text + string.Join(' ', line.Values.Select(static p => p.Key + "=" + p.Value));
            Assert.DoesNotContain("private.person", everything, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret-subject", everything, StringComparison.Ordinal);
            Assert.DoesNotContain("Private", everything, StringComparison.Ordinal);
            Assert.DoesNotContain("eyJ", everything, StringComparison.Ordinal);
        }

        // Signing in as the seeded administrator is no refusal.
        var before = rig.Lines.Refusals.Count;
        await rig.BoundAsync("member@alpha.example", "5000071");
        Assert.Equal(HttpStatusCode.OK, (await rig.GetAsync(Token("5000071", "member@alpha.example", true))).StatusCode);
        Assert.Equal(before, rig.Lines.Refusals.Count);
    }

    [Fact]
    public async Task The_answer_is_the_same_plain_401_for_every_reason_and_names_none_of_them()
    {
        using var rig = new Rig(formerUntil: FarAhead);
        await rig.BoundAsync("third@alpha.example", "old-9", issuer: ThirdIssuer);
        var answers = new List<(HttpStatusCode Status, string Body, string Headers)>();
        foreach (var claims in new[] { Token("5000080", "stranger@alpha.example", true), Token("5000081", "third@alpha.example", true), Token("5000082"), Token("5000083", "x@alpha.example", true, tenant: Guid.NewGuid()) })
        {
            using var response = await rig.GetAsync(claims);
            answers.Add((response.StatusCode, System.Text.RegularExpressions.Regex.Replace(await response.Content.ReadAsStringAsync(), "\"(traceId|instance)\":\"[^\"]*\"", "\"$1\":\"-\""), string.Join('|', response.Headers.Select(static h => h.Key + "=" + string.Join(',', h.Value)).Where(static h => !h.StartsWith("Date", StringComparison.Ordinal)))));
        }

        Assert.All(answers, static a => Assert.Equal(HttpStatusCode.Unauthorized, a.Status));
        Assert.Single(answers.Select(static a => (a.Body, a.Headers)).Distinct());
        var codes = typeof(SignInRefusal).GetFields().Select(static f => (string)f.GetRawConstantValue()!);
        Assert.DoesNotContain(codes, code => (answers[0].Body + answers[0].Headers).Contains(code, StringComparison.Ordinal));
    }
}
