using System;
using System.Text.RegularExpressions;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Tenants.Domain;

/// <summary>
/// A tenant: an isolated customer space inside one deployment (spec/tenancy.md section 1). The tenants module is host-level, so the entity is not tenant-scoped (manifest tenancy <c>none</c>); it is versioned,
/// so a change made against a stale copy fails.
/// </summary>
public sealed class Tenant : IVersioned
{
    /// <summary>The immutable identifier, a UUIDv7 from <c>IIdGenerator</c>. Never reused: a tenant is never deleted.</summary>
    public Guid Id { get; set; }

    /// <summary>The DNS label that selects the tenant by host name; unique, lower case.</summary>
    public string Slug { get; set; } = string.Empty;

    /// <summary>The display name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Active or suspended.</summary>
    public TenantStatus Status { get; set; } = TenantStatus.Active;

    /// <summary>When the tenant was last suspended; null while it is active. Informational.</summary>
    public DateTimeOffset? SuspendedAt { get; set; }

    /// <summary>When the tenant was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token and the version the API shows; the data layer sets it on every change.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change: kept out of the change sets of the audit entries.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A slug that a tenant gave up by a rename. It cannot be taken by another tenant until the cooldown has passed, because another instance may still map it to the old tenant (see the module's plan).</summary>
public sealed class ReleasedSlug
{
    /// <summary>The slug that was given up (the key).</summary>
    public string Slug { get; set; } = string.Empty;

    /// <summary>The tenant that gave it up; it may take it back at once.</summary>
    public Guid TenantId { get; set; }

    /// <summary>When it was given up.</summary>
    public DateTimeOffset ReleasedAt { get; set; }
}

/// <summary>
/// The address of the first administrator of a new tenant, kept only until the identity module takes it over (and at most the configured lifetime): it never enters the event or the outbox.
/// </summary>
public sealed class PendingAdministrator
{
    /// <summary>The tenant it belongs to (one row per tenant, so this is also the key).</summary>
    public Guid Id { get; set; }

    /// <summary>The e-mail address, lower case. Sensitive.</summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>The rules for a tenant slug (spec/tenancy.md section 1).</summary>
public static partial class TenantSlugRules
{
    /// <summary>The shortest slug.</summary>
    public const int MinLength = 3;

    /// <summary>The longest slug: a DNS label.</summary>
    public const int MaxLength = 63;

    /// <summary>Whether <paramref name="slug"/> is lower case letters, digits and hyphens, 3 to 63 characters, not starting or ending with a hyphen.</summary>
    public static bool IsValid(string? slug) => slug is not null && slug.Length is >= MinLength and <= MaxLength && Pattern().IsMatch(slug);

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
