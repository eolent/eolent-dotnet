using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Eolent.Kernel.AspNetCore;

/// <summary>The settings of a host that issues its own access tokens (<see cref="OwnTokens.AddEolentOwnTokens"/>).</summary>
public sealed class OwnTokenOptions
{
    /// <summary>The issuer written into every token and required of every token (<c>iss</c>). Required.</summary>
    public string Issuer { get; set; } = string.Empty;

    /// <summary>The audience (<c>aud</c>); the issuer when null.</summary>
    public string? Audience { get; set; }

    /// <summary>The configuration key of the signing key. Default <c>Tokens:SigningKey</c> (environment variable <c>Tokens__SigningKey</c>).</summary>
    public string SigningKeySetting { get; set; } = "Tokens:SigningKey";

    /// <summary>How long a token is valid when <see cref="IOwnTokenIssuer.Issue"/> is not given a lifetime. Default one hour.</summary>
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromHours(1);
}

/// <summary>Signs the access tokens of this host: the claims the kernel reads (<c>sub</c> and <c>tenant_id</c>), HS256, with the host's own key.</summary>
public interface IOwnTokenIssuer
{
    /// <summary>A signed token for the principal <paramref name="subject"/>.</summary>
    /// <param name="subject">The principal: a user, an agent or a host operator (<c>sub</c>).</param>
    /// <param name="tenant">The tenant a tenant principal is bound to (<c>tenant_id</c>); null for a host principal.</param>
    /// <param name="lifetime">How long the token is valid; null is <see cref="OwnTokenOptions.Lifetime"/>.</param>
    /// <returns>The compact JWT.</returns>
    string Issue(Guid subject, Guid? tenant, TimeSpan? lifetime = null);
}

/// <summary>
/// Access tokens that the host itself issues and checks, for an application whose accounts are its own and that has no external identity provider (and no identity module). A symmetric key (HS256)
/// that only this host knows signs them; the claims are the ones the kernel reads. An application with several services, or one that needs key rotation, uses an identity provider instead.
/// </summary>
public static class OwnTokens
{
    /// <summary>The fewest bytes of an HS256 key: the size of the hash, 256 bits.</summary>
    public const int MinimumKeyBytes = 32;

    /// <summary>
    /// The start of a signing key that is public because the repository carries it (<c>appsettings.Development.json</c>). A host outside Development refuses a key that starts with it, so a development key must say so.
    /// </summary>
    public const string DevelopmentKeyPrefix = "development-only-";

    /// <summary>
    /// The problems that stop a host outside Development: a missing key, a key shorter than <see cref="MinimumKeyBytes"/> bytes, a development key. The messages name the setting and the rule, never the value.
    /// There are none in Development.
    /// </summary>
    public static IReadOnlyList<string> KeyProblems(IConfiguration configuration, IHostEnvironment environment, OwnTokenOptions options)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(options);
        var problems = new List<string>();
        if (environment.IsDevelopment())
        {
            return problems;
        }

        var key = configuration[options.SigningKeySetting];
        if (string.IsNullOrEmpty(key))
        {
            problems.Add($"{options.SigningKeySetting} is not set: give the host a random signing key of at least {MinimumKeyBytes} bytes (the environment variable {options.SigningKeySetting.Replace(":", "__", StringComparison.Ordinal)}).");
        }
        else if (Encoding.UTF8.GetByteCount(key) < MinimumKeyBytes)
        {
            problems.Add($"{options.SigningKeySetting} is too short: an HS256 key needs at least {MinimumKeyBytes} bytes.");
        }
        else if (key.StartsWith(DevelopmentKeyPrefix, StringComparison.Ordinal))
        {
            problems.Add($"{options.SigningKeySetting} is a development key (it starts with \"{DevelopmentKeyPrefix}\"), which is public: set a key of your own.");
        }

        return problems;
    }

    /// <summary>
    /// Makes this host accept and issue its own tokens: the JWT bearer authentication (HS256 only, the issuer and audience of <paramref name="configure"/>, the lifetime, a clock skew of one minute) and
    /// <see cref="IOwnTokenIssuer"/>. Outside Development the call throws when the signing key is missing, short or a development key (see <see cref="KeyProblems"/>), so the host does not start. Call
    /// <c>UseAuthentication</c> and <c>UseEolentAuthenticationCheck</c> as for any other authentication.
    /// </summary>
    /// <param name="builder">The application builder.</param>
    /// <param name="configure">Sets at least <see cref="OwnTokenOptions.Issuer"/>.</param>
    /// <returns>The builder.</returns>
    public static IHostApplicationBuilder AddEolentOwnTokens(this IHostApplicationBuilder builder, Action<OwnTokenOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new OwnTokenOptions();
        configure(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Issuer, nameof(configure));
        var problems = KeyProblems(builder.Configuration, builder.Environment, options);
        if (problems.Count > 0)
        {
            throw new InvalidOperationException("The signing key of the host's own tokens is not acceptable: " + string.Join(" ", problems));
        }

        var key = Key(builder.Configuration, options);
        var audience = options.Audience ?? options.Issuer;
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(bearer =>
        {
            // The claims keep their names (sub, tenant_id): the kernel reads them as they are written.
            bearer.MapInboundClaims = false;
            bearer.TokenValidationParameters = new TokenValidationParameters
            {
                ValidIssuer = options.Issuer,
                ValidAudience = audience,
                IssuerSigningKey = key,
                ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                RequireExpirationTime = true,
                ClockSkew = TimeSpan.FromMinutes(1),
                NameClaimType = EolentClaims.Subject,
            };
        });
        builder.Services.AddSingleton<IOwnTokenIssuer>(new OwnTokenIssuer(options, audience, key));
        return builder;
    }

    private static SymmetricSecurityKey Key(IConfiguration configuration, OwnTokenOptions options)
    {
        var key = configuration[options.SigningKeySetting];
        if (string.IsNullOrEmpty(key) || Encoding.UTF8.GetByteCount(key) < MinimumKeyBytes)
        {
            // In Development only (elsewhere KeyProblems stopped the host before): there is no useful default, and a short key is refused by the library with a message that does not name the setting.
            throw new InvalidOperationException($"{options.SigningKeySetting} must be set to a key of at least {MinimumKeyBytes} bytes (appsettings.Development.json carries one that starts with \"{DevelopmentKeyPrefix}\").");
        }

        return new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key));
    }

    private sealed class OwnTokenIssuer(OwnTokenOptions options, string audience, SymmetricSecurityKey key) : IOwnTokenIssuer
    {
        private readonly JsonWebTokenHandler _handler = new();
        private readonly string _issuer = options.Issuer;
        private readonly TimeSpan _lifetime = options.Lifetime;

        public string Issue(Guid subject, Guid? tenant, TimeSpan? lifetime = null)
        {
            var now = DateTime.UtcNow;
            var claims = new List<Claim> { new(EolentClaims.Subject, subject.ToString()) };
            if (tenant is { } t)
            {
                claims.Add(new Claim(EolentClaims.Tenant, t.ToString()));
            }

            return _handler.CreateToken(new SecurityTokenDescriptor
            {
                Issuer = _issuer,
                Audience = audience,
                IssuedAt = now,
                NotBefore = now,
                Expires = now.Add(lifetime ?? _lifetime),
                Subject = new ClaimsIdentity(claims),
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
            });
        }
    }
}
