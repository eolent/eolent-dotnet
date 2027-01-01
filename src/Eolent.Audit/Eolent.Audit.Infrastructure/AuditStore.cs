using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Audit.Application;
using Eolent.Audit.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Audit.Infrastructure;

/// <summary>The tables of the log. The application's migrations create them from the combined model (modules ship no migrations).</summary>
public sealed class AuditModel : IModuleModel
{
    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<AuditEntry>(entity =>
        {
            entity.ToTable("eolent_audit_entries");
            Configure(entity);
        });
        modelBuilder.Entity<HostAuditEntry>(entity =>
        {
            entity.ToTable("eolent_audit_host_entries");
            Configure(entity);
        });
    }

    private static void Configure<T>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<T> entity)
        where T : AuditRecord
    {
        entity.HasKey(static e => e.Id);
        entity.Property(static e => e.Id).ValueGeneratedNever();
        entity.Property(static e => e.ActorType).HasMaxLength(16).IsRequired();
        entity.Property(static e => e.Kind).HasMaxLength(16).IsRequired();
        entity.Property(static e => e.Outcome).HasMaxLength(16).IsRequired();
        entity.Property(static e => e.Operation).HasMaxLength(Eolent.Kernel.Audit.AuditLimits.Operation);
        entity.Property(static e => e.ResourceType).HasMaxLength(Eolent.Kernel.Audit.AuditLimits.ResourceType);
        entity.Property(static e => e.ResourceId).HasMaxLength(Eolent.Kernel.Audit.AuditLimits.ResourceId);
        entity.Property(static e => e.ParentType).HasMaxLength(Eolent.Kernel.Audit.AuditLimits.ResourceType);
        entity.Property(static e => e.ParentId).HasMaxLength(Eolent.Kernel.Audit.AuditLimits.ResourceId);
        entity.Property(static e => e.TraceId).HasMaxLength(Eolent.Kernel.Audit.AuditLimits.TraceId).IsRequired();
        entity.Property(static e => e.Json).IsRequired();
        entity.HasIndex(static e => e.OccurredAt);
        entity.HasIndex(static e => e.TraceId);
        entity.HasIndex(static e => new { e.ResourceType, e.ResourceId });
        entity.HasIndex(static e => e.ActorId);
        entity.HasIndex(static e => new { e.ParentType, e.ParentId });
    }
}

/// <summary>Writes entries through the application's context. A write is an insert only; an entry whose id is already in the log is a redelivery and is ignored.</summary>
public sealed class EfAuditStore : IAuditStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the delivery scope.</summary>
    public EfAuditStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public Task<bool> AppendAsync(AuditEntry entry, CancellationToken cancellationToken) => AppendAsync(_context.Set<AuditEntry>(), entry, cancellationToken);

    /// <inheritdoc />
    public Task<bool> AppendHostAsync(HostAuditEntry entry, CancellationToken cancellationToken) => AppendAsync(_context.Set<HostAuditEntry>(), entry, cancellationToken);

    private async Task<bool> AppendAsync<T>(DbSet<T> set, T entry, CancellationToken cancellationToken)
        where T : AuditRecord
    {
        // The set is filtered by the tenant of the delivery, so an entry of another tenant with the same id is not found here and the insert below fails on the key: that is refused, not ignored.
        if (await set.AnyAsync(e => e.Id == entry.Id, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        set.Add(entry);
        try
        {
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is DbUpdateException or UniqueViolationException)
        {
            // Two deliveries of the same event may have raced: the other one wrote the entry. Any other failure (another tenant's entry with this id, a database error) is refused.
            _context.Entry(entry).State = EntityState.Detached;
            if (await ExistsAfterFailureAsync(set, entry, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            throw;
        }
    }

    private static async Task<bool> ExistsAfterFailureAsync<T>(DbSet<T> set, T entry, CancellationToken cancellationToken)
        where T : AuditRecord
        => await set.AsNoTracking().AnyAsync(e => e.Id == entry.Id, cancellationToken).ConfigureAwait(false);
}
