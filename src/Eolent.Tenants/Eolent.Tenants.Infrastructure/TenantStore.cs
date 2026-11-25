using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Tenants;
using Eolent.Tenants.Application;
using Eolent.Tenants.Domain;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Tenants.Infrastructure;

/// <summary>The tables of the module. The application's migrations create them from the combined model (modules ship no migrations).</summary>
public sealed class TenantsModel : IModuleModel
{
    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<Tenant>(entity =>
        {
            entity.ToTable("tenants_tenants");
            entity.HasKey(static e => e.Id);
            entity.Property(static e => e.Id).ValueGeneratedNever();
            entity.Property(static e => e.Slug).HasMaxLength(TenantSlugRules.MaxLength).IsRequired();
            entity.Property(static e => e.Name).HasMaxLength(TenantRuleLimits.NameLength).IsRequired();
            entity.Property(static e => e.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
            entity.HasIndex(static e => e.Slug).IsUnique();
            entity.HasIndex(static e => e.CreatedAt);
        });
        modelBuilder.Entity<ReleasedSlug>(entity =>
        {
            entity.ToTable("tenants_released_slugs");
            entity.HasKey(static e => e.Slug);
            entity.Property(static e => e.Slug).HasMaxLength(TenantSlugRules.MaxLength);
        });
        modelBuilder.Entity<PendingAdministrator>(entity =>
        {
            entity.ToTable("tenants_pending_administrators");
            entity.HasKey(static e => e.Id);
            entity.Property(static e => e.Id).ValueGeneratedNever();
            entity.Property(static e => e.Email).HasMaxLength(TenantRuleLimits.EmailLength).IsRequired();
            entity.HasIndex(static e => e.CreatedAt);
        });
    }
}

/// <summary>Reads and adds tenants through the application's context. The module's tables are not tenant-filtered (the tenants module is host-level).</summary>
public sealed class EfTenantStore : ITenantStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfTenantStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public Task<Tenant?> GetAsync(Guid id, CancellationToken cancellationToken)
        => _context.Set<Tenant>().SingleOrDefaultAsync(e => e.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Tenant>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = ids.ToList();
        return await _context.Set<Tenant>().AsNoTracking().Where(e => wanted.Contains(e.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<Tenant?> FindBySlugAsync(string slug, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(slug);
        return _context.Set<Tenant>().SingleOrDefaultAsync(e => e.Slug == slug, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Tenant>> SearchAsync(string text, int limit, TenantStatus? status, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        var query = _context.Set<Tenant>().AsNoTracking().Where(e => e.Slug.Contains(text) || e.Name.Contains(text));
        if (status is { } wanted)
        {
            query = query.Where(e => e.Status == wanted);
        }

        return await query.OrderByDescending(static e => e.CreatedAt).ThenByDescending(static e => e.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<TenantPage> ListAsync(int limit, TenantPosition? after, TenantStatus? status, CancellationToken cancellationToken)
    {
        // Keyset paging: stable under inserts, no offset to skip. The id breaks ties between items of the same instant.
        IQueryable<Tenant> items = _context.Set<Tenant>().AsNoTracking();
        if (status is { } wanted)
        {
            items = items.Where(e => e.Status == wanted);
        }

        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = items.Where(e => e.CreatedAt < at || (e.CreatedAt == at && e.Id.CompareTo(id) < 0));
        }

        var rows = await items.OrderByDescending(static e => e.CreatedAt).ThenByDescending(static e => e.Id)
            .Take(limit + 1)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return new TenantPage(rows.Take(limit).ToList(), rows.Count > limit);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(TenantStatus? status, CancellationToken cancellationToken)
        => status is { } wanted
            ? _context.Set<Tenant>().CountAsync(e => e.Status == wanted, cancellationToken)
            : _context.Set<Tenant>().CountAsync(cancellationToken);

    /// <inheritdoc />
    public void Add(Tenant tenant)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        _context.Set<Tenant>().Add(tenant);
    }

    /// <inheritdoc />
    public Task<ReleasedSlug?> GetReleasedAsync(string slug, CancellationToken cancellationToken)
        => _context.Set<ReleasedSlug>().SingleOrDefaultAsync(e => e.Slug == slug, cancellationToken);

    /// <inheritdoc />
    public void AddReleased(ReleasedSlug released)
    {
        ArgumentNullException.ThrowIfNull(released);
        _context.Set<ReleasedSlug>().Add(released);
    }

    /// <inheritdoc />
    public void RemoveReleased(ReleasedSlug released)
    {
        ArgumentNullException.ThrowIfNull(released);
        _context.Set<ReleasedSlug>().Remove(released);
    }

    /// <inheritdoc />
    public Task<PendingAdministrator?> GetPendingAdministratorAsync(Guid tenantId, CancellationToken cancellationToken)
        => _context.Set<PendingAdministrator>().SingleOrDefaultAsync(e => e.Id == tenantId, cancellationToken);

    /// <inheritdoc />
    public void AddPendingAdministrator(PendingAdministrator pending)
    {
        ArgumentNullException.ThrowIfNull(pending);
        _context.Set<PendingAdministrator>().Add(pending);
    }

    /// <inheritdoc />
    public void RemovePendingAdministrator(PendingAdministrator pending)
    {
        ArgumentNullException.ThrowIfNull(pending);
        _context.Set<PendingAdministrator>().Remove(pending);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PendingAdministrator>> GetExpiredPendingAdministratorsAsync(DateTimeOffset before, CancellationToken cancellationToken)
        => await _context.Set<PendingAdministrator>().Where(e => e.CreatedAt < before).ToListAsync(cancellationToken).ConfigureAwait(false);
}
