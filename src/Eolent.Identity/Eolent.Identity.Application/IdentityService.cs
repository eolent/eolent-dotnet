using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Contracts;
using Eolent.Identity.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Validation;

namespace Eolent.Identity.Application;

/// <summary>The use cases of the identity module for users, roles, their permissions and their assignments. All of it happens in the current tenant.</summary>
public sealed class IdentityService : IPrincipalLookup, IPrincipalDirectory
{
    /// <summary>The module code of an e-mail address that a user of the tenant already has.</summary>
    public const string EmailTaken = "Identity.Users.EmailTaken";

    /// <summary>The module code of a role name that the tenant already has.</summary>
    public const string RoleNameTaken = "Identity.Roles.NameTaken";

    /// <summary>The module code of a change to a built-in role (the administrator role or Everyone), or of giving or taking away Everyone.</summary>
    public const string SystemRole = "Identity.Roles.SystemRole";

    /// <summary>The module code of a role that is still assigned.</summary>
    public const string RoleInUse = "Identity.Roles.InUse";

    /// <summary>The module code of a change that would leave the tenant without an administrator.</summary>
    public const string LastAdministrator = "Identity.Roles.LastAdministrator";

    /// <summary>The module code of a reset of the caller's own sign-in.</summary>
    public const string ResetSelf = "Identity.Users.ResetSelf";

    /// <summary>The module code of a reset of a disabled user.</summary>
    public const string ResetDisabled = "Identity.Users.ResetDisabled";

    private readonly IIdentityStore _store;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly IOutbox _outbox;
    private readonly IPermissionCatalog _catalog;
    private readonly IPrincipalCache _cache;
    private readonly IPermissionChecker _checker;
    private readonly ICallerAccessor _callers;
    private readonly IAuditTrail _audit;
    private readonly IdentityOptions? _options;

    // Grants come from an external source: an invitation that names roles would edit data that decides nothing (409 Eolent.ExternallyManaged).
    private readonly bool _rolesManagedExternally;

    /// <summary>Creates the service.</summary>
    public IdentityService(IIdentityStore store, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, IOutbox outbox, IPermissionCatalog catalog, IPrincipalCache cache, IPermissionChecker checker, ICallerAccessor callers, IAuditTrail audit, IdentityOptions? options = null)
    {
        _options = options;
        _rolesManagedExternally = options?.ExternalGrants.Enabled == true;
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(checker);
        ArgumentNullException.ThrowIfNull(callers);
        ArgumentNullException.ThrowIfNull(audit);
        _audit = audit;
        _store = store;
        _unit = unit;
        _ids = ids;
        _time = time;
        _outbox = outbox;
        _catalog = catalog;
        _cache = cache;
        _checker = checker;
        _callers = callers;
    }

    // ----- a grantor gives only what they hold (spec/permissions.md section 2, ADR 0011)

    /// <summary>Refuses with <c>403 Eolent.PermissionNotHeld</c> unless the current caller holds every one of <paramref name="permissions"/> (see <see cref="GrantGuard"/>).</summary>
    private Task RequireHeldAsync(IReadOnlyList<string> permissions, IReadOnlyList<string?>? pointers, CancellationToken cancellationToken)
        => GrantGuard.RequireHeldAsync(_checker, _callers, permissions, pointers, cancellationToken);

