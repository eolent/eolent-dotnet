using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Identity.Api;

/// <summary>
/// Turns the validated token of an external identity provider into the claims the kernel reads. The provider's <c>sub</c> is its own id for the person (ZITADEL: a number), not an Eolent principal id, so this
/// replaces it with the id of the principal in the tenant that the token's tenant claim names (the original is kept as <c>idp_sub</c>). A person with no principal, a disabled one, a token with no tenant claim or
/// a tenant claim that is not a UUID, and an agent token get <b>no</b> <c>sub</c>, which the kernel answers with 401. Tokens of an issuer listed under <c>Identity:Issuers</c> (tests and conformance runs)
/// already carry the principal id and pass as they are. The tenant must be established for the database work, so it is set from the tenant claim for the length of the lookup.
/// </summary>
public sealed class IdentitySignInTransformation : IClaimsTransformation
{
    /// <summary>The claim that keeps the provider's own subject.</summary>
    public const string ProviderSubject = "idp_sub";

    // The identities this transformation produced. A claim in the token could not say "already mapped" (the provider can put any claim into a token), so the mark lives here, on the server, and cannot be forged.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ClaimsIdentity, object> Produced = [];

    private readonly IServiceScopeFactory _scopes;
    private readonly IdentityOptions _options;
    private readonly PrincipalCache _cache;

    /// <summary>Creates the transformation.</summary>
    public IdentitySignInTransformation(IServiceScopeFactory scopes, IdentityOptions options, PrincipalCache cache)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(cache);
        _scopes = scopes;
        _options = options;
        _cache = cache;
    }

    /// <inheritdoc />
    public async Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (principal.Identity?.IsAuthenticated != true || principal.Identities.Any(static i => Produced.TryGetValue(i, out _)))
        {
            return principal;
        }

        var names = _options.Claims;
        var issuer = principal.FindFirst(names.Issuer)?.Value;
        if (issuer is not null && _options.Issuers.Any(i => i.SubjectIsPrincipalId && string.Equals(i.Issuer, issuer, StringComparison.Ordinal)))
        {
            return principal;
        }

        var subject = principal.FindFirst(names.Subject)?.Value;
        var tenantText = principal.FindFirst(names.Tenant)?.Value;
        if (issuer is null || string.IsNullOrEmpty(subject) || principal.FindFirst("principal_type")?.Value == "agent")
        {
            return With(principal, null, subject);
        }

        // A token with no tenant claim is a host operator's; one with a tenant claim that is not a UUID is broken and fails closed (it must never be read as a host operator's).
        if (tenantText is null)
        {
            return With(principal, await ResolveOperatorAsync(issuer, subject).ConfigureAwait(false), subject);
        }

        if (!Guid.TryParse(tenantText, out var tenant))
        {
            return With(principal, null, subject);
        }

        var key = PrincipalCache.Key(tenant, issuer, subject);
        if (_cache.TryGet(key) is { } cached)
        {
            return With(principal, cached.MaySignIn ? cached.PrincipalId : null, subject);
        }

        var version = _cache.Version;
        var signIn = new SignIn(issuer, subject, principal.FindFirst(names.Email)?.Value, string.Equals(principal.FindFirst(names.EmailVerified)?.Value, "true", StringComparison.OrdinalIgnoreCase), principal.FindFirst(names.Name)?.Value);
        var result = await ResolveAsync(tenant, signIn).ConfigureAwait(false);
        if (result.KnownPrincipalId is { } known)
        {
            _cache.Set(key, known, result.PrincipalId is not null, version);
        }

        return With(principal, result.PrincipalId, subject);
    }

    // A host operator is bound to no tenant: the lookup needs none.
    private async Task<Guid?> ResolveOperatorAsync(string issuer, string subject)
    {
        var key = PrincipalCache.Key(Guid.Empty, issuer, subject);
        if (_cache.TryGet(key) is { } cached)
        {
            return cached.MaySignIn ? cached.PrincipalId : null;
        }

        var version = _cache.Version;
        SignInResult result;
        for (var attempt = 1; ; attempt++)
        {
            await using var scope = _scopes.CreateAsyncScope();
            try
            {
                result = await scope.ServiceProvider.GetRequiredService<HostService>().ResolveOperatorAsync(issuer, subject, CancellationToken.None).ConfigureAwait(false);
                break;
            }
            catch (DbUpdateConcurrencyException) when (attempt == 1)
            {
                // The operator's own parallel requests both wrote the time of the last sign-in (the row is versioned): the second attempt, in a fresh unit of work, reads the winner's write and has nothing to write.
            }
        }

        if (result.KnownPrincipalId is { } known)
        {
            _cache.Set(key, known, result.PrincipalId is not null, version);
        }

        return result.PrincipalId;
    }

    // The first attempt can lose a race with the person's own parallel requests (one unique index decides who creates the principal); the second runs in a fresh unit of work and finds the winner.
    private async Task<SignInResult> ResolveAsync(Guid tenant, SignIn signIn)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var scope = _scopes.CreateAsyncScope();
            using var established = AmbientTenantContext.Use(tenant);
            try
            {
                // A tenant that does not exist gets no principals (the claim is the provider's, and a tenant is not a name anyone may invent).
                if (scope.ServiceProvider.GetService<ITenantDirectory>() is { } directory && await directory.FindByIdAsync(tenant, CancellationToken.None).ConfigureAwait(false) is null)
                {
                    return SignInResult.Refused;
                }

                return await scope.ServiceProvider.GetRequiredService<SignInResolver>().ResolveAsync(signIn, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception failure) when (attempt == 1 && failure is UniqueViolationException or DbUpdateConcurrencyException)
            {
                // Repeat in a new scope (a lost race for the unique index, or a parallel write of the time of the last sign-in to the versioned row).
            }
            catch (UniqueViolationException)
            {
                return SignInResult.Refused;
            }
        }
    }

    // A copy of the principal whose subject is the Eolent principal id, or has none when the person may not sign in.
    private static ClaimsPrincipal With(ClaimsPrincipal principal, Guid? principalId, string? providerSubject)
    {
        var identities = principal.Identities.Select(identity =>
        {
            var claims = identity.Claims.Where(static c => c.Type is not ("sub" or ProviderSubject)).ToList();
            if (principalId is { } id)
            {
                claims.Add(new Claim("sub", id.ToString("D", CultureInfo.InvariantCulture)));
                if (providerSubject is not null)
                {
                    claims.Add(new Claim(ProviderSubject, providerSubject));
                }
            }

            var produced = new ClaimsIdentity(claims, identity.AuthenticationType, identity.NameClaimType, identity.RoleClaimType);
            Produced.Add(produced, produced);
            return produced;
        }).ToList();
        return new ClaimsPrincipal(identities);
    }
}
