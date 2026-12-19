using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Contracts;
using Eolent.Identity.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;

namespace Eolent.Identity.Application;

/// <summary>A person's sign-in as the identity provider's token states it.</summary>
/// <param name="Issuer">The issuer of the token.</param>
/// <param name="Subject">The provider's own id of the person.</param>
/// <param name="Email">The e-mail address, or null.</param>
/// <param name="EmailVerified">Whether the provider verified the address.</param>
/// <param name="DisplayName">The display name, or null.</param>
public sealed record SignIn(string Issuer, string Subject, string? Email, bool EmailVerified, string? DisplayName);

/// <summary>What <see cref="SignInResolver.ResolveAsync"/> found.</summary>
/// <param name="PrincipalId">The Eolent principal id when the person may sign in, otherwise null.</param>
/// <param name="KnownPrincipalId">The id of the principal that exists for this person even when it may not sign in (disabled), for the cache.</param>
/// <param name="Moved">The person was moved from the former issuer by this sign-in (the cache forgets the old binding).</param>
/// <param name="Reason">One of the <see cref="SignInRefusal"/> codes when the sign-in is refused and the resolver can say why; the transformation logs it. It never reaches the caller of the API.</param>
public sealed record SignInResult(Guid? PrincipalId, Guid? KnownPrincipalId = null, bool Moved = false, string? Reason = null)
{
    /// <summary>The person has no way in.</summary>
    public static SignInResult Refused { get; } = new((Guid?)null);

    /// <summary>The person has no way in, for the stated reason (a <see cref="SignInRefusal"/> code); <paramref name="knownPrincipalId"/> is the principal that exists but may not sign in, for the cache.</summary>
    public static SignInResult Refuse(string reason, Guid? knownPrincipalId = null) => new((Guid?)null, knownPrincipalId, false, reason);
}

/// <summary>
/// The reasons for which a sign-in is refused, as the code tells them apart. Each is a stable code written to the log (never to the response): an operator finds the code in docs/identity-sign-in-problems or the module's AGENTS.md.
/// The log line carries no address, subject, token or name.
/// </summary>
public static class SignInRefusal
{
    /// <summary>The token has no issuer or no subject.</summary>
    public const string NoSubject = "no_subject";

    /// <summary>The token is an agent's: agents never sign in through the person's mapping.</summary>
    public const string AgentToken = "agent_token";

    /// <summary>The token has no tenant claim and the deployment is not a single one, and no host operator is bound to its issuer and subject.</summary>
    public const string NoTenantClaimNoHostOperator = "no_tenant_claim_no_host_operator";

    /// <summary>The token's tenant claim is not a UUID.</summary>
    public const string TenantClaimInvalid = "tenant_claim_invalid";

    /// <summary>The tenant that the token names does not exist in the tenant directory.</summary>
    public const string UnknownTenant = "unknown_tenant";

    /// <summary>The token's groups claim is refused (not an array of strings, no iat, or too long lived).</summary>
    public const string GroupsRefused = "groups_refused";

    /// <summary>The issuer or the subject is longer than the module stores.</summary>
    public const string IdentifierTooLong = "identifier_too_long";

    /// <summary>The user (or host operator) bound to the token's issuer and subject, or holding the token's address, is disabled.</summary>
    public const string UserDisabled = "user_disabled";

    /// <summary>The token carries no address (or one the module cannot use), so no invitation can match, and the tenant does not auto-provision.</summary>
    public const string NoAddress = "no_address";

    /// <summary>The token's address is not verified, so no invitation may bind, and the tenant does not auto-provision.</summary>
    public const string AddressNotVerified = "address_not_verified";

    /// <summary>No user is bound to the token's issuer and subject, there is no invitation for its verified address, and the tenant does not auto-provision.</summary>
    public const string NoUserNoInvitation = "no_user_no_invitation";

    /// <summary>The user of the token's verified address is bound to another issuer (neither the token's nor, while the former-issuer rule is on, the former one).</summary>
    public const string BoundToOtherIssuer = "bound_to_other_issuer";

    /// <summary>The user of the token's verified address is bound to the token's own issuer, with another subject.</summary>
    public const string BoundToOtherSubject = "bound_to_other_subject";

