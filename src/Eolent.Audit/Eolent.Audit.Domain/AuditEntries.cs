using System;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Audit.Domain;

/// <summary>
/// The columns the log filters on, and the whole entry as JSON (spec/audit.md section 2). The entry is written once from an audit event and never changed.
/// </summary>
public abstract class AuditRecord : IAppendOnly
{
    /// <summary>The entry id, which is the id of its event.</summary>
    public Guid Id { get; set; }

    /// <summary>When the change was committed.</summary>
    public DateTimeOffset OccurredAt { get; set; }

    /// <summary>The actor type: <c>user</c>, <c>agent</c> or <c>system</c>.</summary>
    public string ActorType { get; set; } = string.Empty;

    /// <summary>The actor id, absent for <c>system</c>.</summary>
    public Guid? ActorId { get; set; }

    /// <summary>The user an agent acted for.</summary>
    public Guid? OnBehalfOfId { get; set; }

    /// <summary>The kind of the entry.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The outcome: <c>succeeded</c> or <c>denied</c>.</summary>
    public string Outcome { get; set; } = string.Empty;

    /// <summary>The <c>operationId</c>, when the change came through the API.</summary>
    public string? Operation { get; set; }

    /// <summary>The type of the resource, for example <c>Identity.User</c>.</summary>
    public string? ResourceType { get; set; }

    /// <summary>The id of the resource.</summary>
    public string? ResourceId { get; set; }

    /// <summary>The type of the record that a line belongs to (spec/lines.md section 8).</summary>
    public string? ParentType { get; set; }

    /// <summary>The id of the record that a line belongs to.</summary>
    public string? ParentId { get; set; }

    /// <summary>The trace id of the request or job.</summary>
    public string TraceId { get; set; } = string.Empty;

    /// <summary>The entry exactly as the event carried it, in the form of spec/audit.md section 2.</summary>
    public string Json { get; set; } = string.Empty;
}

/// <summary>An entry of a tenant's log. Tenant-scoped like any tenant data, so it is never visible to another tenant.</summary>
public sealed class AuditEntry : AuditRecord, ITenantScoped
{
    /// <summary>The tenant the entry concerns.</summary>
    public Guid TenantId { get; set; }
}

/// <summary>An entry with no tenant: a change to data that belongs to the deployment. Only host operators read the host store.</summary>
public sealed class HostAuditEntry : AuditRecord
{
}
