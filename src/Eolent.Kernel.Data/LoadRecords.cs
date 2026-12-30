using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Domain;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Kernel.Data;

// A record as it is now: deleted or not, and its version; null for an entity without versions.
internal sealed record RecordState(bool Deleted, string? Version);

// What a load reads of the records of an entity it knows only by type. It is here because only the data layer may look past the soft delete filter; the tenant filter stays on.
internal static class LoadRecords
{
    private static readonly MethodInfo States = typeof(LoadRecords).GetMethod(nameof(StatesOfAsync), BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo Values = typeof(LoadRecords).GetMethod(nameof(ValuesOfAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly MethodInfo Live = typeof(LoadRecords).GetMethod(nameof(LiveAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    // The records among ids that exist, deleted ones included.
    public static Task<Dictionary<Guid, RecordState>> ReadAsync(EolentDbContext context, Type type, IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
        => (Task<Dictionary<Guid, RecordState>>)States.MakeGenericMethod(type).Invoke(null, [context, ids, cancellationToken])!;

    // The value of one property of every record of the tenant, deleted ones included, one at a time.
    public static IAsyncEnumerable<(Guid Id, object? Value)> ReadValuesAsync(EolentDbContext context, Type type, string property)
        => (IAsyncEnumerable<(Guid, object?)>)Values.MakeGenericMethod(type).Invoke(null, [context, property])!;

    // Every record of the tenant that is not deleted, one at a time.
    public static IAsyncEnumerable<(Guid Id, object Record)> ReadAllAsync(EolentDbContext context, Type type)
        => (IAsyncEnumerable<(Guid, object)>)Live.MakeGenericMethod(type).Invoke(null, [context])!;

    private static async IAsyncEnumerable<(Guid Id, object Record)> LiveAsync<T>(EolentDbContext context)
        where T : class
    {
        var key = context.Model.FindEntityType(typeof(T))!.FindPrimaryKey()!.Properties[0];
        await foreach (var record in context.Set<T>().AsNoTracking().AsAsyncEnumerable().ConfigureAwait(false))
        {
            yield return ((Guid)key.GetGetter().GetClrValue(record)!, record);
        }
    }

    private static IQueryable<T> All<T>(EolentDbContext context)
        where T : class
        => context.Set<T>().IgnoreQueryFilters([SoftDelete.FilterName]).AsNoTracking();

    private static async Task<Dictionary<Guid, RecordState>> StatesOfAsync<T>(EolentDbContext context, IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
        where T : class
    {
        var key = context.Model.FindEntityType(typeof(T))!.FindPrimaryKey()!.Properties[0].Name;
        var found = new Dictionary<Guid, RecordState>();
        foreach (var record in await All<T>(context).Where(e => ids.Contains(EF.Property<Guid>(e, key))).ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = (Guid)context.Model.FindEntityType(typeof(T))!.FindProperty(key)!.GetGetter().GetClrValue(record)!;
            found[id] = new RecordState(record is ISoftDeletable { IsDeleted: true }, (record as IVersioned)?.Version);
        }

        return found;
    }

    private static async IAsyncEnumerable<(Guid Id, object? Value)> ValuesOfAsync<T>(EolentDbContext context, string property)
        where T : class
    {
        var key = context.Model.FindEntityType(typeof(T))!.FindPrimaryKey()!.Properties[0].Name;
        await foreach (var row in All<T>(context).Where(e => EF.Property<object?>(e, property) != null).Select(e => new { Id = EF.Property<Guid>(e, key), Value = EF.Property<object>(e, property) }).AsAsyncEnumerable().ConfigureAwait(false))
        {
            yield return (row.Id, row.Value);
        }
    }
}