    /// <summary>The user is bound to the former issuer but the rule's <c>Until</c> has passed.</summary>
    public const string FormerIssuerUntilPassed = "former_issuer_until_passed";

    /// <summary>The former-issuer rule is on and the user is bound to the former issuer, but the user is not active.</summary>
    public const string FormerIssuerUserNotActive = "former_issuer_user_not_active";

    /// <summary>The former-issuer rule is on, but the token's address is not this user's (or the user's address is made up).</summary>
    public const string FormerIssuerAddressNotUsers = "former_issuer_address_not_users";

    /// <summary>The former-issuer rule is on, but the user holds the administrator role and the address is not listed.</summary>
    public const string FormerIssuerAdministratorNotListed = "former_issuer_administrator_not_listed";

    /// <summary>The address that the new user would hold belongs to another user (or to an invitation that cannot be bound).</summary>
    public const string AddressTaken = "address_taken";

    /// <summary>The tenant's auto-provisioning limit per minute is used up.</summary>
    public const string AutoProvisionLimit = "auto_provision_limit";

    /// <summary>The first request of a new person lost a race and the repeat lost too.</summary>
    public const string ConcurrentConflict = "concurrent_conflict";
}

/// <summary>Remembers which principal a token belongs to, per instance, and forgets it when the principal changes on this instance.</summary>
public interface IPrincipalCache
{
    /// <summary>Drops what is remembered about the principal.</summary>
    void Invalidate(Guid principalId);
}

/// <summary>Does nothing: the cache of a host that has no sign-in mapping.</summary>
public sealed class NoPrincipalCache : IPrincipalCache
{
    /// <inheritdoc />
    public void Invalidate(Guid principalId)
    {
    }
}

/// <summary>Limits how many principals auto-provisioning creates per tenant per minute, in memory, per instance.</summary>
public sealed class AutoProvisionLimiter
{
    private readonly ConcurrentDictionary<Guid, (long Minute, int Count)> _counts = new();
    private readonly IdentityOptions _options;
    private readonly TimeProvider _time;

    /// <summary>Creates the limiter.</summary>
    public AutoProvisionLimiter(IdentityOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _options = options;
        _time = time;
    }

    /// <summary>Counts one more creation for the tenant and tells whether it is within the limit.</summary>
    public bool TryAcquire(Guid tenantId)
    {
        var minute = _time.GetUtcNow().ToUnixTimeSeconds() / 60;
        var limit = _options.AutoProvisionLimitPerMinute;
        var updated = _counts.AddOrUpdate(tenantId, (minute, 1), (_, old) => old.Minute == minute ? (minute, old.Count + 1) : (minute, 1));
        return updated.Count <= limit;
    }
}

/// <summary>
/// Maps a person who signed in at the identity provider to a principal of Eolent, inside the tenant that is current (the caller sets the tenant context from the token's tenant claim). In this order:
/// the principal already bound to the issuer and subject (refused when disabled); otherwise an invitation with the person's verified e-mail address, which is bound; otherwise, when the tenant allows it,
/// a new user with no role. An address that is not verified never binds an invitation. A unique-index conflict (the same person's first requests arrive together) throws
/// <see cref="UniqueViolationException"/> for the caller to repeat in a fresh unit of work, where the winner is found by the first rule.
/// </summary>
public class SignInResolver
{
    private readonly IIdentityStore _store;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly IOutbox _outbox;
    private readonly IdentityOptions _options;
    private readonly AutoProvisionLimiter _limiter;
    private readonly Eolent.Kernel.Tenants.ITenantContext _tenant;
    private readonly IAuditTrail? _audit;

    /// <summary>Creates the resolver.</summary>
    public SignInResolver(IIdentityStore store, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, IOutbox outbox, IdentityOptions options, AutoProvisionLimiter limiter, Eolent.Kernel.Tenants.ITenantContext tenant, IAuditTrail? audit = null)
    {
        _audit = audit;
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(limiter);
        ArgumentNullException.ThrowIfNull(tenant);
        _store = store;
        _unit = unit;
        _ids = ids;
        _time = time;
        _outbox = outbox;
        _options = options;
        _limiter = limiter;
        _tenant = tenant;
    }

