using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Domain;

namespace Eolent.Identity.Application;

/// <summary>A page of host operators, newest first.</summary>
/// <param name="Items">The items of the page.</param>
/// <param name="HasMore">Whether more items follow.</param>
public sealed record HostOperatorPage(IReadOnlyList<HostOperator> Items, bool HasMore);

/// <summary>A page of host roles, newest first.</summary>
/// <param name="Items">The items of the page.</param>
/// <param name="HasMore">Whether more items follow.</param>
public sealed record HostRolePage(IReadOnlyList<HostRole> Items, bool HasMore);

/// <summary>The persistence of host operators and host roles. Host-level data: no tenant is involved.</summary>
public interface IHostStore
{
    /// <summary>How many host operators exist.</summary>
    Task<int> CountOperatorsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Saves the pending time of the operator's last sign-in, which is advisory. Returns null when it was saved. When a parallel request wrote the versioned row first, nothing is saved and the status the row has now is
    /// returned (read without tracking, so the stale entity is not returned), which is <see cref="PrincipalStatus.Disabled"/> when the row is gone: the caller admits only an active operator.
    /// </summary>
    Task<PrincipalStatus?> TrySaveLastSeenAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>One tracked host operator, or null.</summary>
    Task<HostOperator?> GetOperatorAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The host operators with these ids, not tracked.</summary>
    Task<IReadOnlyList<HostOperator>> GetOperatorsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>The host operator bound to this issuer and subject, tracked, or null.</summary>
    Task<HostOperator?> FindOperatorAsync(string issuer, string subject, CancellationToken cancellationToken);

    /// <summary>A page of host operators, newest first.</summary>
    Task<HostOperatorPage> ListOperatorsAsync(int limit, IdentityPosition? after, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new host operator.</summary>
    void AddOperator(HostOperator hostOperator);

    /// <summary>One tracked host role, or null.</summary>
    Task<HostRole?> GetRoleAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The host role with this lower-case name, tracked, or null.</summary>
    Task<HostRole?> FindRoleByNameAsync(string normalizedName, CancellationToken cancellationToken);

    /// <summary>The built-in host administrator role, tracked, or null.</summary>
    Task<HostRole?> GetAdministratorRoleAsync(CancellationToken cancellationToken);

    /// <summary>A page of host roles, newest first.</summary>
    Task<HostRolePage> ListRolesAsync(int limit, IdentityPosition? after, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new host role.</summary>
    void AddRole(HostRole role);

    /// <summary>Removes a host role.</summary>
    void RemoveRole(HostRole role);

    /// <summary>The grants of a host role, tracked.</summary>
    Task<IReadOnlyList<HostRoleGrant>> GetGrantsAsync(Guid roleId, CancellationToken cancellationToken);

    /// <summary>The grants of these host roles, not tracked.</summary>
    Task<IReadOnlyList<HostRoleGrant>> GetGrantsOfRolesAsync(IReadOnlyCollection<Guid> roleIds, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new grant.</summary>
    void AddGrant(HostRoleGrant grant);

    /// <summary>Removes a grant.</summary>
    void RemoveGrant(HostRoleGrant grant);

    /// <summary>The assignments of a host operator, tracked.</summary>
    Task<IReadOnlyList<HostRoleAssignment>> GetAssignmentsOfOperatorAsync(Guid operatorId, CancellationToken cancellationToken);

    /// <summary>The assignments of these host operators, not tracked.</summary>
    Task<IReadOnlyList<HostRoleAssignment>> GetAssignmentsOfOperatorsAsync(IReadOnlyCollection<Guid> operatorIds, CancellationToken cancellationToken);

    /// <summary>How many host operators hold the role.</summary>
    Task<int> CountAssignmentsOfRoleAsync(Guid roleId, CancellationToken cancellationToken);

    /// <summary>How many active host operators hold the role.</summary>
    Task<int> CountActiveHoldersOfRoleAsync(Guid roleId, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new assignment.</summary>
    void AddAssignment(HostRoleAssignment assignment);

    /// <summary>Removes an assignment.</summary>
    void RemoveAssignment(HostRoleAssignment assignment);

    /// <summary>What an active host operator may do: the administrator flag and the permissions of its other roles. Empty for an operator that is not active.</summary>
    Task<EffectiveGrants> GetEffectiveGrantsAsync(Guid operatorId, CancellationToken cancellationToken);

    /// <summary>What the groups of the last token reconciled for the operator called for (tracked), or null before the first.</summary>
    Task<HostGroupRoleRecord?> GetGroupRoleRecordAsync(Guid operatorId, CancellationToken cancellationToken);

    /// <summary>How many operators hold the host role <paramref name="roleId"/> from groups.</summary>
    Task<int> CountGroupRoleHoldersAsync(Guid roleId, CancellationToken cancellationToken);

    /// <summary>Starts tracking the first record of an operator's groups.</summary>
    void AddGroupRoleRecord(HostGroupRoleRecord record);
}
