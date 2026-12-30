using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Validation;
using Eolent.Tenants.Contracts;

namespace Eolent.Identity.Application;

/// <summary>
/// The use cases of the host side of the module: host operators (the people who run the deployment, bound to no tenant), host roles and their permissions, and the one guarded act of a host operator in a tenant, the
/// invitation of the administrator of a tenant that has none.
/// </summary>
/// <remarks>
/// Granting and assigning here follow the rule that a grantor gives only what they hold (ADR 0011, <see cref="GrantGuard"/>): a host operator gives only the host permissions it holds, and the built-in
/// host administrator role (an addition of this implementation: spec/permissions.md defines the tenant administrator only) is given and taken only by a caller who holds every host permission. The bootstrap of the
/// first operator is exempt. The contract says that host-level roles are managed by the tenants module, while this implementation keeps them in the identity module; the ADR leaves that ownership to a follow-up
/// change of the specification, and so does this code.
/// </remarks>
public sealed class HostService
{
    /// <summary>The module code of an operator that is registered already.</summary>
    public const string OperatorExists = "Identity.HostOperators.AlreadyExists";

    /// <summary>The module code of a host role name that exists already.</summary>
    public const string RoleNameTaken = "Identity.HostRoles.NameTaken";

    /// <summary>The module code of a change to the built-in host administrator role.</summary>
    public const string SystemRole = "Identity.HostRoles.SystemRole";

    /// <summary>The module code of a host role that is still assigned.</summary>
    public const string RoleInUse = "Identity.HostRoles.InUse";

    /// <summary>The module code of a change that would leave the deployment without an active host administrator.</summary>
    public const string LastAdministrator = "Identity.HostRoles.LastAdministrator";

    /// <summary>The name of the built-in host administrator role.</summary>
    public const string AdministratorRoleName = "Host administrator";

    private readonly IHostStore _store;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly IOutbox _outbox;
    private readonly IPermissionCatalog _catalog;
    private readonly IPrincipalCache _cache;
    private readonly ITenantLookup? _tenants;
    private readonly IdentityService _identity;
    private readonly IAuditTrail _audit;
    private readonly IPermissionChecker _checker;
    private readonly ICallerAccessor _callers;

    /// <summary>Creates the service. Without the tenants module, an optional dependency (hub ADR 0023), <paramref name="tenants"/> is null and no tenant can be named.</summary>
    public HostService(IHostStore store, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, IOutbox outbox, IPermissionCatalog catalog, IPrincipalCache cache, IdentityService identity, IAuditTrail audit, IPermissionChecker checker, ICallerAccessor callers, ITenantLookup? tenants = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(checker);
        ArgumentNullException.ThrowIfNull(callers);
        _store = store;
        _unit = unit;
        _ids = ids;
        _time = time;
        _outbox = outbox;
        _catalog = catalog;
        _cache = cache;
        _tenants = tenants;
        _identity = identity;
        _audit = audit;
        _checker = checker;
        _callers = callers;
    }

    // ----- operators

