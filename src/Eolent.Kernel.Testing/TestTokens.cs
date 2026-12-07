using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using Eolent.Kernel.AspNetCore;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Eolent.Kernel.Testing;

/// <summary>A caller of a test deployment and the claims its token carries (spec/tenancy.md section 1, spec/permissions.md): a tenant user, a host principal, an agent.</summary>
/// <param name="Name">What the principal is for, for example <c>tenantA</c>.</param>
/// <param name="Subject">The <c>sub</c> claim.</param>
/// <param name="TenantId">The <c>tenant_id</c> claim; none for a host principal.</param>
/// <param name="OnBehalfOf">The user an agent acts for; makes the principal an agent.</param>
public sealed record TestPrincipal(string Name, Guid Subject, Guid? TenantId = null, Guid? OnBehalfOf = null);

/// <summary>The principals and tenants of the conformance fixtures (the hub's <c>conformance/fixtures/example.json</c>), with fixed ids so a fixtures file and the tokens agree.</summary>
public static class ConformanceFixture
{
    /// <summary>Tenant A of the fixtures.</summary>
    public static readonly Guid TenantA = Guid.Parse("6b1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e10");

    /// <summary>Tenant B of the fixtures.</summary>
    public static readonly Guid TenantB = Guid.Parse("c2d4e6f8-1a3b-4c5d-9e7f-0a1b2c3d4e5f");

    /// <summary>A user of tenant A who holds every permission of the collection and of the audit log.</summary>
    public static TestPrincipal UserA { get; } = new("tenantA", Guid.Parse("a0000000-0000-4000-8000-000000000001"), TenantA);

    /// <summary>A user of tenant B with the same permissions in tenant B.</summary>
    public static TestPrincipal UserB { get; } = new("tenantB", Guid.Parse("b0000000-0000-4000-8000-000000000001"), TenantB);

    /// <summary>A user of tenant A who holds none of those permissions.</summary>
    public static TestPrincipal UserALimited { get; } = new("tenantALimited", Guid.Parse("a0000000-0000-4000-8000-000000000002"), TenantA);

    /// <summary>A host principal that does not hold the tenant-switching permission.</summary>
    public static TestPrincipal Host { get; } = new("host", Guid.Parse("c0000000-0000-4000-8000-000000000001"));

    /// <summary>A host principal that holds the tenant-switching permission.</summary>
    public static TestPrincipal HostSwitch { get; } = new("hostSwitch", Guid.Parse("c0000000-0000-4000-8000-000000000002"));

    /// <summary>An agent of tenant A that acts for <see cref="UserA"/>.</summary>
    public static TestPrincipal AgentA { get; } = new("agentA", Guid.Parse("d0000000-0000-4000-8000-000000000001"), TenantA, UserA.Subject);

    /// <summary>All of them.</summary>
    public static IReadOnlyList<TestPrincipal> All { get; } = [UserA, UserB, UserALimited, Host, HostSwitch, AgentA];

    /// <summary>The environment variable of each principal's token, as the fixtures file names them.</summary>
    public static string EnvironmentVariable(TestPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return "EOLENT_TOKEN_" + string.Concat(principal.Name.Select(static (c, i) => char.IsUpper(c) && i > 0 ? "_" + c : c.ToString())).ToUpperInvariant();
    }
}

/// <summary>
/// Issues signed JWTs for test principals and configures the bearer authentication of a test host to accept exactly those tokens. The key is generated when the issuer is created (or given), so
/// tokens are only valid for the host that shares it: <b>never use it outside tests, samples and conformance runs</b>. A real deployment validates the tokens of its identity provider.
/// </summary>
public sealed class TestTokenIssuer : IDisposable
{
    /// <summary>The <c>iss</c> of every token.</summary>
    public const string Issuer = "urn:eolent:test-issuer";

    /// <summary>The <c>aud</c> of every token.</summary>
    public const string Audience = "eolent-test";

    private readonly RSA _key;
    private readonly JsonWebTokenHandler _handler = new();

    /// <summary>Creates an issuer with a new key.</summary>
    public TestTokenIssuer()
        : this(RSA.Create(2048))
    {
    }

    /// <summary>Creates an issuer that signs with <paramref name="key"/>, which it takes over.</summary>
    public TestTokenIssuer(RSA key)
    {
        ArgumentNullException.ThrowIfNull(key);
        _key = key;
        SecurityKey = new RsaSecurityKey(_key.ExportParameters(false)) { KeyId = "eolent-test-key" };
    }

