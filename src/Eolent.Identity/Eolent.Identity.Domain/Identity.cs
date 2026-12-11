using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Identity.Domain;

/// <summary>Where a principal stands (see the plan: invited, active, disabled).</summary>
public enum PrincipalStatus
{
    /// <summary>Invited by an administrator; has not signed in yet, so it has no subject of the identity provider.</summary>
    Invited,

    /// <summary>Can sign in.</summary>
    Active,

    /// <summary>Locked out: its token gets no caller.</summary>
    Disabled,
}

/// <summary>What kind of principal a row is. Only users exist now; the column is there for the agents of a later item.</summary>
public static class PrincipalKinds
{
    /// <summary>A person.</summary>
    public const string User = "user";
}

/// <summary>How a principal came to exist.</summary>
public static class PrincipalSources
{
    /// <summary>An administrator invited it (or the first administrator of a tenant).</summary>
    public const string Invited = "invited";

    /// <summary>It signed in for the first time and the tenant allows auto-provisioning.</summary>
    public const string AutoProvisioned = "autoProvisioned";

    /// <summary>Registered by the development seed.</summary>
    public const string Seed = "seed";
}

/// <summary>
/// A person known to Eolent: the id the kernel sees as <c>sub</c>, the actor in audit entries and events, and the key of grants. The identity provider authenticates the person; this row says who they are inside
/// Eolent, and whether they may sign in. Tenant-scoped, versioned.
/// </summary>
public sealed class Principal : ITenantScoped, IVersioned
{
    /// <summary>The Eolent principal id, a UUIDv7. Immutable.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant the row belongs to; the data layer stamps it.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The kind of principal (<see cref="PrincipalKinds"/>).</summary>
    public string Kind { get; set; } = PrincipalKinds.User;

    /// <summary>The issuer of the identity provider's token; null while only invited.</summary>
    public string? Issuer { get; set; }

    /// <summary>The subject of the identity provider's token; null while only invited.</summary>
    public string? Subject { get; set; }

    /// <summary>The e-mail address, lower case; unique per tenant. Sensitive.</summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>A display name; not authoritative.</summary>
    public string? DisplayName { get; set; }

    /// <summary>Invited, active or disabled.</summary>
    public PrincipalStatus Status { get; set; } = PrincipalStatus.Invited;

    /// <summary>How the row came to exist (<see cref="PrincipalSources"/>).</summary>
    public string Source { get; set; } = PrincipalSources.Invited;