    /// <summary>Resolves the sign-in; see the type's description.</summary>
    public virtual async Task<SignInResult> ResolveAsync(SignIn signIn, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(signIn);
        var now = _time.GetUtcNow();
        var email = string.IsNullOrWhiteSpace(signIn.Email) || signIn.Email.Trim().Length > IdentityLimits.EmailLength ? null : signIn.Email.Trim().ToLowerInvariant();
        if (signIn.Issuer.Length > IdentityLimits.IssuerLength || signIn.Subject.Length > IdentityLimits.SubjectLength)
        {
            // Longer than the columns: no principal could be stored for it (and the placeholder address is made of the subject).
            return SignInResult.Refuse(SignInRefusal.IdentifierTooLong);
        }

        var bound = await _store.FindPrincipalBySubjectAsync(signIn.Issuer, signIn.Subject, cancellationToken).ConfigureAwait(false);
        if (bound is not null)
        {
            if (bound.Status == PrincipalStatus.Disabled)
            {
                return SignInResult.Refuse(SignInRefusal.UserDisabled, bound.Id);
            }

            var merged = await MergeInvitationAsync(bound, email, signIn.EmailVerified, now, cancellationToken).ConfigureAwait(false);
            var seen = bound.LastSeenAt is null || now - bound.LastSeenAt >= _options.LastSeenInterval;
            if (seen)
            {
                bound.LastSeenAt = now;
            }

            if (merged)
            {
                await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (seen)
            {
                // Only the time of the last sign-in changes: the person's parallel requests may write it together, and the one that loses is not an error.
                if (await _store.TrySaveLastSeenAsync(bound.Id, cancellationToken).ConfigureAwait(false) == PrincipalStatus.Disabled)
                {
                    // A parallel request disabled the person while this one wrote: the stored row is the truth, not the entity this request read.
                    return SignInResult.Refuse(SignInRefusal.UserDisabled, bound.Id);
                }
            }

            return new SignInResult(bound.Id, bound.Id);
        }

        // An invitation is bound only by an address that the provider verified: otherwise anybody could take an invitation by registering its address.
        if (email is not null && signIn.EmailVerified)
        {
            var invited = await _store.FindPrincipalByEmailAsync(email, cancellationToken).ConfigureAwait(false);
            if (invited is not null)
            {
                if (invited.Subject is not null && string.Equals(invited.Issuer, signIn.Issuer, StringComparison.Ordinal) && string.Equals(invited.Subject, signIn.Subject, StringComparison.Ordinal))
                {
                    // Another request of the same person bound (or moved) this row between the lookup by the pair and this lookup by the address: it is that person.
                    return invited.Status == PrincipalStatus.Disabled ? SignInResult.Refuse(SignInRefusal.UserDisabled, invited.Id) : new SignInResult(invited.Id, invited.Id);
                }

                if (invited.Subject is not null)
                {
                    var attempt = await TryMoveAsync(invited, signIn, email, now, cancellationToken).ConfigureAwait(false);
                    if (attempt.Moved is { } moved)
                    {
                        return moved;
                    }

                    // The address belongs to a person who is bound already (another account) or disabled: no second way in. Only a disabled one is remembered by the cache.
                    return SignInResult.Refuse(attempt.Refusal!, invited.Status == PrincipalStatus.Disabled ? invited.Id : null);
                }

                if (invited.Status != PrincipalStatus.Invited)
                {
                    // An unbound row that is not an invitation: disabled, or no way in either.
                    return invited.Status == PrincipalStatus.Disabled ? SignInResult.Refuse(SignInRefusal.UserDisabled, invited.Id) : SignInResult.Refuse(SignInRefusal.AddressTaken);
                }

                invited.Issuer = signIn.Issuer;
                invited.Subject = signIn.Subject;
                invited.Status = PrincipalStatus.Active;
                invited.DisplayName ??= Clean(signIn.DisplayName);
                invited.LastSeenAt = now;
                invited.UpdatedAt = now;
                _outbox.Publish(IdentityEvents.UserActivated, new UserEventData(invited.Id), invited.Id.ToString());
                await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new SignInResult(invited.Id, invited.Id);
            }
        }

        if (!_options.AutoProvision || _tenant.CurrentTenantId is not { } tenant)
        {
            // No user and no invitation could be bound: say what the token lacked.
            return SignInResult.Refuse(email is null ? SignInRefusal.NoAddress : !signIn.EmailVerified ? SignInRefusal.AddressNotVerified : SignInRefusal.NoUserNoInvitation);
        }

        // Only a verified address is a real one. An address the provider did not verify would take it from the person it belongs to (an administrator could not invite it, and its owner could not bind it later), so
        // such a person, like one with no address, gets a placeholder that cannot collide with a real address (".invalid" is reserved). A verified address that somebody else holds: no way in.
        var address = email is not null && signIn.EmailVerified ? email : PlaceholderAddress(signIn.Issuer, signIn.Subject);
        if (await _store.FindPrincipalByEmailAsync(address, cancellationToken).ConfigureAwait(false) is not null)
        {
            return SignInResult.Refuse(SignInRefusal.AddressTaken);
        }

        // The budget is spent where a principal is about to be created, not on a sign-in that is refused for its address.
        if (!_limiter.TryAcquire(tenant))
        {
            return SignInResult.Refuse(SignInRefusal.AutoProvisionLimit);
        }

        var principal = new Principal
        {
            Id = _ids.NewId(),
            Issuer = signIn.Issuer,
            Subject = signIn.Subject,
            Email = address,
            DisplayName = Clean(signIn.DisplayName),
            Status = PrincipalStatus.Active,
            Source = PrincipalSources.AutoProvisioned,
            LastSeenAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _store.AddPrincipal(principal);
        _outbox.Publish(IdentityEvents.UserActivated, new UserEventData(principal.Id), principal.Id.ToString());
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new SignInResult(principal.Id, principal.Id);
    }

    // The former-issuer rule (hub ADR 0037, spec/tokens.md section 5b). Conditions 1 (nobody of the tenant is bound to the token's pair) and 2 (the token's verified address is this user's) hold when this is called.
    // The others: the user is active and bound to exactly the former issuer, the time is before Until, and a tenant administrator's address is listed. A user whose stored address is made up (".invalid") has no
    // address to compare. The token's own issuer must not be the former one: that would be a new subject at the same issuer, not a move. Returns the move, or the reason it did not happen.
    private async Task<(SignInResult? Moved, string? Refusal)> TryMoveAsync(Principal user, SignIn signIn, string? email, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var rule = _options.FormerIssuer;

        // The reason when the rule does not decide: the row is disabled, or it is bound to another sign-in.
        var otherwise = user.Status == PrincipalStatus.Disabled ? SignInRefusal.UserDisabled : string.Equals(user.Issuer, signIn.Issuer, StringComparison.Ordinal) ? SignInRefusal.BoundToOtherSubject : SignInRefusal.BoundToOtherIssuer;
        if (email is null || user.Subject is null || !rule.IsFormer(user.Issuer) || rule.IsFormer(signIn.Issuer))
        {
            return (null, otherwise);
        }

        // The user is bound to exactly the former issuer and the token comes from another one: the rule is the one that says no, and which of its conditions failed.
        if (!rule.IsOn(now))
        {
            return (null, rule.UntilUtc is null ? otherwise : SignInRefusal.FormerIssuerUntilPassed);
        }

        if (user.Status != PrincipalStatus.Active)
        {
            return (null, SignInRefusal.FormerIssuerUserNotActive);
        }

        if (!string.Equals(user.Email, email, StringComparison.Ordinal) || user.Email.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase))
        {
            return (null, SignInRefusal.FormerIssuerAddressNotUsers);
        }

        // Condition 5 looks at the roles the user had before this token.
        var admin = await _store.GetAdministratorRoleAsync(cancellationToken).ConfigureAwait(false);
        if (admin is not null && !rule.IsListed(email)
            && (await _store.GetAssignmentsOfPrincipalAsync(user.Id, cancellationToken).ConfigureAwait(false)).Any(a => a.RoleId == admin.Id))
        {
            return (null, SignInRefusal.FormerIssuerAdministratorNotListed);
        }

        var (oldIssuer, oldSubject) = (user.Issuer, user.Subject);
        user.Issuer = signIn.Issuer;
        user.Subject = signIn.Subject;
        user.LastSeenAt = now;
        user.UpdatedAt = now;
        _outbox.Publish(IdentityEvents.UserMoved, new UserEventData(user.Id), user.Id.ToString());

        // The automatic entry of the change keeps the user's own properties; this one names the old and the new binding and the address that matched, so the log shows what moved.
        _audit?.RecordUpdate("identity", "Principal", user.Id.ToString(), BindingChanges(oldIssuer, oldSubject, user.Issuer, user.Subject, email, email));
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (new SignInResult(user.Id, user.Id, Moved: true), null);
    }

    /// <summary>The change set of the explicit audit entry of a move or a reset: the issuer and subject and the address, old and new.</summary>
    public static IReadOnlyList<AuditChange> BindingChanges(string? oldIssuer, string? oldSubject, string? newIssuer, string? newSubject, string oldEmail, string newEmail)
    {
        static System.Text.Json.Nodes.JsonNode? Node(string? text) => text is null ? null : System.Text.Json.Nodes.JsonValue.Create(text);
        var changes = new List<AuditChange>();

        // A binding that was already empty records no removal.
        if (oldIssuer is not null || newIssuer is not null)
        {
            changes.Add(newIssuer is null ? AuditChange.Removed("/issuer", Node(oldIssuer)) : AuditChange.Changed("/issuer", Node(oldIssuer), Node(newIssuer)));
        }

        if (oldSubject is not null || newSubject is not null)
        {
            changes.Add(newSubject is null ? AuditChange.Removed("/subject", Node(oldSubject)) : AuditChange.Changed("/subject", Node(oldSubject), Node(newSubject)));
        }

        changes.Add(AuditChange.Changed("/email", Node(oldEmail), Node(newEmail)));
        return changes;
    }

    // The person signed in as an auto-provisioned user while an administrator's invitation for the same verified address was waiting (the two raced): the invitation's roles go to the principal and the
    // invitation is retired, so nothing an administrator decided is lost. Returns whether anything changed.
    private async Task<bool> MergeInvitationAsync(Principal principal, string? email, bool verified, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (principal.Source != PrincipalSources.AutoProvisioned || email is null || !verified || email == principal.Email)
        {
            return false;
        }

        var invited = await _store.FindPrincipalByEmailAsync(email, cancellationToken).ConfigureAwait(false);
        if (invited is null || invited.Id == principal.Id || invited.Status != PrincipalStatus.Invited || invited.Subject is not null)
        {
            return false;
        }

        var held = (await _store.GetAssignmentsOfPrincipalAsync(principal.Id, cancellationToken).ConfigureAwait(false)).Select(static a => a.RoleId).ToHashSet();
        foreach (var assignment in await _store.GetAssignmentsOfPrincipalAsync(invited.Id, cancellationToken).ConfigureAwait(false))
        {
            _store.RemoveAssignment(assignment);
            if (held.Add(assignment.RoleId))
            {
                _store.AddAssignment(new RoleAssignment { Id = _ids.NewId(), PrincipalId = principal.Id, RoleId = assignment.RoleId, CreatedAt = now });
            }
        }

        // The invitation is retired, not deleted (another module may hold its id): it is disabled and gives its address up, and this is written first. Two rows may not hold the address at once, and the order in which
        // one unit of work writes its rows is not defined, so the person takes the address in a second unit.
        invited.Status = PrincipalStatus.Disabled;
        invited.Email = invited.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture) + "@merged.invalid";
        invited.UpdatedAt = now;
        _outbox.Publish(IdentityEvents.UserDisabled, new UserEventData(invited.Id), invited.Id.ToString());
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);

        principal.Email = email;
        principal.Source = PrincipalSources.Invited;
        principal.UpdatedAt = now;
        _outbox.Publish(IdentityEvents.UserActivated, new UserEventData(principal.Id), principal.Id.ToString());
        return true;
    }

    /// <summary>
    /// The address of a person who has no verified one: a hash of the issuer and the subject (both compared exactly, as providers do), so two people of one tenant never get the same and it cannot be
    /// mistaken for a real address (".invalid" is reserved).
    /// </summary>
    public static string PlaceholderAddress(string issuer, string subject)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(subject);
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(issuer + "\n" + subject));
        return Convert.ToHexString(hash).ToLowerInvariant() + "@no-email.invalid";
    }

    private static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();
        return trimmed.Length <= IdentityLimits.DisplayNameLength ? trimmed : trimmed[..IdentityLimits.DisplayNameLength];
    }
}