    /// <summary>The permissions that holding <paramref name="roles"/> gives (the administrator role: every tenant permission of the installed modules), in order, without duplicates.</summary>
    private async Task<IReadOnlyList<string>> PermissionsToGiveAsync(IReadOnlyCollection<Role> roles, CancellationToken cancellationToken)
    {
        var byRole = await PermissionsOfAsync(roles, cancellationToken).ConfigureAwait(false);
        return [.. byRole.Values.SelectMany(static p => p).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    // ----- users

    /// <summary>Invites a user: an `invited` principal with the address, and the roles named.</summary>
    public async Task<Principal> InviteAsync(InviteUser request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        new InviteUserValidator().Validate(request).ThrowIfInvalid();
        if (_rolesManagedExternally && request.RoleIds is { Count: > 0 })
        {
            throw EolentException.ExternallyManaged();
        }

        var email = request.Email.Trim().ToLowerInvariant();
        if (await _store.FindPrincipalByEmailAsync(email, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw EolentException.Of(EmailTaken, 409, ("email", email));
        }

        // The roles are looked up, and what they give is checked against the caller, before anything is staged: a role the caller may not give refuses the whole invitation.
        // The permissions of the roles that exist are checked before an unknown role id is reported, so that the refusal does not depend on an unknown id named beside a role the caller may not give.
        // This does not hide whether a role exists (a caller who may list roles sees them, and a single id gives 403 or 400 by whether the role exists); it only fixes which answer comes first.
        var roles = new List<Role>();
        var unknown = new HashSet<Guid>();
        foreach (var roleId in (request.RoleIds ?? []).Distinct())
        {
            if (await _store.GetRoleAsync(roleId, cancellationToken).ConfigureAwait(false) is { } found)
            {
                roles.Add(found);
            }
            else
            {
                unknown.Add(roleId);
            }
        }

        await RequireHeldAsync(await PermissionsToGiveAsync(roles, cancellationToken).ConfigureAwait(false), null, cancellationToken).ConfigureAwait(false);
        if (unknown.Count > 0)
        {
            throw new EolentValidationException([.. request.RoleIds!.Select(static (id, index) => (Id: id, Index: index))
                .Where(named => unknown.Contains(named.Id))
                .Select(static named => new ValidationItem("Eolent.Validation.UnknownValue", $"/roleIds/{named.Index.ToString(CultureInfo.InvariantCulture)}"))]);
        }

        var now = _time.GetUtcNow();
        var principal = new Principal { Id = _ids.NewId(), Email = email, DisplayName = Clean(request.DisplayName), Status = PrincipalStatus.Invited, Source = PrincipalSources.Invited, CreatedAt = now, UpdatedAt = now };
        _store.AddPrincipal(principal);
        foreach (var role in roles)
        {
            AddAssignment(principal.Id, role, now);
        }

        _outbox.Publish(IdentityEvents.UserInvited, new UserEventData(principal.Id), principal.Id.ToString());
        await CommitAsync(email, cancellationToken).ConfigureAwait(false);
        return principal;
    }

    /// <summary>One user of the tenant; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<Principal> GetUserAsync(Guid id, CancellationToken cancellationToken)
        => await _store.GetPrincipalAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>The users with these ids (the ones the tenant has), for lists that show who they are.</summary>
    public Task<IReadOnlyList<Principal>> GetUsersAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) => _store.GetPrincipalsAsync(ids, cancellationToken);

    /// <summary>The ids of the roles each of these principals holds.</summary>
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> RoleIdsOfAsync(IReadOnlyCollection<Guid> principalIds, CancellationToken cancellationToken)
    {
        var assignments = await _store.GetAssignmentsOfPrincipalsAsync(principalIds, cancellationToken).ConfigureAwait(false);
        return assignments.GroupBy(static a => a.PrincipalId).ToDictionary(static g => g.Key, static g => (IReadOnlyList<Guid>)[.. g.Select(static a => a.RoleId).Order()]);
    }

    /// <summary>A page of users.</summary>
    public Task<PrincipalPage> ListUsersAsync(int limit, IdentityPosition? after, IReadOnlyCollection<PrincipalStatus> statuses, string? text, CancellationToken cancellationToken)
        => _store.ListPrincipalsAsync(limit, after, statuses, text, cancellationToken);

    /// <summary>A page of users with the filter <c>awaitingMove</c> (the one of <see cref="AwaitingMoveFilterFor"/>).</summary>
    public Task<PrincipalPage> ListUsersAsync(int limit, IdentityPosition? after, IReadOnlyCollection<PrincipalStatus> statuses, string? text, AwaitingMoveFilter? awaitingMove, CancellationToken cancellationToken)
        => _store.ListPrincipalsAsync(limit, after, statuses, text, awaitingMove, cancellationToken);

    /// <summary>How many users match, with the filter <c>awaitingMove</c>.</summary>
    public Task<int> CountUsersAsync(IReadOnlyCollection<PrincipalStatus> statuses, string? text, AwaitingMoveFilter? awaitingMove, CancellationToken cancellationToken)
        => _store.CountPrincipalsAsync(statuses, text, awaitingMove, cancellationToken);

    /// <summary>The filter for <c>filter[awaitingMove]=<paramref name="wanted"/></c>: the former issuer is named only while the rule is on.</summary>
    public AwaitingMoveFilter AwaitingMoveFilterFor(bool wanted)
        => new(wanted, _options?.FormerIssuer.IsOn(_time.GetUtcNow()) == true ? _options.FormerIssuer.Issuer : null);

    /// <summary>Whether the user is still bound to the former issuer while the rule is on (hub ADR 0037, plan section 7): the person who has not moved yet.</summary>
    public bool AwaitingMove(Principal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return _options?.FormerIssuer is { } rule && rule.IsOn(_time.GetUtcNow()) && rule.IsFormer(user.Issuer);
    }

    /// <summary>How many users match.</summary>
    public Task<int> CountUsersAsync(IReadOnlyCollection<PrincipalStatus> statuses, string? text, CancellationToken cancellationToken) => _store.CountPrincipalsAsync(statuses, text, cancellationToken);

    /// <summary>Changes a user's display name. The caller has checked the version.</summary>
    public async Task UpdateUserAsync(Principal user, UpdateUser change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(change);
        new UpdateUserValidator().Validate(change).ThrowIfInvalid();
        if (change.DisplayName is null)
        {
            return;
        }

        user.DisplayName = Clean(change.DisplayName);
        user.UpdatedAt = _time.GetUtcNow();
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Disables a user: it can no longer sign in. The last administrator cannot be disabled. Disabling a disabled user changes nothing. The check and the change run in one serialisable transaction, so two requests
    /// that disable two different administrators cannot both pass the check.
    /// </summary>
    public async Task<Principal> DisableAsync(Guid userId, CancellationToken cancellationToken)
    {
        var disabled = await _unit.ExecuteSerializableAsync(
            async token =>
            {
                var user = await GetUserAsync(userId, token).ConfigureAwait(false);
                await DisableCoreAsync(user, token).ConfigureAwait(false);
                return user;
            },
            cancellationToken).ConfigureAwait(false);
        _cache.Invalidate(disabled.Id);
        return disabled;
    }

    private async Task DisableCoreAsync(Principal user, CancellationToken cancellationToken)
    {
        if (user.Status == PrincipalStatus.Disabled)
        {
            return;
        }

        var admin = await _store.GetAdministratorRoleAsync(cancellationToken).ConfigureAwait(false);
        if (admin is not null && (await _store.GetAssignmentsOfPrincipalAsync(user.Id, cancellationToken).ConfigureAwait(false)).Any(a => a.RoleId == admin.Id))
        {
            await EnsureAnotherAdministratorAsync(user, admin, cancellationToken).ConfigureAwait(false);
        }

        user.Status = PrincipalStatus.Disabled;
        user.UpdatedAt = _time.GetUtcNow();
        _outbox.Publish(IdentityEvents.UserDisabled, new UserEventData(user.Id), user.Id.ToString());
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Enables a disabled user: active when it has signed in before, invited otherwise. Enabling an enabled user changes nothing.</summary>
    public async Task EnableAsync(Principal user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (user.Status != PrincipalStatus.Disabled)
        {
            return;
        }

        user.Status = user.Subject is null ? PrincipalStatus.Invited : PrincipalStatus.Active;
        user.UpdatedAt = _time.GetUtcNow();
        _outbox.Publish(IdentityEvents.UserEnabled, new UserEventData(user.Id), user.Id.ToString());
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        _cache.Invalidate(user.Id);
    }

    /// <summary>
    /// Takes the user's issuer and subject away and invites the user again (hub ADR 0037, plan change-of-issuer section 4): the same id, the same roles, status <c>invited</c>, with a new address when one is given. It
    /// can hand a person's access to somebody else, so it is guarded like a grant: the caller holds every permission the user's roles give (<c>403 Eolent.PermissionNotHeld</c>), and only a tenant administrator may
    /// give a new address (the same refusal). Not for oneself, not for the last active administrator, not for a disabled user, and not to an address another user has (<c>409</c>). The change, an audit entry with the old
    /// and the new binding and address, and the event <c>identity.user.sign-in-reset</c> are one commit. Roles are not named, so it stays available where roles are managed externally.
    /// </summary>
    /// <param name="userId">The user.</param>
    /// <param name="newEmail">The new address, or null to keep the one the user has.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    public async Task<Principal> ResetSignInAsync(Guid userId, string? newEmail, CancellationToken cancellationToken)
    {
        string? email = null;
        if (newEmail is not null)
        {
            new InviteUserValidator().Validate(new InviteUser(newEmail)).ThrowIfInvalid();
            email = newEmail.Trim().ToLowerInvariant();
        }

        var reset = await _unit.ExecuteSerializableAsync(
            async token =>
            {
                var user = await GetUserAsync(userId, token).ConfigureAwait(false);
                var caller = _callers.Current ?? throw EolentException.Forbidden();

                // A grantor gives only what they hold: resetting hands the person to whoever signs in next, with every permission of their roles.
                var assignments = await _store.GetAssignmentsOfPrincipalAsync(user.Id, token).ConfigureAwait(false);
                var roles = assignments.Count == 0 ? [] : await _store.GetRolesAsync([.. assignments.Select(static a => a.RoleId)], token).ConfigureAwait(false);
                await RequireHeldAsync(await PermissionsToGiveAsync([.. roles], token).ConfigureAwait(false), null, token).ConfigureAwait(false);

                var changesAddress = email is not null && !string.Equals(email, user.Email, StringComparison.Ordinal);
                if (changesAddress)
                {
                    // A new address hands over the person, not only their permissions: whoever controls it signs in with their id and history. The administrator role holds the permission
                    // (every tenant permission, computed at check time); an agent holds it only when it was granted explicitly.
                    await RequireHeldAsync([ResetSignInNewAddressPermission], ["/email"], token).ConfigureAwait(false);
                }

                if (caller.Id == user.Id || caller.OnBehalfOf == user.Id)
                {
                    throw EolentException.Of(ResetSelf, 409);
                }

                if (user.Status == PrincipalStatus.Disabled)
                {
                    throw EolentException.Of(ResetDisabled, 409);
                }

                // A person with a made-up address (no verified one at the first sign-in) cannot accept an invitation without one.
                if (email is null && user.Email.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase))
                {
                    throw new EolentValidationException([new ValidationItem("Eolent.Validation.Required", "/email")]);
                }

                var admin = await _store.GetAdministratorRoleAsync(token).ConfigureAwait(false);
                if (user.Status == PrincipalStatus.Active && admin is not null && assignments.Any(a => a.RoleId == admin.Id)
                    && await _store.CountActiveHoldersOfRoleAsync(admin.Id, token).ConfigureAwait(false) <= 1)
                {
                    throw EolentException.Of(LastAdministrator, 409);
                }

                if (changesAddress && await _store.FindPrincipalByEmailAsync(email!, token).ConfigureAwait(false) is { } holder && holder.Id != user.Id)
                {
                    throw EolentException.Of(EmailTaken, 409, ("email", email!));
                }

                var (oldIssuer, oldSubject, oldEmail) = (user.Issuer, user.Subject, user.Email);
                user.Issuer = null;
                user.Subject = null;
                user.Status = PrincipalStatus.Invited;
                user.Source = PrincipalSources.Invited;
                if (changesAddress)
                {
                    user.Email = email!;
                }

                user.UpdatedAt = _time.GetUtcNow();
                _outbox.Publish(IdentityEvents.UserSignInReset, new UserSignInResetEventData(user.Id, changesAddress), user.Id.ToString());
                _audit.RecordUpdate("identity", "Principal", user.Id.ToString(), SignInResolver.BindingChanges(oldIssuer, oldSubject, null, null, oldEmail, user.Email));
                await CommitAsync(user.Email, token).ConfigureAwait(false);
                return user;
            },
            cancellationToken).ConfigureAwait(false);
        _cache.Invalidate(reset.Id);
        return reset;
    }

    /// <summary>The permission of <see cref="ResetSignInAsync"/>.</summary>
    public const string ResetSignInPermission = "Identity.Users.ResetSignIn";

    /// <summary>The permission to give a new e-mail address when resetting a sign-in: declared with no parent, so granting the group <c>Identity.Users</c> never gives it.</summary>
    public const string ResetSignInNewAddressPermission = "Identity.Users.ResetSignIn.NewAddress";

    /// <inheritdoc />
    public async Task<PrincipalSummary?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var principal = await _store.GetPrincipalAsync(id, cancellationToken).ConfigureAwait(false);
        return principal is null ? null : new PrincipalSummary(principal.Id, principal.DisplayName);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PrincipalSummary>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ids.Count, IPrincipalLookup.MaxItems);
        var found = await _store.GetPrincipalsAsync(ids, cancellationToken).ConfigureAwait(false);
        return [.. found.Select(static p => new PrincipalSummary(p.Id, p.DisplayName))];
    }

    /// <inheritdoc />
    public async Task<PrincipalSearchPage> SearchAsync(string? query, string? cursor, int limit, CancellationToken cancellationToken)
    {
        var people = await _store.GetActiveUserNamesAsync(cancellationToken).ConfigureAwait(false);
        return PrincipalSearch.Page(people, query, cursor, limit);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> GetRoleHolderIdsAsync(string roleName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(roleName);
        return await _store.FindRoleByNameAsync(Normalize(roleName), cancellationToken).ConfigureAwait(false) is { } role
            ? await _store.GetActiveHolderIdsAsync(role.Id, IPrincipalDirectory.MaxHolders, cancellationToken).ConfigureAwait(false)
            : [];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PrincipalContact>> GetContactsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ids.Count, IPrincipalLookup.MaxItems);
        var found = await _store.GetPrincipalsAsync(ids, cancellationToken).ConfigureAwait(false);
        return [.. found.Where(static p => p.Status == PrincipalStatus.Active && p.Kind == PrincipalKinds.User).Select(static p => new PrincipalContact(p.Id, p.Email.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase) ? null : p.Email, p.DisplayName))];
    }

