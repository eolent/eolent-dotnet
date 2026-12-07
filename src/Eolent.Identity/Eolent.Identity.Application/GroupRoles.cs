using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Contracts;
using Eolent.Identity.Domain;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Microsoft.Extensions.Logging;

namespace Eolent.Identity.Application;

/// <summary>
/// Reconciles a user's assignments from groups with the groups of a token, in the current tenant (hub <c>spec/permissions.md</c> section 2): gives the roles the groups call for and takes those whose group is
/// gone. Only assignments from groups change; one given by hand stays. A token issued at the same time as, or before, the last one reconciled changes nothing (newest token wins), and so does a newer one whose
/// groups resolve to the roles recorded last, so an administrator's change by hand stays until the groups change. A removal applies even to the tenant's last administrator, which is then logged. The caller
/// sets the tenant and a <c>system</c> event context, so the audit entries of the assignments name the system as the actor.
/// </summary>
public sealed partial class GroupRoleService
{
    private readonly IIdentityStore _store;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly IOutbox _outbox;
    private readonly ILogger<GroupRoleService> _log;

    /// <summary>Creates the service; it lives as long as the unit of work.</summary>
    public GroupRoleService(IIdentityStore store, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, IOutbox outbox, ILogger<GroupRoleService> log)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(log);
        _store = store;
        _unit = unit;
        _ids = ids;
        _time = time;
        _outbox = outbox;
        _log = log;
    }

    /// <summary>
    /// Reconciles the user <paramref name="principalId"/> with the role names <paramref name="wanted"/> that the groups of a token issued at <paramref name="issuedAt"/> (seconds) call for. Returns whether
    /// the token was recorded (false for an older token, a disabled or unknown user). Throws <see cref="Kernel.Errors.ConcurrencyConflictException"/> or <see cref="UniqueViolationException"/> when a
    /// parallel reconcile of the same user won; the caller repeats it in a new unit of work.
    /// </summary>
    public async Task<bool> ReconcileAsync(Guid principalId, IReadOnlyList<string> wanted, long issuedAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        var user = await _store.GetPrincipalAsync(principalId, cancellationToken).ConfigureAwait(false);
        if (user is null || user.Status == PrincipalStatus.Disabled)
        {
            return false;
        }

        var record = await _store.GetGroupRoleRecordAsync(principalId, cancellationToken).ConfigureAwait(false);
        if (record is not null && record.IssuedAt >= issuedAt)
        {
            return false;
        }

        // What is recorded is the roles the names resolve to now, so a mapped role created or renamed later is given with the next newer token, even when the groups stay the same.
        var missing = new List<string>();
        var target = new SortedSet<Guid>();
        foreach (var name in wanted)
        {
            var role = name == GroupRoleOptions.Administrator
                ? await _store.GetAdministratorRoleAsync(cancellationToken).ConfigureAwait(false)
                : await _store.FindRoleByNameAsync(name.Trim().ToLowerInvariant(), cancellationToken).ConfigureAwait(false);
            if (role is null)
            {
                missing.Add(name);
            }
            else
            {
                target.Add(role.Id);
            }
        }

        var text = JsonSerializer.Serialize(target.Select(static id => id.ToString("D", System.Globalization.CultureInfo.InvariantCulture)));
        var last = record?.Roles;
        if (record is null)
        {
            _store.AddGroupRoleRecord(new GroupRoleRecord { PrincipalId = principalId, Roles = text, IssuedAt = issuedAt });
        }
        else
        {
            record.Roles = text;
            record.IssuedAt = issuedAt;
        }

        var taken = last == text ? [] : await ApplyAsync(user, target, missing, cancellationToken).ConfigureAwait(false);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        await ReportIfNoAdministratorAsync(taken, cancellationToken).ConfigureAwait(false);
        return true;
    }

    // Gives and takes what the groups call for; returns the roles taken from the user. A role the user already holds by hand is only marked: no event, as nothing the user holds changed.
    private async Task<IReadOnlyList<Guid>> ApplyAsync(Principal user, SortedSet<Guid> target, IReadOnlyList<string> missing, CancellationToken cancellationToken)
    {
        foreach (var name in missing)
        {
            RoleMissing(_log, name, user.TenantId);
        }

        var assignments = await _store.GetAssignmentsOfPrincipalAsync(user.Id, cancellationToken).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        foreach (var roleId in target)
        {
            var held = assignments.FirstOrDefault(a => a.RoleId == roleId);
            if (held is null)
            {
                _store.AddAssignment(new RoleAssignment { Id = _ids.NewId(), PrincipalId = user.Id, RoleId = roleId, CreatedAt = now, FromGroups = true, GroupsOnly = true });
                _outbox.Publish(IdentityEvents.RoleAssigned, new RoleAssignmentEventData(user.Id, roleId), user.Id.ToString());
            }
            else
            {
                held.FromGroups = true;
            }
        }

        var taken = new List<Guid>();
        foreach (var assignment in assignments.Where(a => a.FromGroups && !target.Contains(a.RoleId)))
        {
            if (assignment.GroupsOnly)
            {
                _store.RemoveAssignment(assignment);
                _outbox.Publish(IdentityEvents.RoleUnassigned, new RoleAssignmentEventData(user.Id, assignment.RoleId), user.Id.ToString());
                taken.Add(assignment.RoleId);
            }
            else
            {
                assignment.FromGroups = false;
            }
        }

        return taken;
    }

    // The tenant keeps an administrator who can act, unless a group removal took the last one: that is reported for a host operator to repair.
    private async Task ReportIfNoAdministratorAsync(IReadOnlyList<Guid> taken, CancellationToken cancellationToken)
    {
        if (taken.Count == 0 || await _store.GetAdministratorRoleAsync(cancellationToken).ConfigureAwait(false) is not { } admin || !taken.Contains(admin.Id))
        {
            return;
        }

        if (await _store.CountActiveHoldersOfRoleAsync(admin.Id, cancellationToken).ConfigureAwait(false) == 0)
        {
            NoAdministrator(_log, admin.TenantId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A group maps to the role \"{Role}\", which the tenant {TenantId} does not have; skipped.")]
    private static partial void RoleMissing(ILogger logger, string role, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A removal from a group left the tenant {TenantId} without an active administrator. A host operator can invite one (identityTenantAdministratorsInvite).")]
    private static partial void NoAdministrator(ILogger logger, Guid tenantId);
}

/// <summary>
/// Reconciles a host operator's host roles from groups with the groups of the operator's token: the same rules as <see cref="GroupRoleService"/> (newest token wins, a role given by hand stays, the record
/// holds the resolved ids, a removal applies to the last host administrator too and is logged). The caller sets a <c>system</c> event context.
/// </summary>
public sealed partial class HostGroupRoleService
{
    private readonly IHostStore _store;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly ILogger<HostGroupRoleService> _log;

    /// <summary>Creates the service; it lives as long as the unit of work.</summary>
    public HostGroupRoleService(IHostStore store, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, ILogger<HostGroupRoleService> log)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(log);
        _store = store;
        _unit = unit;
        _ids = ids;
        _time = time;
        _log = log;
    }

    /// <summary>Reconciles the operator <paramref name="operatorId"/> with the host role names <paramref name="wanted"/>; see <see cref="GroupRoleService.ReconcileAsync"/>.</summary>
    public async Task<bool> ReconcileAsync(Guid operatorId, IReadOnlyList<string> wanted, long issuedAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        var found = await _store.GetOperatorAsync(operatorId, cancellationToken).ConfigureAwait(false);
        if (found is null || found.Status == PrincipalStatus.Disabled)
        {
            return false;
        }

        var record = await _store.GetGroupRoleRecordAsync(operatorId, cancellationToken).ConfigureAwait(false);
        if (record is not null && record.IssuedAt >= issuedAt)
        {
            return false;
        }

        var missing = new List<string>();
        var target = new SortedSet<Guid>();
        foreach (var name in wanted)
        {
            var role = name == GroupRoleOptions.Administrator
                ? await _store.GetAdministratorRoleAsync(cancellationToken).ConfigureAwait(false)
                : await _store.FindRoleByNameAsync(name.Trim().ToLowerInvariant(), cancellationToken).ConfigureAwait(false);
            if (role is null)
            {
                missing.Add(name);
            }
            else
            {
                target.Add(role.Id);
            }
        }

        var text = JsonSerializer.Serialize(target.Select(static id => id.ToString("D", System.Globalization.CultureInfo.InvariantCulture)));
        var last = record?.Roles;
        if (record is null)
        {
            _store.AddGroupRoleRecord(new HostGroupRoleRecord { OperatorId = operatorId, Roles = text, IssuedAt = issuedAt });
        }
        else
        {
            record.Roles = text;
            record.IssuedAt = issuedAt;
        }

        var taken = last == text ? [] : await ApplyAsync(operatorId, target, missing, cancellationToken).ConfigureAwait(false);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (taken.Count > 0 && await _store.GetAdministratorRoleAsync(cancellationToken).ConfigureAwait(false) is { } admin && taken.Contains(admin.Id)
            && await _store.CountActiveHoldersOfRoleAsync(admin.Id, cancellationToken).ConfigureAwait(false) == 0)
        {
            NoHostAdministrator(_log);
        }

        return true;
    }

    private async Task<List<Guid>> ApplyAsync(Guid operatorId, SortedSet<Guid> target, List<string> missing, CancellationToken cancellationToken)
    {
        foreach (var name in missing)
        {
            HostRoleMissing(_log, name);
        }

        var assignments = await _store.GetAssignmentsOfOperatorAsync(operatorId, cancellationToken).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        foreach (var roleId in target)
        {
            if (assignments.FirstOrDefault(a => a.RoleId == roleId) is { } held)
            {
                held.FromGroups = true;
            }
            else
            {
                _store.AddAssignment(new HostRoleAssignment { Id = _ids.NewId(), OperatorId = operatorId, RoleId = roleId, CreatedAt = now, FromGroups = true, GroupsOnly = true });
            }
        }

        var taken = new List<Guid>();
        foreach (var assignment in assignments.Where(a => a.FromGroups && !target.Contains(a.RoleId)))
        {
            if (assignment.GroupsOnly)
            {
                _store.RemoveAssignment(assignment);
                taken.Add(assignment.RoleId);
            }
            else
            {
                assignment.FromGroups = false;
            }
        }

        return taken;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A group maps to the host role \"{Role}\", which does not exist; skipped.")]
    private static partial void HostRoleMissing(ILogger logger, string role);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A removal from a group left the deployment without an active host administrator.")]
    private static partial void NoHostAdministrator(ILogger logger);
}
