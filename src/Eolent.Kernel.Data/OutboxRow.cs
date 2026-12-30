using System;
using Eolent.Kernel.Loading;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data;

/// <summary>
/// The outbox table: one row per event, written in the same transaction as the change that caused it. It is not tenant-scoped
/// as a table (the dispatcher runs with no tenant); each row carries the tenant id of its event.
/// </summary>
public sealed class OutboxRow : IOutboundRow
{
    /// <summary>The event id.</summary>
    public Guid Id { get; set; }

    /// <summary>The event type, for diagnostics and filtering.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>The tenant of the event, when it has one.</summary>
    public Guid? TenantId { get; set; }

    /// <summary>The event in CloudEvents JSON structured mode.</summary>
    public string Json { get; set; } = string.Empty;

    /// <summary>When the row was written.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When the next delivery attempt is due.</summary>
    public DateTimeOffset DueAt { get; set; }

    /// <summary>How many deliveries failed so far.</summary>
    public int Attempts { get; set; }

    /// <summary>When every subscriber handled the event; null while it is waiting.</summary>
    public DateTimeOffset? DeliveredAt { get; set; }

    /// <summary>True when the event failed too often and is left for an operator.</summary>
    public bool Dead { get; set; }

    /// <summary>The reason of the last failed delivery.</summary>
    public string? LastError { get; set; }

    internal static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OutboxRow>(row =>
        {
            row.ToTable("eolent_outbox");
            row.HasKey(static r => r.Id);
            row.Property(static r => r.Type).HasMaxLength(200).IsRequired();
            row.Property(static r => r.Json).IsRequired();
            row.Property(static r => r.LastError).HasMaxLength(2000);
            // The dispatcher's query filters on Dead and DeliveredAt and orders by DueAt: this index serves both.
            row.HasIndex(static r => new { r.Dead, r.DeliveredAt, r.DueAt });
        });
    }
}
