using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using AppPrefix.ModuleName.Application;
using AppPrefix.ModuleName.Domain;
using Microsoft.EntityFrameworkCore;

namespace AppPrefix.ModuleName.Infrastructure;

/// <summary>The table of the entity. The application's migrations create them from the combined model (modules ship no migrations).</summary>
public sealed class EntityNameModel : IModuleModel
{
    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<EntityName>(entity =>
        {
            entity.ToTable("modulekey_entityplural");
            entity.HasKey(static e => e.Id);
            entity.Property(static e => e.Id).ValueGeneratedNever();
            entity.Property(static e => e.Name).HasMaxLength(CreateEntityNameValidator.NameLength).IsRequired();
            entity.HasIndex(static e => new { e.TenantId, e.Name });
            entity.HasIndex(static e => new { e.TenantId, e.CreatedAt });
        });
    }
}

/// <summary>Reads and adds entities through the application's context: the tenant filter of the data layer decides what exists.</summary>
public sealed class EfEntityNameStore : IEntityNameStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfEntityNameStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public Task<EntityName?> GetAsync(Guid id, CancellationToken cancellationToken)
        => _context.Set<EntityName>().SingleOrDefaultAsync(e => e.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<EntityName>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = ids.ToList();
        return await _context.Set<EntityName>().AsNoTracking().Where(e => wanted.Contains(e.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<EntityName>> SearchAsync(string text, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        return await _context.Set<EntityName>().AsNoTracking()
            .Where(e => e.Name.Contains(text))
            .OrderBy(static e => e.Name).ThenBy(static e => e.Id)
            .Take(limit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<EntityNamePage> ListAsync(int limit, EntityNamePosition? after, IReadOnlyCollection<Guid>? ids, CancellationToken cancellationToken)
    {
        // Keyset paging: stable under inserts, no offset to skip. The id breaks ties between items of the same instant.
        var items = Filtered(_context.Set<EntityName>().AsNoTracking(), ids);
        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = items.Where(e => e.CreatedAt < at || (e.CreatedAt == at && e.Id.CompareTo(id) < 0));
        }

        var rows = await items.OrderByDescending(static e => e.CreatedAt).ThenByDescending(static e => e.Id)
            .Take(limit + 1)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return new EntityNamePage(rows.Take(limit).ToList(), rows.Count > limit);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(IReadOnlyCollection<Guid>? ids, CancellationToken cancellationToken) => Filtered(_context.Set<EntityName>(), ids).CountAsync(cancellationToken);

    // filter[id]: the rows that have one of the ids.
    private static IQueryable<EntityName> Filtered(IQueryable<EntityName> items, IReadOnlyCollection<Guid>? ids)
    {
        if (ids is null)
        {
            return items;
        }

        var wanted = ids.ToList();
        return items.Where(e => wanted.Contains(e.Id));
    }

    /// <inheritdoc />
    public void Add(EntityName entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        _context.Set<EntityName>().Add(entity);
    }
}