    // ----- roles

    /// <summary>Creates a role.</summary>
    public async Task<Role> CreateRoleAsync(CreateRole request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        new CreateRoleValidator().Validate(request).ThrowIfInvalid();
        var name = request.Name.Trim();
        await EnsureRoleNameFreeAsync(name, null, cancellationToken).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        var role = new Role { Id = _ids.NewId(), Name = name, NormalizedName = Normalize(name), Description = Clean(request.Description), CreatedAt = now, UpdatedAt = now };
        _store.AddRole(role);
        _outbox.Publish(IdentityEvents.RoleCreated, new RoleEventData(role.Id, role.Name), role.Id.ToString());
        await CommitAsync(name, cancellationToken).ConfigureAwait(false);
        return role;
    }

    /// <summary>One role of the tenant; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<Role> GetRoleAsync(Guid id, CancellationToken cancellationToken)
        => id == EveryoneRole.Id ? EveryoneRole.Create() : await _store.GetRoleAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>
    /// A page of roles, newest first, with the built-in Everyone role after the stored ones: it is the last item of the last page, and when the stored roles fill that page exactly the next page holds it alone,
    /// so no page is longer than <paramref name="limit"/>. The cursor of a page is the position of its last stored role.
    /// </summary>
    public async Task<RolePage> ListRolesAsync(int limit, IdentityPosition? after, CancellationToken cancellationToken)
    {
        var page = await _store.ListRolesAsync(limit, after, cancellationToken).ConfigureAwait(false);
        if (page.HasMore)
        {
            return page;
        }

        return page.Items.Count < limit
            ? new RolePage([.. page.Items, EveryoneRole.Create()], false)
            : new RolePage(page.Items, true);
    }

