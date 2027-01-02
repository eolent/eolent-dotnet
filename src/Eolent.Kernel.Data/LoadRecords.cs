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
    private const int Page = 10_000;

    private static readonly MethodInfo States = typeof(LoadRecords).GetMethod(nameof(StatesOfAsync), BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo Values = typeof(LoadRecords).GetMethod(nameof(ValuesOfAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly MethodInfo ByIds = typeof(LoadRecords).GetMethod(nameof(RecordsOfAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly MethodInfo Live = typeof(LoadRecords).GetMethod(nameof(LiveAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    // The records among ids that exist, deleted ones included.
    public static Task<Dictionary<Guid, RecordState>> ReadAsync(EolentDbContext context, Type type, IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
        => (Task<Dictionary<Guid, RecordState>>)States.MakeGenericMethod(type).Invoke(null, [context, ids, cancellationToken])!;

    // The records among ids that exist and are not deleted.
    public static Task<Dictionary<Guid, object>> ReadLiveAsync(EolentDbContext context, Type type, IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
        => (Task<Dictionary<Guid, object>>)ByIds.MakeGenericMethod(type).Invoke(null, [context, ids, cancellationToken])!;

    // The value of one property of every record of the tenant, deleted ones included, one at a time.
    public static IAsyncEnumerable<(Guid Id, object? Value)> ReadValuesAsync(EolentDbContext context, Type type, string property)
        => (IAsyncEnumerable<(Guid, object?)>)Values.MakeGenericMethod(type).Invoke(null, [context, property])!;

    // Every record of the tenant that is not deleted, one at a time.
    public static IAsyncEnumerable<(Guid Id, object Record)> ReadAllAsync(EolentDbContext context, Type type)
        => (IAsyncEnumerable<(Guid, object)>)Live.MakeGenericMethod(type).Invoke(null, [context])!;

    // Read in pages by the key: a context that retries holds the whole answer of a query in memory, and a load has as many records as the old system had rows.
    private static async IAsyncEnumerable<(Guid Id, object Record)> LiveAsync<T>(EolentDbContext context)
        where T : class
    {
        var key = context.Model.FindEntityType(typeof(T))!.FindPrimaryKey()!.Properties[0];
        var name = key.Name;
        Guid? last = null;
        while (true)
        {
            var records = context.Set<T>().AsNoTracking();
            if (last is { } after)
            {
                records = records.Where(e => EF.Property<Guid>(e, name).CompareTo(after) > 0);
            }

            var page = await records.OrderBy(e => EF.Property<Guid>(e, name)).Take(Page).ToListAsync().ConfigureAwait(false);
            foreach (var record in page)
            {
                yield return ((Guid)key.GetGetter().GetClrValue(record)!, record);
            }

            if (page.Count < Page)
            {
                yield break;
            }

            last = (Guid)key.GetGetter().GetClrValue(page[^1])!;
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
            // A line has no version: a fingerprint of what is stored says whether somebody changed it.
            var version = record is IRecordLine ? LineFingerprint.Of(context.Model.FindEntityType(typeof(T))!, record) : (record as IVersioned)?.Version;
            found[id] = new RecordState(record is ISoftDeletable { IsDeleted: true }, version);
        }

        return found;
    }

    private static async Task<Dictionary<Guid, object>> RecordsOfAsync<T>(EolentDbContext context, IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
        where T : class
    {
        var key = context.Model.FindEntityType(typeof(T))!.FindPrimaryKey()!.Properties[0];
        var name = key.Name;
        var records = await context.Set<T>().AsNoTracking().Where(e => ids.Contains(EF.Property<Guid>(e, name))).ToListAsync(cancellationToken).ConfigureAwait(false);
        return records.ToDictionary(r => (Guid)key.GetGetter().GetClrValue(r)!, static r => (object)r);
    }

    private static async IAsyncEnumerable<(Guid Id, object? Value)> ValuesOfAsync<T>(EolentDbContext context, string property)
        where T : class
    {
        var key = context.Model.FindEntityType(typeof(T))!.FindPrimaryKey()!.Properties[0].Name;
        Guid? last = null;
        while (true)
        {
            var records = All<T>(context).Where(e => EF.Property<object?>(e, property) != null);
            if (last is { } after)
            {
                records = records.Where(e => EF.Property<Guid>(e, key).CompareTo(after) > 0);
            }

            var page = await records.OrderBy(e => EF.Property<Guid>(e, key)).Take(Page).Select(e => new { Id = EF.Property<Guid>(e, key), Value = EF.Property<object>(e, property) }).ToListAsync().ConfigureAwait(false);
            foreach (var row in page)
            {
                yield return (row.Id, row.Value);
            }

            if (page.Count < Page)
            {
                yield break;
            }

            last = page[^1].Id;
        }
    }
}
