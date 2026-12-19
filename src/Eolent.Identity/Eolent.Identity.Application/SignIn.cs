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
public sealed record SignInResult(Guid? PrincipalId, Guid? KnownPrincipalId = null, bool Moved = false)
{
    /// <summary>The person has no way in.</summary>
    public static SignInResult Refused { get; } = new((Guid?)null);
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
            return SignInResult.Refused;
        }

        var bound = await _store.FindPrincipalBySubjectAsync(signIn.Issuer, signIn.Subject, cancellationToken).ConfigureAwait(false);
        if (bound is not null)
        {
            if (bound.Status == PrincipalStatus.Disabled)
            {
                return new SignInResult(null, bound.Id);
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
                    return new SignInResult(null, bound.Id);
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
                    return invited.Status == PrincipalStatus.Disabled ? new SignInResult(null, invited.Id) : new SignInResult(invited.Id, invited.Id);
                }

                if (invited.Subject is not null && await TryMoveAsync(invited, signIn, email, now, cancellationToken).ConfigureAwait(false) is { } moved)
                {
                    return moved;
                }

                if (invited.Status != PrincipalStatus.Invited || invited.Subject is not null)
                {
                    // The address belongs to a person who is bound already (another account) or disabled: no second way in.
                    return invited.Status == PrincipalStatus.Disabled ? new SignInResult(null, invited.Id) : SignInResult.Refused;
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
            return SignInResult.Refused;
        }

        // Only a verified address is a real one. An address the provider did not verify would take it from the person it belongs to (an administrator could not invite it, and its owner could not bind it later), so
        // such a person, like one with no address, gets a placeholder that cannot collide with a real address (".invalid" is reserved). A verified address that somebody else holds: no way in.
        var address = email is not null && signIn.EmailVerified ? email : PlaceholderAddress(signIn.Issuer, signIn.Subject);
        if (await _store.FindPrincipalByEmailAsync(address, cancellationToken).ConfigureAwait(false) is not null)
        {
            return SignInResult.Refused;
        }

        // The budget is spent where a principal is about to be created, not on a sign-in that is refused for its address.
        if (!_limiter.TryAcquire(tenant))
        {
            return SignInResult.Refused;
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
    // address to compare. The token's own issuer must not be the former one: that would be a new subject at the same issuer, not a move. Returns null when the rule does not apply.
    private async Task<SignInResult?> TryMoveAsync(Principal user, SignIn signIn, string? email, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var rule = _options.FormerIssuer;
        if (email is null || !rule.IsOn(now) || user.Status != PrincipalStatus.Active || user.Subject is null || !rule.IsFormer(user.Issuer) || rule.IsFormer(signIn.Issuer)
            || !string.Equals(user.Email, email, StringComparison.Ordinal) || user.Email.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Condition 5 looks at the roles the user had before this token.
        var admin = await _store.GetAdministratorRoleAsync(cancellationToken).ConfigureAwait(false);
        if (admin is not null && !rule.IsListed(email)
            && (await _store.GetAssignmentsOfPrincipalAsync(user.Id, cancellationToken).ConfigureAwait(false)).Any(a => a.RoleId == admin.Id))
        {
            return null;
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
        return new SignInResult(user.Id, user.Id, Moved: true);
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
