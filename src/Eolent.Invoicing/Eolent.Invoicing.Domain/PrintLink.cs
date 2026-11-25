using System;

namespace Eolent.Invoicing.Domain;

/// <summary>
/// The print link of a confirmed invoice (PRD I12): a one-minute, single-use credential for the printable page. Only the hash of the secret is stored. The row is not tenant-scoped in the data layer, because the
/// request that opens it has no credential and no tenant: the link names its tenant and the page is loaded in it.
/// </summary>
public sealed class PrintLink
{
    /// <summary>How long a link is valid after it is created (PRD I12b).</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant of the invoice.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The invoice the link opens.</summary>
    public Guid InvoiceId { get; set; }

    /// <summary>The SHA-256 hash of the secret part of the URL.</summary>
    public byte[] TokenHash { get; set; } = [];

    /// <summary>When the link was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When it stops being valid: <see cref="CreatedAt"/> plus <see cref="Lifetime"/>.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>When it was consumed; null until then.</summary>
    public DateTimeOffset? UsedAt { get; set; }
}
