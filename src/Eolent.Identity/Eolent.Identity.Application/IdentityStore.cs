using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Domain;

namespace Eolent.Identity.Application;

/// <summary>The position after which the next page starts.</summary>
/// <param name="CreatedAt">When the last item was created.</param>
/// <param name="Id">Its identifier, which breaks ties between items of the same instant.</param>
public sealed record IdentityPosition(DateTimeOffset CreatedAt, Guid Id);

/// <summary>The filter <c>awaitingMove</c> of the list of users: who is still bound to the former issuer while the rule is on.</summary>
/// <param name="Wanted">True for the users who wait, false for the others.</param>
/// <param name="FormerIssuer">The exact former issuer while the rule is on, or null when it is off (then nobody waits).</param>
public sealed record AwaitingMoveFilter(bool Wanted, string? FormerIssuer);

/// <summary>A page of principals, newest first.</summary>
/// <param name="Items">The items of the page.</param>
/// <param name="HasMore">Whether more items follow.</param>
public sealed record PrincipalPage(IReadOnlyList<Principal> Items, bool HasMore);

/// <summary>A page of roles, newest first.</summary>
/// <param name="Items">The items of the page.</param>
/// <param name="HasMore">Whether more items follow.</param>
public sealed record RolePage(IReadOnlyList<Role> Items, bool HasMore);

/// <summary>The id and display name of an active user, as the store reads them for a search.</summary>
/// <param name="Id">The principal.</param>
/// <param name="DisplayName">The stored display name, or null.</param>
public sealed record PersonName(Guid Id, string? DisplayName);

/// <summary>What a principal may do in the current tenant, as the stores hold it.</summary>
/// <param name="IsTenantAdministrator">The principal holds the administrator role.</param>
/// <param name="Permissions">The permissions of its other roles.</param>
public sealed record EffectiveGrants(bool IsTenantAdministrator, IReadOnlySet<string> Permissions);

/// <summary>The persistence the use cases need. The Infrastructure layer implements it; the application layer knows nothing of the database. Everything is confined to the current tenant.</summary>
public interface IIdentityStore
{
    /// <summary>One tracked principal of the current tenant, or null.</summary>
    Task<Principal?> GetPrincipalAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The principals with these ids, not tracked.</summary>
    Task<IReadOnlyList<Principal>> GetPrincipalsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>The principal bound to this issuer and subject of the identity provider, tracked, or null.</summary>
    Task<Principal?> FindPrincipalBySubjectAsync(string issuer, string subject, CancellationToken cancellationToken);

    /// <summary>The principal with this e-mail address (lower case), tracked, or null.</summary>
    Task<Principal?> FindPrincipalByEmailAsync(string email, CancellationToken cancellationToken);

    /// <summary>A page of principals, newest first, filtered by status (any of <paramref name="statuses"/>; none given means every status) and by text (e-mail or display name, ignoring case).</summary>
    Task<PrincipalPage> ListPrincipalsAsync(int limit, IdentityPosition? after, IReadOnlyCollection<PrincipalStatus> statuses, string? text, CancellationToken cancellationToken);

    /// <summary>The same with the filter <c>awaitingMove</c>; null leaves it out.</summary>
    Task<PrincipalPage> ListPrincipalsAsync(int limit, IdentityPosition? after, IReadOnlyCollection<PrincipalStatus> statuses, string? text, AwaitingMoveFilter? awaitingMove, CancellationToken cancellationToken);

    /// <summary>How many principals match the filters of <see cref="ListPrincipalsAsync(int, IdentityPosition?, IReadOnlyCollection{PrincipalStatus}, string?, CancellationToken)"/>.</summary>
    Task<int> CountPrincipalsAsync(IReadOnlyCollection<PrincipalStatus> statuses, string? text, CancellationToken cancellationToken);

