using System;
using Eolent.Identity.Domain;

namespace Eolent.Identity.Application;

/// <summary>
/// The built-in Everyone role of every tenant (hub ADR 0038, spec/permissions.md section 2). It is not stored: it has no row, no grants and no assignments, because every active user holds it and the
/// permissions it holds are the ones the installed modules declare with <c>heldByEveryone</c>, computed when a check is made. This class gives it the shape of a role so that the roles list and a role by id can
/// show it, read-only: its id is the same in every tenant, and a change to it is refused like a change to the administrator role.
/// </summary>
public static class EveryoneRole
{
    /// <summary>The id of the role, the same in every tenant (it is not a row, so it collides with none).</summary>
    public static readonly Guid Id = Guid.Parse("e0000000-0000-4000-8000-000000000001");

    /// <summary>What the role is for, as the roles list shows it.</summary>
    public const string Description = "Held by every active user of the tenant. It cannot be changed, given or taken away.";

    private static readonly DateTimeOffset Since = DateTimeOffset.UnixEpoch;

    /// <summary>Whether <paramref name="role"/> is the Everyone role.</summary>
    public static bool Is(Role role)
    {
        ArgumentNullException.ThrowIfNull(role);
        return role.Id == Id;
    }

    /// <summary>The role as a read-only value (the same in every tenant; a new object each time, which nothing tracks and nothing can save).</summary>
    public static Role Create()
        => new()
        {
            Id = Id,
            Name = IdentityLimits.EveryoneRoleName,
            NormalizedName = IdentityLimits.EveryoneRoleName.ToLowerInvariant(),
            Description = Description,
            IsAdministrator = false,
            CreatedAt = Since,
            UpdatedAt = Since,
            Version = "everyone",
        };
}
