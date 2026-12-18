using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Audit.Application;
using Eolent.Audit.Domain;
using Eolent.Kernel.Data;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Audit.Infrastructure;

/// <summary>Reads the tenant log through the application's context: the tenant filter of the data layer decides what exists, and the set is read-only.</summary>
public sealed class EfAuditLogReader : IAuditLogReader
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the reader.</summary>
    public EfAuditLogReader(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public Task<AuditEntry?> GetAsync(Guid id, CancellationToken cancellationToken)
        => _context.Set<AuditEntry>().AsNoTracking().SingleOrDefaultAsync(e => e.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<AuditPage> ListAsync(AuditListQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var filtered = Apply(_context.Set<AuditEntry>().AsNoTracking(), query.Filter);
        int? total = query.IncludeTotal ? await filtered.CountAsync(cancellationToken).ConfigureAwait(false) : null;

        // Keyset paging: stable under inserts, no offset to skip. The id breaks ties between entries of the same instant.
        if (query.After is { } after)
        {
            var (at, id) = (after.OccurredAt, after.Id);
            filtered = query.Descending
                ? filtered.Where(e => e.OccurredAt < at || (e.OccurredAt == at && e.Id.CompareTo(id) < 0))
                : filtered.Where(e => e.OccurredAt > at || (e.OccurredAt == at && e.Id.CompareTo(id) > 0));
        }

        var ordered = query.Descending
            ? filtered.OrderByDescending(static e => e.OccurredAt).ThenByDescending(static e => e.Id)
            : filtered.OrderBy(static e => e.OccurredAt).ThenBy(static e => e.Id);
        var rows = await ordered.Take(query.Limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new AuditPage(rows.Take(query.Limit).ToList(), rows.Count > query.Limit, total);
    }

    private static IQueryable<AuditEntry> Apply(IQueryable<AuditEntry> entries, AuditFilter f)
    {
        if (f.OccurredAtGte is { } gte)
        {
            entries = entries.Where(e => e.OccurredAt >= gte);
        }

        if (f.OccurredAtGt is { } gt)
        {
            entries = entries.Where(e => e.OccurredAt > gt);
        }

        if (f.OccurredAtLte is { } lte)
        {
            entries = entries.Where(e => e.OccurredAt <= lte);
        }

        if (f.OccurredAtLt is { } lt)
        {
            entries = entries.Where(e => e.OccurredAt < lt);
        }

        if (f.ActorIds.Count > 0)
        {
            var ids = f.ActorIds.Select(static i => (Guid?)i).ToList();
            entries = entries.Where(e => ids.Contains(e.ActorId));
        }

        if (f.OnBehalfOfIds.Count > 0)
        {
            var ids = f.OnBehalfOfIds.Select(static i => (Guid?)i).ToList();
            entries = entries.Where(e => ids.Contains(e.OnBehalfOfId));
        }

        if (f.ActorTypes.Count > 0)
        {
            var values = f.ActorTypes.ToList();
            entries = entries.Where(e => values.Contains(e.ActorType));
        }

        if (f.Kinds.Count > 0)
        {
            var values = f.Kinds.ToList();
            entries = entries.Where(e => values.Contains(e.Kind));
        }

        if (f.Outcomes.Count > 0)
        {
            var values = f.Outcomes.ToList();
            entries = entries.Where(e => values.Contains(e.Outcome));
        }

        if (f.Operations.Count > 0)
        {
            var values = f.Operations.ToList();
            entries = entries.Where(e => values.Contains(e.Operation!));
        }

        if (f.ResourceTypes.Count > 0)
        {
            var values = f.ResourceTypes.ToList();
            entries = entries.Where(e => values.Contains(e.ResourceType!));
        }

        if (f.HiddenResourceTypes.Count > 0)
        {
            var hidden = f.HiddenResourceTypes.ToList();
            entries = entries.Where(e => e.ResourceType == null || !hidden.Contains(e.ResourceType));
        }

        if (f.ResourceIds.Count > 0)
        {
            var values = f.ResourceIds.ToList();
            entries = entries.Where(e => values.Contains(e.ResourceId!));
        }

        if (f.TraceIds.Count > 0)
        {
            var values = f.TraceIds.ToList();
            entries = entries.Where(e => values.Contains(e.TraceId));
        }

        return entries;
    }
}