    /// <summary>How many roles the tenant has, the built-in Everyone role included.</summary>
    public async Task<int> CountRolesAsync(CancellationToken cancellationToken) => await _store.CountRolesAsync(cancellationToken).ConfigureAwait(false) + 1;

    /// <summary>The permissions of these roles by role id: stored grants, for the administrator role every permission of tenant scope that the installed modules declare, and for the Everyone role those that declare <c>heldByEveryone</c>.</summary>
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<string>>> PermissionsOfAsync(IReadOnlyCollection<Role> roles, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(roles);
        var grants = await _store.GetGrantsOfRolesAsync([.. roles.Select(static r => r.Id)], cancellationToken).ConfigureAwait(false);
        var byRole = grants.GroupBy(static g => g.RoleId).ToDictionary(static g => g.Key, static g => g.Select(static x => x.Permission).Order(StringComparer.Ordinal).ToList());
        var all = _catalog.TenantPermissions.Order(StringComparer.Ordinal).ToList();
        var everyone = _catalog.EveryonePermissions.Order(StringComparer.Ordinal).ToList();
        return roles.ToDictionary(static r => r.Id, r => (IReadOnlyList<string>)(r.IsAdministrator ? all : r.Id == EveryoneRole.Id ? everyone : byRole.GetValueOrDefault(r.Id) ?? []));
    }

