using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Audit.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Data;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Audit.Infrastructure;

/// <summary>The history of one record, from the tenant log: the tenant filter of the data layer decides what exists. It bypasses the log's own record access rule, because the caller has read the record itself.</summary>
public sealed class EfRecordHistoryReader : IRecordHistoryReader
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the reader.</summary>
    public EfRecordHistoryReader(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public async Task<HistoryEntries> ReadAsync(string resourceType, string resourceId, int limit, HistoryPosition? after, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceType);
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        var kinds = new[] { "create", "update", "delete", "restore", "action" };
        var entries = _context.Set<AuditEntry>().AsNoTracking()
            .Where(e => e.Outcome == "succeeded" && kinds.Contains(e.Kind))
            .Where(e => (e.ResourceType == resourceType && e.ResourceId == resourceId) || (e.ParentType == resourceType && e.ParentId == resourceId));
        if (after is not null)
        {
            var (at, id) = (after.OccurredAt, after.Id);
            entries = entries.Where(e => e.OccurredAt < at || (e.OccurredAt == at && e.Id.CompareTo(id) < 0));
        }

        var rows = await entries.OrderByDescending(static e => e.OccurredAt).ThenByDescending(static e => e.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new HistoryEntries([.. rows.Take(limit).Select(static e => new HistoryEntry(e.OccurredAt, e.Id, e.Json))], rows.Count > limit);
    }
}
