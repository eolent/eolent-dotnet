using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data;

/// <summary>What the history operation of an entity asks the data layer (spec/history.md). The entity's key is a <see cref="Guid"/> property <c>Id</c>.</summary>
public static class RecordHistoryQueries
{
    /// <summary>Whether the caller sees a record with this id: the filters of tenant, soft delete and record access apply, as to its read.</summary>
    public static Task<bool> HasRecordAsync<TEntity>(this EolentDbContext context, Guid id, CancellationToken cancellationToken)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Set<TEntity>().AsNoTracking().AnyAsync(e => EF.Property<Guid>(e, "Id") == id, cancellationToken);
    }

    /// <summary>The names of those of these records that the caller sees, by id; deleted ones only when <paramref name="includeDeleted"/> says so.</summary>
    public static async Task<IReadOnlyDictionary<Guid, string>> RecordNamesAsync<TEntity>(
        this EolentDbContext context, IReadOnlyCollection<Guid> ids, Expression<Func<TEntity, string?>> name, bool includeDeleted, CancellationToken cancellationToken)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(name);
        var wanted = ids.ToList();
        var records = (includeDeleted ? context.Set<TEntity>().IgnoreQueryFilters([SoftDelete.FilterName]) : context.Set<TEntity>()).AsNoTracking().Where(e => wanted.Contains(EF.Property<Guid>(e, "Id")));
        var entity = name.Parameters[0];
        var id = Expression.Call(typeof(EF), nameof(EF.Property), [typeof(Guid)], entity, Expression.Constant("Id"));
        var row = Expression.MemberInit(
            Expression.New(typeof(Named)),
            Expression.Bind(typeof(Named).GetProperty(nameof(Named.Id))!, id),
            Expression.Bind(typeof(Named).GetProperty(nameof(Named.Name))!, name.Body));
        var rows = await records.Select(Expression.Lambda<Func<TEntity, Named>>(row, entity)).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Where(static r => !string.IsNullOrEmpty(r.Name)).ToDictionary(static r => r.Id, static r => r.Name!);
    }

    private sealed class Named
    {
        public Guid Id { get; set; }

        public string? Name { get; set; }
    }
}
