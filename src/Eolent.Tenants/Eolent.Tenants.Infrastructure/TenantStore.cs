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
    public async Task<TenantPage> ListAsync(int limit, TenantPosition? after, TenantStatus? status, string? text, CancellationToken cancellationToken)
    {
        // Keyset paging: stable under inserts, no offset to skip. The id breaks ties between items of the same instant.
        var items = Filter(status, text);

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
    public Task<int> CountAsync(TenantStatus? status, string? text, CancellationToken cancellationToken) => Filter(status, text).CountAsync(cancellationToken);

    // The status filter and the text search. Text matches the slug (always lower case) and the name, both compared in lower case, so PostgreSQL (case-sensitive) and SQL Server (usually case-insensitive) agree.
    private IQueryable<Tenant> Filter(TenantStatus? status, string? text)
    {
        IQueryable<Tenant> items = _context.Set<Tenant>().AsNoTracking();
        if (status is { } wanted)
        {
            items = items.Where(e => e.Status == wanted);
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            var needle = text.Trim().ToLowerInvariant();
#pragma warning disable CA1304, CA1311, CA1862 // ToLower() is what EF translates to the database's lower(); the comparison overloads do not translate. Lower-casing both sides gives the same answer everywhere.
            items = items.Where(e => e.Slug.Contains(needle) || e.Name.ToLower().Contains(needle));
#pragma warning restore CA1304, CA1311, CA1862
        }

        return items;
    }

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

/// <summary>The active tenants for the scheduler's <c>perTenant</c> jobs (spec/jobs.md section 4): a suspended tenant gets no scheduled run.</summary>
public sealed class EfActiveTenantList : Eolent.Kernel.Jobs.IActiveTenantList
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the list over the application's context.</summary>
    public EfActiveTenantList(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> ListActiveAsync(CancellationToken cancellationToken) =>
        await _context.Set<Tenant>().AsNoTracking().Where(static t => t.Status == TenantStatus.Active).OrderBy(static t => t.Id).Select(static t => t.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
}
