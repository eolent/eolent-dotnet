using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Identity.Contracts;

/// <summary>What another module learns about a principal of the current tenant.</summary>
/// <param name="Id">The Eolent principal id.</param>
/// <param name="DisplayName">The display name, or null.</param>
public sealed record PrincipalSummary(Guid Id, string? DisplayName);

/// <summary>The lookup other modules use instead of reading this module's tables (ADR 0009, rule 2). It returns only what the current tenant owns.</summary>
public interface IPrincipalLookup
{
    /// <summary>The most ids <see cref="GetManyAsync"/> accepts.</summary>
    public const int MaxItems = 200;

    /// <summary>One principal by id, or null when the current tenant has none.</summary>
    Task<PrincipalSummary?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The principals with these ids (at most <see cref="MaxItems"/>); an unknown id is left out.</summary>
    Task<IReadOnlyList<PrincipalSummary>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);
}

/// <summary>The names of the events of the module. Their data carries ids and names, never an e-mail address.</summary>
public static class IdentityEvents
{
    /// <summary>A user was invited.</summary>
    public const string UserInvited = "identity.user.invited";

    /// <summary>A user signed in for the first time and was bound to its invitation (or created by auto-provisioning).</summary>
    public const string UserActivated = "identity.user.activated";

    /// <summary>A user was disabled.</summary>
    public const string UserDisabled = "identity.user.disabled";

    /// <summary>A user was enabled again.</summary>
    public const string UserEnabled = "identity.user.enabled";

    /// <summary>A role was created.</summary>
    public const string RoleCreated = "identity.role.created";

    /// <summary>A role was deleted.</summary>
    public const string RoleDeleted = "identity.role.deleted";

    /// <summary>The permissions of a role changed.</summary>
    public const string RoleGrantsChanged = "identity.role.grants-changed";

    /// <summary>A role was assigned to a user.</summary>
    public const string RoleAssigned = "identity.role.assigned";

    /// <summary>A role was taken from a user.</summary>
    public const string RoleUnassigned = "identity.role.unassigned";
}

/// <summary>The data of the user events.</summary>
/// <param name="UserId">The principal.</param>
public sealed record UserEventData(Guid UserId);

/// <summary>The data of the role events.</summary>
/// <param name="RoleId">The role.</param>
/// <param name="Name">Its name.</param>
public sealed record RoleEventData(Guid RoleId, string Name);

/// <summary>The data of the role assignment events.</summary>
/// <param name="UserId">The principal.</param>
/// <param name="RoleId">The role.</param>
public sealed record RoleAssignmentEventData(Guid UserId, Guid RoleId);
