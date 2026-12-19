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
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Identity.Api;

/// <summary>
/// Turns the validated token of an external identity provider into the claims the kernel reads. The provider's <c>sub</c> is its own id for the person (ZITADEL: a number), not an Eolent principal id, so this
/// replaces it with the id of the principal in the tenant that the token's tenant claim names (the original is kept as <c>idp_sub</c>). A person with no principal, a disabled one, a token with no tenant claim or
/// a tenant claim that is not a UUID, and an agent token get <b>no</b> <c>sub</c>, which the kernel answers with 401. Tokens of an issuer listed under <c>Identity:Issuers</c> (tests and conformance runs)
/// already carry the principal id and pass as they are. Every refusal writes <b>one</b> Information line with the reason code (<see cref="SignInRefusal"/>), the issuer, the tenant and the user id where there is one, and never an
/// address, subject, name or token; the answer of the API is the same plain 401 as before. The line is written per request that is refused (a disabled person is also answered from the cache for <c>Identity:PrincipalCacheDuration</c>, and the line is written for those too). The tenant must be established for the database work, so it is set from the tenant claim for the length of the lookup.
/// </summary>
public sealed partial class IdentitySignInTransformation : IClaimsTransformation
{
    /// <summary>The claim that keeps the provider's own subject.</summary>
    public const string ProviderSubject = "idp_sub";

    // The identities this transformation produced. A claim in the token could not say "already mapped" (the provider can put any claim into a token), so the mark lives here, on the server, and cannot be forged.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ClaimsIdentity, object> Produced = [];

    private readonly IServiceScopeFactory _scopes;
    private readonly IdentityOptions _options;
    private readonly PrincipalCache _cache;
    private readonly GroupRoleReconciler? _groupRoles;
    private readonly IGroupMappingRecorder? _recorder;
    private readonly IHttpContextAccessor? _http;
    private readonly Guid? _builtInTenant;
    private readonly ILogger _logger;

    /// <summary>
    /// Creates the transformation. In a single deployment (<paramref name="tenancy"/>, hub ADR 0017) there are no host operators: a token without a tenant claim belongs to a user of the built-in tenant.
    /// </summary>
    public IdentitySignInTransformation(IServiceScopeFactory scopes, IdentityOptions options, PrincipalCache cache, GroupRoleReconciler? groupRoles = null, IHttpContextAccessor? http = null, ITenancyMode? tenancy = null, IGroupMappingRecorder? recorder = null, ILogger<IdentitySignInTransformation>? logger = null)
    {
        _logger = logger ?? NullLogger<IdentitySignInTransformation>.Instance;
        _builtInTenant = tenancy is { Mode: TenancyMode.SingleTenant } ? tenancy.BuiltInTenantId : null;
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(cache);
        _scopes = scopes;
        _options = options;
        _cache = cache;
        _groupRoles = groupRoles;
        _recorder = recorder;
        _http = http;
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

        // The groups of the token (hub spec/tokens.md): read only while assignments from groups are on. Present but not an array of strings, without an iat, or in a token that lives too long: refused.
        var groups = TokenGroups.Absent;
        if (_groupRoles?.Enabled == true)
        {
            groups = TokenGroups.Read(principal, _http?.HttpContext?.Request.Headers.Authorization.ToString(), names.Groups, _options.GroupRoles.MaxTokenLifetime);
            if (groups.Refused)
            {
                Refused(SignInRefusal.GroupsRefused, principal.FindFirst(names.Issuer)?.Value, ParseTenant(principal.FindFirst(names.Tenant)?.Value ?? _builtInTenant?.ToString()), null);
                return With(principal, null, principal.FindFirst(names.Subject)?.Value);
            }

            // The report of the mapping counts what tokens carried: the groups, or the lack of the claim. Agents are never given roles from groups and are left out.
            if (principal.FindFirst("principal_type")?.Value != "agent")
            {
                _recorder?.RecordToken(groups.Names);
            }
        }

        var issuer = principal.FindFirst(names.Issuer)?.Value;
        if (issuer is not null && _options.Issuers.Any(i => i.SubjectIsPrincipalId && string.Equals(i.Issuer, issuer, StringComparison.Ordinal)))
        {
            // Tokens whose subject is the principal id (tests, samples) are reconciled like the others: a user of a tenant, or a host operator when there is no tenant claim.
            var ownTenantText = principal.FindFirst(names.Tenant)?.Value ?? _builtInTenant?.ToString();
            if (Guid.TryParse(principal.FindFirst(names.Subject)?.Value, out var ownId))
            {
                if (ownTenantText is null)
                {
                    await ReconcileOperatorAsync(ownId, groups).ConfigureAwait(false);
                }
                else if (Guid.TryParse(ownTenantText, out var ownTenant))
                {
                    await ReconcileAsync(ownTenant, ownId, groups).ConfigureAwait(false);
                }
            }

            return principal;
        }

        var subject = principal.FindFirst(names.Subject)?.Value;
        // A single deployment has no host operators: a token without a tenant claim is a user's of the built-in tenant. One that names another tenant is refused below (no such tenant in the directory).
        var tenantText = principal.FindFirst(names.Tenant)?.Value ?? _builtInTenant?.ToString();
        if (issuer is null || string.IsNullOrEmpty(subject) || principal.FindFirst("principal_type")?.Value == "agent")
        {
            Refused(principal.FindFirst("principal_type")?.Value == "agent" ? SignInRefusal.AgentToken : SignInRefusal.NoSubject, issuer, ParseTenant(tenantText), null);
            return With(principal, null, subject);
        }

        // A token with no tenant claim is a host operator's; one with a tenant claim that is not a UUID is broken and fails closed (it must never be read as a host operator's).
        if (tenantText is null)
        {
            var resolved = await ResolveOperatorAsync(issuer, subject).ConfigureAwait(false);
            if (resolved.PrincipalId is { } found)
            {
                await ReconcileOperatorAsync(found, groups).ConfigureAwait(false);
            }
            else
            {
                Refused(resolved.Reason ?? SignInRefusal.NoTenantClaimNoHostOperator, issuer, null, resolved.KnownPrincipalId);
            }

            return With(principal, resolved.PrincipalId, subject);
        }

        if (!Guid.TryParse(tenantText, out var tenant))
        {
            Refused(SignInRefusal.TenantClaimInvalid, issuer, null, null);
            return With(principal, null, subject);
        }

        var key = PrincipalCache.Key(tenant, issuer, subject);
        Guid? principalId;
        if (_cache.TryGet(key) is { } cached)
        {
            principalId = cached.MaySignIn ? cached.PrincipalId : null;
            if (principalId is null)
            {
                // The cache keeps only a person who exists and may not sign in: a disabled one.
                Refused(SignInRefusal.UserDisabled, issuer, tenant, cached.PrincipalId);
            }
        }
        else
        {
            var version = _cache.Version;
            var signIn = new SignIn(issuer, subject, principal.FindFirst(names.Email)?.Value, string.Equals(principal.FindFirst(names.EmailVerified)?.Value, "true", StringComparison.OrdinalIgnoreCase), principal.FindFirst(names.Name)?.Value);
            var result = await ResolveAsync(tenant, signIn).ConfigureAwait(false);
            if (result.Moved && result.KnownPrincipalId is { } movedId)
            {
                // The person's binding changed: what this instance remembers under the old issuer goes (and the entry below is not written for the version read before).
                _cache.Invalidate(movedId);
            }

            if (result.KnownPrincipalId is { } known)
            {
                _cache.Set(key, known, result.PrincipalId is not null, version);
            }

            principalId = result.PrincipalId;
            if (principalId is null)
            {
                Refused(result.Reason ?? "unspecified", issuer, tenant, result.KnownPrincipalId);
            }
        }

        if (principalId is { } user)
        {
            await ReconcileAsync(tenant, user, groups).ConfigureAwait(false);
        }

        return With(principal, principalId, subject);
    }