    /// <summary>The public key that validates the tokens.</summary>
    public SecurityKey SecurityKey { get; }

    /// <summary>A token for <paramref name="principal"/>, valid for <paramref name="lifetime"/> (an hour by default).</summary>
    public string Issue(TestPrincipal principal, TimeSpan? lifetime = null)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var claims = new Dictionary<string, object> { [EolentClaims.Subject] = principal.Subject.ToString() };
        if (principal.TenantId is { } tenant)
        {
            claims[EolentClaims.Tenant] = tenant.ToString();
        }

        if (principal.OnBehalfOf is { } user)
        {
            claims[EolentClaims.PrincipalType] = "agent";
            claims[EolentClaims.OnBehalfOf] = user.ToString();
        }

        return IssueClaims(claims, lifetime);
    }

    /// <summary>
    /// A token that carries exactly <paramref name="claims"/>, for a test of how a host maps the token of an external identity provider (a subject that is not a UUID, an e-mail address, a name). The issuer and
    /// audience are those of every token of this issuer; an <c>iat</c> among the claims (seconds since the epoch) is the token's issue time.
    /// </summary>
    public string IssueClaims(IReadOnlyDictionary<string, object> claims, TimeSpan? lifetime = null)
    {
        ArgumentNullException.ThrowIfNull(claims);
        var now = DateTime.UtcNow;
        var expires = now + (lifetime ?? TimeSpan.FromHours(1));

        // A token that is already expired (a negative lifetime, for tests) still starts before it ends, so it is refused for having expired and for nothing else.
        var start = expires < now ? expires.AddMinutes(-1) : now;

        // An "iat" among the claims (seconds) is the token's issue time, for tests of what the issue time decides; the handler would otherwise replace it with its own.
        var payload = new Dictionary<string, object>(claims);
        var issuedAt = start;
        if (payload.Remove("iat", out var iat))
        {
            issuedAt = DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(iat, System.Globalization.CultureInfo.InvariantCulture)).UtcDateTime;
        }

        return _handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            IssuedAt = issuedAt,
            NotBefore = start,
            Expires = expires,
            Claims = payload,
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(_key) { KeyId = "eolent-test-key" }, SecurityAlgorithms.RsaSha256),
        });
    }

    /// <summary>What a host checks a token against: this issuer, the audience, the key, RS256, a short clock skew, signed and with an expiry. The bearer authentication of <c>AddEolentTestAuthentication</c> uses exactly these.</summary>
    public TokenValidationParameters ValidationParameters() => new()
    {
        ValidIssuer = Issuer,
        ValidAudience = Audience,
        IssuerSigningKey = SecurityKey,
        ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
        ClockSkew = TimeSpan.FromSeconds(5),
        RequireExpirationTime = true,
        RequireSignedTokens = true,
    };

    /// <summary>The tokens of the conformance fixture principals, by the environment variable the fixtures file names for each (<c>EOLENT_TOKEN_TENANT_A</c> and so on).</summary>
    public IReadOnlyDictionary<string, string> ConformanceTokens()
    {
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var principal in ConformanceFixture.All)
        {
            tokens[ConformanceFixture.EnvironmentVariable(principal)] = Issue(principal);
        }

        return tokens;
    }

    /// <inheritdoc />
    public void Dispose() => _key.Dispose();
}

/// <summary>Registers the bearer authentication of a test host.</summary>
public static class TestAuthenticationExtensions
{
    /// <summary>
    /// Adds JWT bearer authentication that accepts only the tokens of <paramref name="issuer"/>: its issuer, audience and key, a short clock skew, and the claim names left as the token has them
    /// (<c>sub</c>, <c>tenant_id</c>, <c>principal_type</c>, <c>on_behalf_of</c>), which is what <c>ClaimsCaller</c> reads. Call <c>app.UseAuthentication()</c> before <c>UseEolentAuthenticationCheck</c> and <c>UseEolentTenancy</c>, as in any host.
    /// </summary>
    public static IServiceCollection AddEolentTestAuthentication(this IServiceCollection services, TestTokenIssuer issuer)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(issuer);
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.MapInboundClaims = false;
            options.RequireHttpsMetadata = false;
            options.TokenValidationParameters = issuer.ValidationParameters();
        });
        return services;
    }
}