    /// <summary>Registers a host operator by the identifiers the identity provider sends for it.</summary>
    public async Task<HostOperator> CreateOperatorAsync(CreateHostOperator request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        new CreateHostOperatorValidator().Validate(request).ThrowIfInvalid();
        var issuer = request.Issuer.Trim();
        var subject = request.Subject.Trim();
        if (await _store.FindOperatorAsync(issuer, subject, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw EolentException.Of(OperatorExists, 409);
        }

        var hostOperator = NewOperator(issuer, subject, request.DisplayName, _time.GetUtcNow());
        _store.AddOperator(hostOperator);
        try
        {
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            throw EolentException.Of(OperatorExists, 409);
        }

        return hostOperator;
    }

    /// <summary>One host operator; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<HostOperator> GetOperatorAsync(Guid id, CancellationToken cancellationToken)
        => await _store.GetOperatorAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>A page of host operators.</summary>
    public Task<HostOperatorPage> ListOperatorsAsync(int limit, IdentityPosition? after, CancellationToken cancellationToken) => _store.ListOperatorsAsync(limit, after, cancellationToken);

    /// <summary>The ids of the host roles each of these operators holds.</summary>
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> RoleIdsOfAsync(IReadOnlyCollection<Guid> operatorIds, CancellationToken cancellationToken)
    {
        var assignments = await _store.GetAssignmentsOfOperatorsAsync(operatorIds, cancellationToken).ConfigureAwait(false);
        return assignments.GroupBy(static a => a.OperatorId).ToDictionary(static g => g.Key, static g => (IReadOnlyList<Guid>)[.. g.Select(static a => a.RoleId).Order()]);
    }

    /// <summary>Disables a host operator. The last active host administrator cannot be disabled (checked in a serialisable transaction). Disabling a disabled operator changes nothing.</summary>
    public async Task<HostOperator> DisableOperatorAsync(Guid id, CancellationToken cancellationToken)
    {
        var disabled = await _unit.ExecuteSerializableAsync(
            async token =>
            {
                var hostOperator = await GetOperatorAsync(id, token).ConfigureAwait(false);
                if (hostOperator.Status != PrincipalStatus.Disabled)
                {
                    await EnsureAnotherAdministratorAsync(hostOperator, token).ConfigureAwait(false);
                    hostOperator.Status = PrincipalStatus.Disabled;
                    hostOperator.UpdatedAt = _time.GetUtcNow();
                    await _unit.CommitAsync(token).ConfigureAwait(false);
                }

                return hostOperator;
            },
            cancellationToken).ConfigureAwait(false);
        _cache.Invalidate(disabled.Id);
        return disabled;
    }

    /// <summary>Enables a disabled host operator. Enabling an enabled operator changes nothing.</summary>
    public async Task<HostOperator> EnableOperatorAsync(Guid id, CancellationToken cancellationToken)
    {
        var hostOperator = await GetOperatorAsync(id, cancellationToken).ConfigureAwait(false);
        if (hostOperator.Status == PrincipalStatus.Disabled)
        {
            hostOperator.Status = PrincipalStatus.Active;
            hostOperator.UpdatedAt = _time.GetUtcNow();
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
            _cache.Invalidate(hostOperator.Id);
        }

        return hostOperator;
    }

    // ----- roles

    /// <summary>Creates a host role with no permissions.</summary>
    public async Task<HostRole> CreateRoleAsync(CreateRole request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        new CreateRoleValidator().Validate(request).ThrowIfInvalid();
        var name = request.Name.Trim();
        var normalized = name.ToLowerInvariant();
        if (string.Equals(normalized, AdministratorRoleName, StringComparison.OrdinalIgnoreCase) || await _store.FindRoleByNameAsync(normalized, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw EolentException.Of(RoleNameTaken, 409, ("name", name));
        }

        var now = _time.GetUtcNow();
        var role = new HostRole { Id = _ids.NewId(), Name = name, NormalizedName = normalized, Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(), CreatedAt = now, UpdatedAt = now };
        _store.AddRole(role);
        try
        {
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            throw EolentException.Of(RoleNameTaken, 409, ("name", name));
        }

        return role;
    }

    /// <summary>One host role; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<HostRole> GetRoleAsync(Guid id, CancellationToken cancellationToken)
        => await _store.GetRoleAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>A page of host roles.</summary>
    public Task<HostRolePage> ListRolesAsync(int limit, IdentityPosition? after, CancellationToken cancellationToken) => _store.ListRolesAsync(limit, after, cancellationToken);

    /// <summary>The permissions of these roles by role id: stored grants, and for the administrator role every host permission that the installed modules declare.</summary>
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<string>>> PermissionsOfAsync(IReadOnlyCollection<HostRole> roles, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(roles);
        var grants = await _store.GetGrantsOfRolesAsync([.. roles.Select(static r => r.Id)], cancellationToken).ConfigureAwait(false);
        var byRole = grants.GroupBy(static g => g.RoleId).ToDictionary(static g => g.Key, static g => g.Select(static x => x.Permission).Order(StringComparer.Ordinal).ToList());
        var all = HostPermissions();
        return roles.ToDictionary(static r => r.Id, r => (IReadOnlyList<string>)(r.IsAdministrator ? all : byRole.GetValueOrDefault(r.Id) ?? []));
    }

    /// <summary>Deletes a host role nobody holds. The host administrator role cannot be deleted.</summary>
    public async Task DeleteRoleAsync(Guid id, CancellationToken cancellationToken)
    {
        var role = await GetRoleAsync(id, cancellationToken).ConfigureAwait(false);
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
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Grants host permissions to a host role; each must be declared by an installed module with host scope (a tenant permission cannot be in a host role). All or nothing.</summary>
    public async Task GrantAsync(HostRole role, GrantPermissions request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(request);
        EnsureNotSystem(role);
        new GrantPermissionsValidator().Validate(request).ThrowIfInvalid();
        var items = new List<ValidationItem>();
        for (var i = 0; i < request.Permissions.Count; i++)
        {
            if (_catalog.FindPermission(request.Permissions[i]) is not { Scope: PermissionScope.Host })
            {
                items.Add(new ValidationItem("Eolent.Validation.UnknownValue", $"/permissions/{i.ToString(CultureInfo.InvariantCulture)}"));
            }
        }

        if (items.Count > 0)
        {
            throw new EolentValidationException(items);
        }

        // What is asked for must be held by the caller, whether or not the role has it already (spec/permissions.md section 2, ADR 0011).
        await GrantGuard.RequireHeldAsync(_checker, _callers, request.Permissions, [.. request.Permissions.Select(static (_, i) => $"/permissions/{i.ToString(CultureInfo.InvariantCulture)}")], cancellationToken).ConfigureAwait(false);
        var held = (await _store.GetGrantsAsync(role.Id, cancellationToken).ConfigureAwait(false)).Select(static g => g.Permission).ToHashSet(StringComparer.Ordinal);
        var now = _time.GetUtcNow();
        var added = false;
        foreach (var permission in request.Permissions.Distinct(StringComparer.Ordinal).Where(p => !held.Contains(p)))
        {
            _store.AddGrant(new HostRoleGrant { Id = _ids.NewId(), RoleId = role.Id, Permission = permission, CreatedAt = now });
            added = true;
        }

        if (added)
        {
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Takes a permission from a host role. Taking one the role does not have changes nothing.</summary>
    public async Task RevokeAsync(HostRole role, string permission, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(permission);
        EnsureNotSystem(role);
        var grant = (await _store.GetGrantsAsync(role.Id, cancellationToken).ConfigureAwait(false)).FirstOrDefault(g => g.Permission == permission);
        if (grant is not null)
        {
            _store.RemoveGrant(grant);
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // ----- assignments

    /// <summary>Gives a host role to an operator. The caller must hold every permission of the role (ADR 0011). An operator that holds it already is then left as it is.</summary>
    public async Task AssignAsync(Guid operatorId, Guid roleId, CancellationToken cancellationToken)
    {
        var hostOperator = await GetOperatorAsync(operatorId, cancellationToken).ConfigureAwait(false);
        var role = await GetRoleAsync(roleId, cancellationToken).ConfigureAwait(false);

        // Giving a host role gives all its permissions: the caller must hold every one, also when the operator holds the role already (the host administrator role: every host permission).
        await GrantGuard.RequireHeldAsync(_checker, _callers, await PermissionsToGiveAsync(role, cancellationToken).ConfigureAwait(false), null, cancellationToken).ConfigureAwait(false);
        if ((await _store.GetAssignmentsOfOperatorAsync(hostOperator.Id, cancellationToken).ConfigureAwait(false)).FirstOrDefault(a => a.RoleId == role.Id) is { } held)
        {
            // Held from groups only: now given by hand too, so the groups no longer take it.
            if (held.GroupsOnly)
            {
                held.GroupsOnly = false;
                await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        _store.AddAssignment(new HostRoleAssignment { Id = _ids.NewId(), OperatorId = hostOperator.Id, RoleId = role.Id, CreatedAt = _time.GetUtcNow() });
        try
        {
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // The same assignment was made by a parallel request: the operator holds the role, which is what was asked for.
        }
    }

    /// <summary>Takes a host role from an operator. The last active host administrator keeps the administrator role (checked in a serialisable transaction).</summary>
    public async Task UnassignAsync(Guid operatorId, Guid roleId, CancellationToken cancellationToken)
        => await _unit.ExecuteSerializableAsync(
            async token =>
            {
                var hostOperator = await GetOperatorAsync(operatorId, token).ConfigureAwait(false);
                var role = await GetRoleAsync(roleId, token).ConfigureAwait(false);
                if (role.IsAdministrator)
                {
                    // A role manager cannot demote host administrators: taking the host administrator role needs what giving it needs.
                    await GrantGuard.RequireHeldAsync(_checker, _callers, await PermissionsToGiveAsync(role, token).ConfigureAwait(false), null, token).ConfigureAwait(false);
                }

                var assignment = (await _store.GetAssignmentsOfOperatorAsync(hostOperator.Id, token).ConfigureAwait(false)).FirstOrDefault(a => a.RoleId == role.Id);
                if (assignment is null)
                {
                    return 0;
                }

                if (role.IsAdministrator && hostOperator.Status == PrincipalStatus.Active && await _store.CountActiveHoldersOfRoleAsync(role.Id, token).ConfigureAwait(false) <= 1)
                {
                    throw EolentException.Of(LastAdministrator, 409);
                }

                _store.RemoveAssignment(assignment);
                await _unit.CommitAsync(token).ConfigureAwait(false);
                return 0;
            },
            cancellationToken).ConfigureAwait(false);

    // ----- the one guarded act of a host operator in a tenant

    /// <summary>
    /// Invites the administrator of a tenant that has none (or a better address). It is the one exception to "a host principal never writes tenant data": it needs its own host permission, the tenant must exist,
    /// the tenant context is set for exactly this one write (an invitation with the administrator role, never anything else), and it is written to the audit log as an action entry of the tenant.
    /// </summary>
    public async Task InviteAdministratorAsync(Guid tenantId, InviteAdministrator request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        new InviteAdministratorValidator().Validate(request).ThrowIfInvalid();
        if (_tenants is null || await _tenants.GetAsync(tenantId, cancellationToken).ConfigureAwait(false) is null)
        {
            throw EolentException.NotFound();
        }

        using var established = AmbientTenantContext.Use(tenantId);
        // The invitation and its audit entry are one commit: the audit trail promises an action entry is committed with the changes of the action or not at all.
        await _identity.StageAdministratorInvitationAsync(request.Email, cancellationToken).ConfigureAwait(false);
        _audit.RecordAction("identity", "Principal", null, "invite-administrator");
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // ----- sign-in and bootstrap

    /// <summary>The host operator for a token with no tenant: the Eolent id when it may sign in, otherwise null (an unknown or disabled operator).</summary>
    public async Task<SignInResult> ResolveOperatorAsync(string issuer, string subject, CancellationToken cancellationToken)
    {
        var hostOperator = await _store.FindOperatorAsync(issuer, subject, cancellationToken).ConfigureAwait(false);
        if (hostOperator is null)
        {
            return SignInResult.Refuse(SignInRefusal.NoTenantClaimNoHostOperator);
        }

        if (hostOperator.Status == PrincipalStatus.Disabled)
        {
            return SignInResult.Refuse(SignInRefusal.UserDisabled, hostOperator.Id);
        }

        var now = _time.GetUtcNow();
        if (hostOperator.LastSeenAt is null || now - hostOperator.LastSeenAt >= TimeSpan.FromHours(1))
        {
            hostOperator.LastSeenAt = now;
            if (await _store.TrySaveLastSeenAsync(hostOperator.Id, cancellationToken).ConfigureAwait(false) == PrincipalStatus.Disabled)
            {
                // A parallel request disabled the operator while this one wrote: the stored row is the truth, not the entity this request read.
                return SignInResult.Refuse(SignInRefusal.UserDisabled, hostOperator.Id);
            }
        }

        return new SignInResult(hostOperator.Id, hostOperator.Id);
    }

    /// <summary>
    /// Creates the first host operators of a new installation and the built-in host administrator role they hold, only while no host operator exists. Idempotent under concurrent start: an operator or a role
    /// that another instance created first is the same one (a unique violation counts as success).
    /// </summary>
    public async Task BootstrapAsync(IReadOnlyCollection<BootstrapOperator> operators, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operators);
        if (operators.Count == 0 || await _store.CountOperatorsAsync(cancellationToken).ConfigureAwait(false) > 0)
        {
            return;
        }

        var now = _time.GetUtcNow();
        var role = await _store.GetAdministratorRoleAsync(cancellationToken).ConfigureAwait(false);
        if (role is null)
        {
            role = new HostRole { Id = _ids.NewId(), Name = AdministratorRoleName, NormalizedName = AdministratorRoleName.ToLowerInvariant(), Description = "Holds every host permission of the installed modules. It cannot be changed or deleted.", IsAdministrator = true, CreatedAt = now, UpdatedAt = now };
            _store.AddRole(role);
        }

        foreach (var entry in operators)
        {
            var hostOperator = NewOperator(entry.Issuer.Trim(), entry.Subject.Trim(), entry.DisplayName, now);
            _store.AddOperator(hostOperator);
            _store.AddAssignment(new HostRoleAssignment { Id = _ids.NewId(), OperatorId = hostOperator.Id, RoleId = role.Id, CreatedAt = now });
        }

        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether the deployment has a host operator.</summary>
    public async Task<bool> AnyOperatorAsync(CancellationToken cancellationToken)
        => await _store.CountOperatorsAsync(cancellationToken).ConfigureAwait(false) > 0;

    private HostOperator NewOperator(string issuer, string subject, string? displayName, DateTimeOffset now)
        => new() { Id = _ids.NewId(), Issuer = issuer, Subject = subject, DisplayName = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim(), Status = PrincipalStatus.Active, CreatedAt = now, UpdatedAt = now };

    /// <summary>The permissions that holding <paramref name="role"/> gives (the administrator role: every host permission of the installed modules), in order.</summary>
    private async Task<IReadOnlyList<string>> PermissionsToGiveAsync(HostRole role, CancellationToken cancellationToken)
        => (await PermissionsOfAsync([role], cancellationToken).ConfigureAwait(false))[role.Id];

    private IReadOnlyList<string> HostPermissions() => [.. _catalog.Permissions.Where(static p => p.Scope == PermissionScope.Host).Select(static p => p.Name).Order(StringComparer.Ordinal)];

    private static void EnsureNotSystem(HostRole role)
    {
        if (role.IsAdministrator)
        {
            throw EolentException.Of(SystemRole, 409);
        }
    }

    // The deployment keeps an active host administrator: disabling the last one is refused.
    private async Task EnsureAnotherAdministratorAsync(HostOperator leaving, CancellationToken cancellationToken)
    {
        var admin = await _store.GetAdministratorRoleAsync(cancellationToken).ConfigureAwait(false);
        if (admin is null || !(await _store.GetAssignmentsOfOperatorAsync(leaving.Id, cancellationToken).ConfigureAwait(false)).Any(a => a.RoleId == admin.Id))
        {
            return;
        }

        if (leaving.Status == PrincipalStatus.Active && await _store.CountActiveHoldersOfRoleAsync(admin.Id, cancellationToken).ConfigureAwait(false) <= 1)
        {
            throw EolentException.Of(LastAdministrator, 409);
        }
    }
}