    /// <summary>When the principal was last seen signing in (written at most once an hour).</summary>
    [AuditIgnore]
    public DateTimeOffset? LastSeenAt { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A named set of permissions of a tenant. The administrator role is a system role: its permissions are computed at check time, it cannot be edited or deleted.</summary>
public sealed class Role : ITenantScoped, IVersioned
{
    /// <summary>The identifier, a UUIDv7.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant the row belongs to.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The name as entered.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The name in lower case: what the unique index of the tenant compares, so the same name in another case is the same name on every database.</summary>
    public string NormalizedName { get; set; } = string.Empty;

    /// <summary>What the role is for.</summary>
    public string? Description { get; set; }

    /// <summary>True for the built-in tenant administrator role (one per tenant).</summary>
    public bool IsAdministrator { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One permission granted to a role: a recorded decision (a group grant is expanded by the client into one of these per permission).</summary>
public sealed class RoleGrant : ITenantScoped
{
    /// <summary>The identifier, a UUIDv7.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant the row belongs to.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The role.</summary>
    public Guid RoleId { get; set; }

    /// <summary>The permission name, declared by an installed module with tenant scope.</summary>
    public string Permission { get; set; } = string.Empty;

    /// <summary>When it was granted.</summary>
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A principal holds a role.</summary>
public sealed class RoleAssignment : ITenantScoped
{
    /// <summary>The identifier, a UUIDv7.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant the row belongs to.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The principal.</summary>
    public Guid PrincipalId { get; set; }

    /// <summary>The role.</summary>
    public Guid RoleId { get; set; }

    /// <summary>When it was assigned.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Whether the groups of the principal's token call for it (assignments from groups, hub <c>spec/permissions.md</c> section 2). Audited, so the entry shows which assignments the groups made.</summary>
    public bool FromGroups { get; set; }

    /// <summary>
    /// Whether it exists only because the groups call for it: nobody in the application gave it. Such an assignment goes when the groups no longer call for it; one given by hand stays. Both flags are false
    /// for an assignment made by hand, so a column added to existing rows with its default keeps them as given by hand.
    /// </summary>
    public bool GroupsOnly { get; set; }
}

/// <summary>
/// What the groups of the last token reconciled for a principal called for (hub <c>spec/permissions.md</c> section 2, assignments from groups), kept with the principal: the ids of the roles they resolved
/// to and the <c>iat</c> of that token. Only a token issued later changes anything (newest token wins). Not an entity of the manifest: it is bookkeeping, never shown or audited.
/// </summary>
public sealed class GroupRoleRecord : ITenantScoped
{
    /// <summary>The principal (a user of the tenant).</summary>
    public Guid PrincipalId { get; set; }

    /// <summary>The tenant the row belongs to.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The ids of the roles the groups resolved to, sorted, as a JSON array.</summary>
    public string Roles { get; set; } = "[]";

    /// <summary>The <c>iat</c> of the token, in seconds since the epoch; the concurrency token, so two reconciles of one principal take turns.</summary>
    public long IssuedAt { get; set; }
}

/// <summary>The kinds of <see cref="GroupSighting"/>.</summary>
public static class GroupSightingKinds
{
    /// <summary>A group name that a token carried; <see cref="GroupSighting.Name"/> is the name.</summary>
    public const string Group = "group";

    /// <summary>Tokens without the groups claim; the name is empty.</summary>
    public const string NoClaim = "noclaim";

    /// <summary>A mapping row of the external grant source; the name is <c>scope</c>, <c>resource</c> and <c>verb</c> joined by a line feed, <see cref="GroupSighting.Tokens"/> counts the answers and <see cref="GroupSighting.LastSeenAt"/> is when the source last allowed it.</summary>
    public const string External = "external";

    /// <summary>The time the recording began; the name is empty and <see cref="GroupSighting.LastSeenAt"/> holds it.</summary>
    public const string Since = "since";
}

/// <summary>
/// What tokens carried, for the report of the mapping (hub <c>spec/permissions.md</c> section 2, Checking the mapping): a group name, the tokens without the groups claim, the answers of the external source
/// for one mapping row, and the time recording began. Group names and times only: no principal, tenant or token. Host-level, not tenant-filtered, and not an entity of the manifest: bookkeeping that is never
/// audited. A row nobody has touched for 90 days is dropped.
/// </summary>
public sealed class GroupSighting
{
    /// <summary>The longest name that is kept; a longer group name is cut, and so is an external row's key.</summary>
    public const int MaxNameLength = 200;

    /// <summary>One of <see cref="GroupSightingKinds"/>.</summary>
    public string Kind { get; set; } = GroupSightingKinds.Group;

    /// <summary>The group name (at most 200 characters), the key of an external row, or empty.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>How many tokens (or answers) were recorded; a lower bound, because recording is throttled.</summary>
    public long Tokens { get; set; }

    /// <summary>When a token last carried it (for an external row: when the source last allowed it; absent when it never did).</summary>
    public DateTimeOffset? LastSeenAt { get; set; }

    /// <summary>When the row was last written; a row untouched for 90 days is dropped.</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A person who operates the deployment as a whole, bound to no tenant (a host principal). Host-level (manifest tenancy <c>none</c>): it signs in with a token that has no tenant claim.</summary>
public sealed class HostOperator : IVersioned
{
    /// <summary>The Eolent principal id, a UUIDv7: the <c>sub</c> the kernel sees.</summary>
    public Guid Id { get; set; }

    /// <summary>The issuer of the identity provider's token.</summary>
    public string Issuer { get; set; } = string.Empty;

    /// <summary>The subject of the identity provider's token.</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>A display name; not authoritative.</summary>
    public string? DisplayName { get; set; }

    /// <summary>Active or disabled (<see cref="PrincipalStatus.Invited"/> is not used for operators).</summary>
    public PrincipalStatus Status { get; set; } = PrincipalStatus.Active;

    /// <summary>When the operator was last seen signing in (written at most once an hour).</summary>
    [AuditIgnore]
    public DateTimeOffset? LastSeenAt { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A named set of host permissions. The host administrator role is a system role: its permissions are computed at check time, it cannot be edited or deleted. Host-level.</summary>
public sealed class HostRole : IVersioned
{
    /// <summary>The identifier, a UUIDv7.</summary>
    public Guid Id { get; set; }

    /// <summary>The name as entered.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The name in lower case, what the unique index compares.</summary>
    public string NormalizedName { get; set; } = string.Empty;

    /// <summary>What the role is for.</summary>
    public string? Description { get; set; }

    /// <summary>True for the built-in host administrator role.</summary>
    public bool IsAdministrator { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One host permission granted to a host role.</summary>
public sealed class HostRoleGrant
{
    /// <summary>The identifier, a UUIDv7.</summary>
    public Guid Id { get; set; }

    /// <summary>The host role.</summary>
    public Guid RoleId { get; set; }

    /// <summary>The permission name, declared by an installed module with host scope.</summary>
    public string Permission { get; set; } = string.Empty;

    /// <summary>When it was granted.</summary>
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A host operator holds a host role.</summary>
public sealed class HostRoleAssignment
{
    /// <summary>The identifier, a UUIDv7.</summary>
    public Guid Id { get; set; }

    /// <summary>The host operator.</summary>
    public Guid OperatorId { get; set; }

    /// <summary>The host role.</summary>
    public Guid RoleId { get; set; }

    /// <summary>When it was assigned.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Whether the groups of the operator's token call for it (host roles from groups).</summary>
    public bool FromGroups { get; set; }

    /// <summary>Whether it exists only because the groups call for it; both flags are false for an assignment made by hand (see <see cref="RoleAssignment.GroupsOnly"/>).</summary>
    public bool GroupsOnly { get; set; }
}

/// <summary>What the groups of the last token reconciled for a host operator called for: the ids of the host roles they resolved to and the <c>iat</c> (see <see cref="GroupRoleRecord"/>). Host-level.</summary>
public sealed class HostGroupRoleRecord
{
    /// <summary>The host operator.</summary>
    public Guid OperatorId { get; set; }

    /// <summary>The ids of the host roles the groups resolved to, sorted, as a JSON array.</summary>
    public string Roles { get; set; } = "[]";

    /// <summary>The <c>iat</c> of the token, in seconds since the epoch; the concurrency token.</summary>
    public long IssuedAt { get; set; }
}