    // Assignments from groups: only a token that has the groups claim is reconciled; one without it changes nothing.
    private Task ReconcileAsync(Guid tenant, Guid user, TokenGroups groups)
        => _groupRoles is not null && groups.Names is { } names && groups.IssuedAt is { } issuedAt ? _groupRoles.ReconcileAsync(tenant, user, names, issuedAt) : Task.CompletedTask;

    // Host roles from groups come only from a host operator's token (no tenant claim).
    private Task ReconcileOperatorAsync(Guid operatorId, TokenGroups groups)
        => _groupRoles is not null && groups.Names is { } names && groups.IssuedAt is { } issuedAt ? _groupRoles.ReconcileOperatorAsync(operatorId, names, issuedAt) : Task.CompletedTask;

    // A host operator is bound to no tenant: the lookup needs none.
    private async Task<SignInResult> ResolveOperatorAsync(string issuer, string subject)
    {
        var key = PrincipalCache.Key(Guid.Empty, issuer, subject);
        if (_cache.TryGet(key) is { } cached)
        {
            return cached.MaySignIn ? new SignInResult(cached.PrincipalId, cached.PrincipalId) : SignInResult.Refuse(SignInRefusal.UserDisabled, cached.PrincipalId);
        }

        var version = _cache.Version;
        await using var scope = _scopes.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<HostService>().ResolveOperatorAsync(issuer, subject, CancellationToken.None).ConfigureAwait(false);
        if (result.KnownPrincipalId is { } known)
        {
            _cache.Set(key, known, result.PrincipalId is not null, version);
        }

        return result;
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
                    return SignInResult.Refuse(SignInRefusal.UnknownTenant);
                }

                return await scope.ServiceProvider.GetRequiredService<SignInResolver>().ResolveAsync(signIn, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is UniqueViolationException or Eolent.Kernel.Errors.ConcurrencyConflictException && attempt == 1)
            {
                // Repeat in a new scope: the winner is found by the pair. Two first requests that move or bind the same row meet the row's version, not the index.
            }
            catch (Exception failure) when (failure is UniqueViolationException or Eolent.Kernel.Errors.ConcurrencyConflictException)
            {
                return SignInResult.Refuse(SignInRefusal.ConcurrentConflict);
            }
        }
    }

    private static Guid? ParseTenant(string? text) => Guid.TryParse(text, out var parsed) ? parsed : null;

    // The one line of a refusal: a reason code, the issuer (the provider's, validated by the host's authentication), the tenant and the user id. No address, subject, name or token.
    private void Refused(string reason, string? issuer, Guid? tenantId, Guid? userId) => LogRefused(_logger, reason, issuer, tenantId, userId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sign-in refused: reason {Reason}, issuer {Issuer}, tenant {TenantId}, user {UserId}")]
    private static partial void LogRefused(ILogger logger, string reason, string? issuer, Guid? tenantId, Guid? userId);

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
