using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Identity.Domain;

/// <summary>
/// A department of a tenant: a group of people whose records they share (hub ADR 0034, spec/record-access.md). The tenant keeps its departments here; a paid add-on can fill them
/// from the sign-in groups. A department is deactivated, never deleted, so the records that name it stay explainable.
/// </summary>
public sealed class Department : ITenantScoped, IVersioned
{
    /// <summary>The identifier, a UUIDv7.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant the row belongs to.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The name as entered.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The name in lower case: what the unique index of the tenant compares.</summary>
    public string NormalizedName { get; set; } = string.Empty;

    /// <summary>An inactive department cannot be named by a new record and its members do not see its records through it.</summary>
    public bool IsActive { get; set; } = true;

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A person's membership of a department.</summary>
public sealed class DepartmentMember : ITenantScoped
{
    /// <summary>The identifier, a UUIDv7.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant the row belongs to.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The department.</summary>
    public Guid DepartmentId { get; set; }

    /// <summary>The principal (the user).</summary>
    public Guid PrincipalId { get; set; }
}