    /// <summary>Changes a role. The administrator role cannot be changed. The caller has checked the version.</summary>
    public async Task UpdateRoleAsync(Role role, UpdateRole change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(change);
        EnsureNotSystem(role);
        new UpdateRoleValidator().Validate(change).ThrowIfInvalid();
        var changed = false;
        if (change.Name is not null && change.Name.Trim() != role.Name)
        {
            var name = change.Name.Trim();
            await EnsureRoleNameFreeAsync(name, role.Id, cancellationToken).ConfigureAwait(false);
            role.Name = name;
            role.NormalizedName = Normalize(name);
            changed = true;
        }

        if (change.Description is not null && Clean(change.Description) != role.Description)
        {
            role.Description = Clean(change.Description);
            changed = true;
        }

        if (!changed)
        {
            return;
        }

        role.UpdatedAt = _time.GetUtcNow();
        await CommitAsync(role.Name, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a role that nobody holds, with its grants. The administrator role cannot be deleted.</summary>
    public async Task DeleteRoleAsync(Role role, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(role);
        EnsureNotSystem(role);
        if (await _store.CountAssignmentsOfRoleAsync(role.Id, cancellationToken).ConfigureAwait(false) > 0)
        {
            throw EolentException.Of(RoleInUse, 409);
        }

        foreach (var grant in await _store.GetGrantsAsync(role.Id, cancellationToken).ConfigureAwait(false))
        {
            _store.RemoveGrant(grant);
        }

        _store.RemoveRole(role);
        _outbox.Publish(IdentityEvents.RoleDeleted, new RoleEventData(role.Id, role.Name), role.Id.ToString());
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // ----- grants

    /// <summary>Grants permissions to a role. Each must be declared by an installed module with tenant scope; one that is granted already is left as it is. All or nothing.</summary>
    public async Task GrantAsync(Role role, GrantPermissions request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(request);
        EnsureNotSystem(role);
        new GrantPermissionsValidator().Validate(request).ThrowIfInvalid();
        var items = new List<ValidationItem>();
        for (var i = 0; i < request.Permissions.Count; i++)
        {
            // A permission that no module declares does not exist; one of host scope cannot be in a tenant role (spec/permissions.md section 2).
            if (_catalog.FindPermission(request.Permissions[i]) is not { Scope: PermissionScope.Tenant })
            {
                items.Add(new ValidationItem("Eolent.Validation.UnknownValue", $"/permissions/{i.ToString(CultureInfo.InvariantCulture)}"));
            }
        }

        if (items.Count > 0)
        {
            throw new EolentValidationException(items);
        }

        // What is asked for must be held by the caller, whether or not the role has it already (the check does not depend on what exists).
        await RequireHeldAsync(request.Permissions, [.. request.Permissions.Select(static (_, i) => $"/permissions/{i.ToString(CultureInfo.InvariantCulture)}")], cancellationToken).ConfigureAwait(false);
        var held = (await _store.GetGrantsAsync(role.Id, cancellationToken).ConfigureAwait(false)).Select(static g => g.Permission).ToHashSet(StringComparer.Ordinal);
        var now = _time.GetUtcNow();
        var added = false;
        foreach (var permission in request.Permissions.Distinct(StringComparer.Ordinal).Where(p => !held.Contains(p)))
        {
            _store.AddGrant(new RoleGrant { Id = _ids.NewId(), RoleId = role.Id, Permission = permission, CreatedAt = now });
            added = true;
        }

        if (added)
        {
            _outbox.Publish(IdentityEvents.RoleGrantsChanged, new RoleEventData(role.Id, role.Name), role.Id.ToString());
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Takes a permission from a role. Taking one the role does not have changes nothing.</summary>
    public async Task RevokeAsync(Role role, string permission, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(permission);
        EnsureNotSystem(role);
        var grant = (await _store.GetGrantsAsync(role.Id, cancellationToken).ConfigureAwait(false)).FirstOrDefault(g => g.Permission == permission);
        if (grant is null)
        {
            return;
        }

        _store.RemoveGrant(grant);
        _outbox.Publish(IdentityEvents.RoleGrantsChanged, new RoleEventData(role.Id, role.Name), role.Id.ToString());
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // ----- assignments

    /// <summary>
    /// Gives a role to a user. The caller must hold every permission of the role (ADR 0011), also when the user holds it already: the check comes first, like any other. A user that holds it already is
    /// then left as it is. The administrator role goes to users only.
    /// </summary>
    public async Task AssignAsync(Principal user, Role role, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(role);
        EnsureNotEveryone(role);
        if (role.IsAdministrator && user.Kind != PrincipalKinds.User)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.UnknownValue", "/roleId")]);
        }

        // Giving a role gives all its permissions: the caller must hold every one (the administrator role: every tenant permission, so in practice only an administrator).
        await RequireHeldAsync(await PermissionsToGiveAsync([role], cancellationToken).ConfigureAwait(false), null, cancellationToken).ConfigureAwait(false);
        if ((await _store.GetAssignmentsOfPrincipalAsync(user.Id, cancellationToken).ConfigureAwait(false)).FirstOrDefault(a => a.RoleId == role.Id) is { } held)
        {
            // Held from groups only: now given by hand too, so the groups no longer take it.
            if (held.GroupsOnly)
            {
                held.GroupsOnly = false;
                await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        AddAssignment(user.Id, role, _time.GetUtcNow());
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes a role from a user. The last administrator keeps the administrator role. Taking a role the user does not hold changes nothing. The check and the change run in one serialisable transaction, so two
    /// requests that take the role from two different administrators cannot both pass the check.
    /// </summary>
    public async Task UnassignAsync(Guid userId, Guid roleId, CancellationToken cancellationToken)
        => await _unit.ExecuteSerializableAsync(
            async token =>
            {
                var user = await GetUserAsync(userId, token).ConfigureAwait(false);
                var role = await GetRoleAsync(roleId, token).ConfigureAwait(false);
                EnsureNotEveryone(role);
                if (role.IsAdministrator)
                {
                    // A role manager cannot demote administrators: taking the administrator role needs what giving it needs.
                    await RequireHeldAsync(await PermissionsToGiveAsync([role], token).ConfigureAwait(false), null, token).ConfigureAwait(false);
                }

                await UnassignCoreAsync(user, role, token).ConfigureAwait(false);
                return 0;
            },
            cancellationToken).ConfigureAwait(false);

    private async Task UnassignCoreAsync(Principal user, Role role, CancellationToken cancellationToken)
    {
        var assignment = (await _store.GetAssignmentsOfPrincipalAsync(user.Id, cancellationToken).ConfigureAwait(false)).FirstOrDefault(a => a.RoleId == role.Id);
        if (assignment is null)
        {
            return;
        }

        if (role.IsAdministrator && user.Status != PrincipalStatus.Disabled)
        {
            await EnsureAnotherAdministratorAsync(user, role, cancellationToken).ConfigureAwait(false);
        }

        _store.RemoveAssignment(assignment);
        _outbox.Publish(IdentityEvents.RoleUnassigned, new RoleAssignmentEventData(user.Id, role.Id), user.Id.ToString());
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // ----- the first administrator of a tenant, and the development seed

    /// <summary>The built-in administrator role of the current tenant, created when it does not exist yet. Idempotent.</summary>
    public async Task<Role> EnsureAdministratorRoleAsync(CancellationToken cancellationToken)
    {
        var existing = await _store.GetAdministratorRoleAsync(cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        var now = _time.GetUtcNow();
        var role = new Role
        {
            Id = _ids.NewId(),
            Name = IdentityLimits.AdministratorRoleName,
            NormalizedName = Normalize(IdentityLimits.AdministratorRoleName),
            Description = "Holds every permission of the installed modules. It cannot be changed or deleted.",
            IsAdministrator = true,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _store.AddRole(role);
        _outbox.Publish(IdentityEvents.RoleCreated, new RoleEventData(role.Id, role.Name), role.Id.ToString());
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return role;
    }

    /// <summary>
    /// Invites the first administrator of the current tenant: a principal with the address that holds the administrator role. If the address is known already, that principal is given the role. Idempotent,
    /// because the event that triggers it is delivered at least once.
    /// </summary>
    public async Task InviteAdministratorAsync(string email, CancellationToken cancellationToken)
    {
        await StageAdministratorInvitationAsync(email, cancellationToken).ConfigureAwait(false);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Invites a first administrator of the built-in tenant of a single deployment, from <c>Identity:Bootstrap:TenantAdministrators</c>: only when no principal has the address yet, so a person who exists is
    /// left as they are (a restart never gives the role back). Returns whether it invited. Runs in the current tenant.
    /// </summary>
    public async Task<bool> BootstrapAdministratorAsync(string email, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        if (await _store.FindPrincipalByEmailAsync(email.Trim().ToLowerInvariant(), cancellationToken).ConfigureAwait(false) is not null)
        {
            return false;
        }

        await InviteAdministratorAsync(email, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// What <see cref="InviteAdministratorAsync"/> writes, without committing: the caller commits it together with whatever else must stand or fall with it (an audit entry). Nothing is saved until the unit of work commits.
    /// </summary>
    public async Task StageAdministratorInvitationAsync(string email, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        var admin = await EnsureAdministratorRoleAsync(cancellationToken).ConfigureAwait(false);
        var normalized = email.Trim().ToLowerInvariant();
        var principal = await _store.FindPrincipalByEmailAsync(normalized, cancellationToken).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        if (principal is null)
        {
            principal = new Principal { Id = _ids.NewId(), Email = normalized, Status = PrincipalStatus.Invited, Source = PrincipalSources.Invited, CreatedAt = now, UpdatedAt = now };
            _store.AddPrincipal(principal);
            _outbox.Publish(IdentityEvents.UserInvited, new UserEventData(principal.Id), principal.Id.ToString());
        }

        if (!(await _store.GetAssignmentsOfPrincipalAsync(principal.Id, cancellationToken).ConfigureAwait(false)).Any(a => a.RoleId == admin.Id))
        {
            AddAssignment(principal.Id, admin, now);
        }
    }

    /// <summary>
    /// Registers a principal of the development seed with its grants: an active user with the given id, the administrator role or a role of its own with the permissions listed. Idempotent. Never call it
    /// from a request: the host refuses the seed in Production.
    /// </summary>
    public Task SeedAsync(Guid principalId, string email, bool administrator, IReadOnlyCollection<string> permissions, CancellationToken cancellationToken)
        => SeedAsync(principalId, email, administrator, permissions, disabled: false, cancellationToken);

    /// <summary>The same, and with <paramref name="disabled"/> the user is created disabled (a person of a conformance run whose token still verifies and who is refused with 403).</summary>
    public Task SeedAsync(Guid principalId, string email, bool administrator, IReadOnlyCollection<string> permissions, bool disabled, CancellationToken cancellationToken)
        => SeedAsync(principalId, email, displayName: null, administrator, permissions, disabled, cancellationToken);

    /// <summary>The same, and with a display name for a user that the seed creates.</summary>
    public async Task SeedAsync(Guid principalId, string email, string? displayName, bool administrator, IReadOnlyCollection<string> permissions, bool disabled, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        var now = _time.GetUtcNow();
        var principal = await _store.GetPrincipalAsync(principalId, cancellationToken).ConfigureAwait(false);
        if (principal is null)
        {
            principal = new Principal { Id = principalId, Email = email.Trim().ToLowerInvariant(), DisplayName = Clean(displayName), Status = disabled ? PrincipalStatus.Disabled : PrincipalStatus.Active, Source = PrincipalSources.Seed, CreatedAt = now, UpdatedAt = now };
            _store.AddPrincipal(principal);
        }
        else if (disabled && principal.Status != PrincipalStatus.Disabled)
        {
            // The seed says this person is disabled: an earlier run (or an auto-provisioned sign-in) made the user active, and the seed is what the development host is told to be.
            principal.Status = PrincipalStatus.Disabled;
            principal.UpdatedAt = now;
        }

        Role role;
        if (administrator)
        {
            role = await EnsureAdministratorRoleAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            foreach (var permission in permissions)
            {
                // The seed obeys the rule of the API: only a permission that an installed module declares with tenant scope can be in a tenant role.
                if (_catalog.FindPermission(permission) is not { Scope: PermissionScope.Tenant })
                {
                    throw new InvalidOperationException($"Identity:Seed grants \"{permission}\", which no installed module declares as a permission of tenant scope.");
                }
            }

            var name = "seed:" + principal.Email;
            var own = await _store.FindRoleByNameAsync(Normalize(name), cancellationToken).ConfigureAwait(false);
            if (own is null)
            {
                own = new Role { Id = _ids.NewId(), Name = name, NormalizedName = Normalize(name), CreatedAt = now, UpdatedAt = now };
                _store.AddRole(own);
            }

            role = own;

            var held = (await _store.GetGrantsAsync(role.Id, cancellationToken).ConfigureAwait(false)).Select(static g => g.Permission).ToHashSet(StringComparer.Ordinal);
            foreach (var permission in permissions.Where(p => !held.Contains(p)))
            {
                _store.AddGrant(new RoleGrant { Id = _ids.NewId(), RoleId = role.Id, Permission = permission, CreatedAt = now });
            }
        }

        if (!(await _store.GetAssignmentsOfPrincipalAsync(principal.Id, cancellationToken).ConfigureAwait(false)).Any(a => a.RoleId == role.Id))
        {
            AddAssignment(principal.Id, role, now);
        }

        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // The tenant must keep an administrator that can act. Invited administrators (who have never signed in) hold the role but cannot use it, so they do not stand in for an active one: while the tenant has an active
    // administrator, removing the last active one is refused whoever else is invited; and the tenant never ends up with no administrator at all.
    private async Task EnsureAnotherAdministratorAsync(Principal leaving, Role admin, CancellationToken cancellationToken)
    {
        var active = await _store.CountActiveHoldersOfRoleAsync(admin.Id, cancellationToken).ConfigureAwait(false);
        var holders = await _store.CountEnabledHoldersOfRoleAsync(admin.Id, cancellationToken).ConfigureAwait(false);
        var activeAfter = active - (leaving.Status == PrincipalStatus.Active ? 1 : 0);
        var holdersAfter = holders - (leaving.Status != PrincipalStatus.Disabled ? 1 : 0);
        if ((active > 0 && activeAfter == 0) || holdersAfter == 0)
        {
            throw EolentException.Of(LastAdministrator, 409);
        }
    }

    private void AddAssignment(Guid principalId, Role role, DateTimeOffset now)
    {
        _store.AddAssignment(new RoleAssignment { Id = _ids.NewId(), PrincipalId = principalId, RoleId = role.Id, CreatedAt = now });
        _outbox.Publish(IdentityEvents.RoleAssigned, new RoleAssignmentEventData(principalId, role.Id), principalId.ToString());
    }

    private async Task EnsureRoleNameFreeAsync(string name, Guid? self, CancellationToken cancellationToken)
    {
        var normalized = Normalize(name);
        var existing = await _store.FindRoleByNameAsync(normalized, cancellationToken).ConfigureAwait(false);
        if (existing is not null && existing.Id != self)
        {
            throw EolentException.Of(RoleNameTaken, 409, ("name", name));
        }

        if (existing is null && (normalized == Normalize(IdentityLimits.AdministratorRoleName) || normalized == Normalize(IdentityLimits.EveryoneRoleName)))
        {
            // The name of the built-in role is reserved for it, also in a tenant where it has not been created yet.
            throw EolentException.Of(RoleNameTaken, 409, ("name", name));
        }
    }

    private static void EnsureNotSystem(Role role)
    {
        if (role.IsAdministrator || EveryoneRole.Is(role))
        {
            throw EolentException.Of(SystemRole, 409);
        }
    }

    // The Everyone role is held by every active user and by nobody through an assignment: it cannot be given or taken away.
    private static void EnsureNotEveryone(Role role)
    {
        if (EveryoneRole.Is(role))
        {
            throw EolentException.Of(SystemRole, 409);
        }
    }


    // A unique index that decided a race is the same conflict the check would have reported.
    private async Task CommitAsync(string value, CancellationToken cancellationToken)
    {
        try
        {
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException violation)
        {
            var name = violation.ConstraintName ?? string.Empty;
            throw name.Contains("Email", StringComparison.OrdinalIgnoreCase)
                ? EolentException.Of(EmailTaken, 409, ("email", value))
                : name.Contains("Role", StringComparison.OrdinalIgnoreCase) ? EolentException.Of(RoleNameTaken, 409, ("name", value)) : violation;
        }
    }

    private static string Normalize(string name) => name.Trim().ToLowerInvariant();

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
