using System;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data;

/// <summary>Where the load from one old system stands in a tenant: what its last run did, what the last check found and whether it is closed (spec/load.md sections 9.5 and 12). It holds no personal data.</summary>
public sealed class LoadStateRow : ITenantScoped
{
    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The short name of the old system.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>The number of the last run that wrote.</summary>
    public int Run { get; set; }

    /// <summary>Whether that run ended.</summary>
    public bool Finished { get; set; }

    /// <summary>The run that the last check looked at; null before any check.</summary>
    public int? CheckedRun { get; set; }

    /// <summary>The fingerprint of the mapping that the last check used.</summary>
    public string? CheckedMapping { get; set; }

    /// <summary>Whether the last check passed.</summary>
    public bool Passed { get; set; }

    /// <summary>Whether the load is closed.</summary>
    public bool Closed { get; set; }

    /// <summary>What the last run that ended did, as JSON: counts and the like, no value and no identifier of an old record.</summary>
    public string? Outcome { get; set; }
}

/// <summary>
/// One line of what the last run said about an old row: a rejection, a conflict or another thing it lists. The next run of the source replaces these lines. It holds the legacy identifier, which can be personal data; an erasure removes the lines of the record it erases. A row that has no record, such as a rejected one, is not reached by any erasure: its line stays until the next run, also after close, because check reads it.
/// </summary>
public sealed class LoadLineRow : ITenantScoped
{
    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The short name of the old system.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>The place of the line in the run.</summary>
    public int Number { get; set; }

    /// <summary><c>rejected</c>, <c>conflict</c> or <c>listed</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The entity, or the table of the old users.</summary>
    public string Entity { get; set; } = string.Empty;

    /// <summary>The SHA-256 of the legacy identifier.</summary>
    public string LegacyKey { get; set; } = string.Empty;

    /// <summary>The old row; empty when it has no usable key.</summary>
    public string LegacyId { get; set; } = string.Empty;

    /// <summary>The field, when the line is of one.</summary>
    public string Field { get; set; } = string.Empty;

    /// <summary>The code.</summary>
    public string Code { get; set; } = string.Empty;
}

internal static class LoadStateModel
{
    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<LoadStateRow>(entity =>
        {
            entity.ToTable("eolent_load_state");
            entity.HasKey(static r => new { r.TenantId, r.Source });
            entity.Property(static r => r.Source).HasMaxLength(100);
            entity.Property(static r => r.CheckedMapping).HasMaxLength(64);
        });
        modelBuilder.Entity<LoadLineRow>(entity =>
        {
            entity.ToTable("eolent_load_line");
            entity.HasKey(static r => new { r.TenantId, r.Source, r.Number });
            entity.Property(static r => r.Source).HasMaxLength(100);
            entity.Property(static r => r.Number).ValueGeneratedNever();
            entity.Property(static r => r.Kind).HasMaxLength(20);
            entity.Property(static r => r.Entity).HasMaxLength(200);
            entity.Property(static r => r.LegacyKey).HasMaxLength(64);
            entity.Property(static r => r.LegacyId).HasMaxLength(100);
            entity.Property(static r => r.Code).HasMaxLength(200);
            entity.HasIndex(static r => new { r.TenantId, r.Entity, r.LegacyKey }).HasDatabaseName("ix_eolent_load_line_row");
        });
    }
}
