using System;
using Eolent.Kernel.Numbering;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data;

/// <summary>
/// The sequences table: one row per series of numbers of a tenant. Tenant-scoped like any tenant data. The counter is advanced by the data layer with one atomic statement inside the transaction of the save that uses it
/// (the statement holds the row until the transaction ends, so concurrent savers of the same series queue up and the numbers have no gaps).
/// </summary>
public sealed class SequenceRow : ITenantScoped
{
    /// <summary>The row id.</summary>
    public Guid Id { get; set; }

    /// <inheritdoc />
    public Guid TenantId { get; set; }

    /// <summary>The key of the series.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>The counter handed out last (the first counter minus one for a new series).</summary>
    public long Current { get; set; }

    internal const string TableName = "eolent_sequences";

    internal static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SequenceRow>(row =>
        {
            row.ToTable(TableName);
            row.HasKey(static r => r.Id);
            row.Property(static r => r.Id).ValueGeneratedNever();
            row.Property(static r => r.Key).HasMaxLength(SequenceLimits.MaxKeyLength).IsRequired();
            row.HasIndex(static r => new { r.TenantId, r.Key }).IsUnique();
        });
    }
}
