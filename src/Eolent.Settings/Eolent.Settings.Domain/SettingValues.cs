using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Tenants;

namespace Eolent.Settings.Domain;

/// <summary>
/// A value of a declared setting stored for one tenant (<see cref="UserId"/> the nil UUID) or for one user in a tenant. A secret setting's value is the protected text, never the plain value.
/// Its changes are audited by the module as an <c>update</c> of the setting, named by the setting's name (spec/settings.md section 3), not by the row.
/// </summary>
public sealed class SettingValue : ITenantScoped, IAuditedByModule
{
    /// <summary>The row's id.</summary>
    public Guid Id { get; set; }

    /// <inheritdoc />
    public Guid TenantId { get; set; }

    /// <summary>The setting's name as declared in a manifest.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The user the value belongs to, or the nil UUID for the tenant's own value (a nil UUID, not NULL, so the unique key is the same on every database).</summary>
    public Guid UserId { get; set; }

    /// <summary>The value as JSON text.</summary>
    public string Value { get; set; } = string.Empty;

    /// <summary>When the value was last set.</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A value of a declared setting stored for the deployment (the global level). Audited like <see cref="SettingValue"/>.</summary>
public sealed class HostSettingValue : IAuditedByModule
{
    /// <summary>The row's id.</summary>
    public Guid Id { get; set; }

    /// <summary>The setting's name as declared in a manifest.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The value as JSON text.</summary>
    public string Value { get; set; } = string.Empty;

    /// <summary>When the value was last set.</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}
