using System;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data;

/// <summary>
/// The idempotency table: one row per key a caller used in a tenant. Tenant-scoped like any tenant data, so the data layer isolates it. The unique index on tenant, subject and key is what makes two
/// concurrent requests with the same key safe: only one commit wins.
/// </summary>
public sealed class IdempotencyRow : ITenantScoped
{
    /// <summary>The row id.</summary>
    public Guid Id { get; set; }

    /// <inheritdoc />
    public Guid TenantId { get; set; }

    /// <summary>The caller that used the key (the subject of the token).</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>The key.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>The hash of the request that first used the key.</summary>
    public string RequestHash { get; set; } = string.Empty;

    /// <summary>True once the response is stored.</summary>
    public bool Completed { get; set; }

    /// <summary>The stored status.</summary>
    public int Status { get; set; }

    /// <summary>The stored <c>Content-Type</c>.</summary>
    public string? ContentType { get; set; }

    /// <summary>The stored <c>Location</c>.</summary>
    public string? Location { get; set; }

    /// <summary>The stored <c>ETag</c>.</summary>
    public string? ETag { get; set; }

    /// <summary>The stored body.</summary>
    public byte[]? Body { get; set; }

    /// <summary>When the key was first used.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When the row stops counting: shortly after the claim while the request runs, a day after it finished.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    internal static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<IdempotencyRow>(row =>
        {
            row.ToTable("eolent_idempotency");
            row.HasKey(static r => r.Id);
            row.Property(static r => r.Id).ValueGeneratedNever();
            row.Property(static r => r.Subject).HasMaxLength(200).IsRequired();
            row.Property(static r => r.Key).HasMaxLength(Eolent.Kernel.Idempotency.IdempotencyLimits.MaxKeyLength).IsRequired();
            row.Property(static r => r.RequestHash).HasMaxLength(64).IsRequired();
            row.Property(static r => r.ContentType).HasMaxLength(200);
            row.Property(static r => r.Location).HasMaxLength(2000);
            row.Property(static r => r.ETag).HasMaxLength(200);
            row.HasIndex(static r => new { r.TenantId, r.Subject, r.Key }).IsUnique();
            row.HasIndex(static r => r.ExpiresAt);
        });
    }
}