    /// <summary>The same with the filter <c>awaitingMove</c>; null leaves it out.</summary>
    Task<int> CountPrincipalsAsync(IReadOnlyCollection<PrincipalStatus> statuses, string? text, AwaitingMoveFilter? awaitingMove, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new principal.</summary>
    void AddPrincipal(Principal principal);

    /// <summary>
    /// Saves the pending time of the principal's last sign-in, which is advisory. Returns null when it was saved. When a parallel request wrote the versioned row first, nothing is saved and the status the row has now is
    /// returned (read without tracking, so the stale entity is not returned), which is <see cref="PrincipalStatus.Disabled"/> when the row is gone: the caller admits only an active principal.
    /// </summary>
    Task<PrincipalStatus?> TrySaveLastSeenAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>One tracked role of the current tenant, or null.</summary>
    Task<Role?> GetRoleAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The roles with these ids, not tracked.</summary>
    Task<IReadOnlyList<Role>> GetRolesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>The role with this lower-case name, tracked, or null.</summary>
    Task<Role?> FindRoleByNameAsync(string normalizedName, CancellationToken cancellationToken);

    /// <summary>The ids of the active users that hold the role, ordered by id, at most <paramref name="max"/>.</summary>
    Task<IReadOnlyList<Guid>> GetActiveHolderIdsAsync(Guid roleId, int max, CancellationToken cancellationToken);

    /// <summary>The built-in administrator role of the tenant, tracked, or null.</summary>
    Task<Role?> GetAdministratorRoleAsync(CancellationToken cancellationToken);

    /// <summary>A page of roles, newest first.</summary>
    Task<RolePage> ListRolesAsync(int limit, IdentityPosition? after, CancellationToken cancellationToken);

    /// <summary>How many roles the tenant has.</summary>
    Task<int> CountRolesAsync(CancellationToken cancellationToken);

    /// <summary>Starts tracking a new role.</summary>
    void AddRole(Role role);

    /// <summary>Removes a role.</summary>
    void RemoveRole(Role role);

    /// <summary>The grants of a role, tracked.</summary>
    Task<IReadOnlyList<RoleGrant>> GetGrantsAsync(Guid roleId, CancellationToken cancellationToken);

    /// <summary>The grants of these roles, not tracked.</summary>
    Task<IReadOnlyList<RoleGrant>> GetGrantsOfRolesAsync(IReadOnlyCollection<Guid> roleIds, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new grant.</summary>
    void AddGrant(RoleGrant grant);

    /// <summary>Removes a grant.</summary>
    void RemoveGrant(RoleGrant grant);

    /// <summary>The assignments of a principal, tracked.</summary>
    Task<IReadOnlyList<RoleAssignment>> GetAssignmentsOfPrincipalAsync(Guid principalId, CancellationToken cancellationToken);

    /// <summary>The assignments of these principals, not tracked.</summary>
    Task<IReadOnlyList<RoleAssignment>> GetAssignmentsOfPrincipalsAsync(IReadOnlyCollection<Guid> principalIds, CancellationToken cancellationToken);

    /// <summary>How many principals hold the role.</summary>
    Task<int> CountAssignmentsOfRoleAsync(Guid roleId, CancellationToken cancellationToken);

    /// <summary>How many principals that are not disabled (invited or active) hold the role.</summary>
    Task<int> CountEnabledHoldersOfRoleAsync(Guid roleId, CancellationToken cancellationToken);

    /// <summary>How many active principals (those that can sign in) hold the role.</summary>
    Task<int> CountActiveHoldersOfRoleAsync(Guid roleId, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new assignment.</summary>
    void AddAssignment(RoleAssignment assignment);

    /// <summary>Removes an assignment.</summary>
    void RemoveAssignment(RoleAssignment assignment);

    /// <summary>Whether the principal is a user of the current tenant whose status is active (the built-in Everyone role asks only that).</summary>
    Task<bool> IsActiveUserAsync(Guid principalId, CancellationToken cancellationToken);

    /// <summary>
    /// The id and display name of every active user of the current tenant (agents, invited and disabled users left out), in no particular order. The order and the matching are done by the caller
    /// (<see cref="PrincipalSearch"/>), because the databases disagree on collation and case, and the picker's order must be the same on all of them.
    /// </summary>
    Task<IReadOnlyList<PersonName>> GetActiveUserNamesAsync(CancellationToken cancellationToken);

    /// <summary>What an active principal may do in the current tenant: the administrator flag and the permissions of its roles. Empty for a principal that is not active.</summary>
    Task<EffectiveGrants> GetEffectiveGrantsAsync(Guid principalId, CancellationToken cancellationToken);

    /// <summary>What the groups of the last token reconciled for the principal called for (tracked), or null before the first.</summary>
    Task<GroupRoleRecord?> GetGroupRoleRecordAsync(Guid principalId, CancellationToken cancellationToken);

    /// <summary>How many principals of the current tenant hold the role <paramref name="roleId"/> from groups (the roles their last reconciled token called for).</summary>
    Task<int> CountGroupRoleHoldersAsync(Guid roleId, CancellationToken cancellationToken);

    /// <summary>Starts tracking the first record of a principal's groups.</summary>
    void AddGroupRoleRecord(GroupRoleRecord record);
}
