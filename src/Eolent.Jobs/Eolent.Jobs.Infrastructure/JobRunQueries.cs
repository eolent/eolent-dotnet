using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Jobs.Application;
using Eolent.Jobs.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Jobs.Infrastructure;

/// <summary>
/// The API's reads of runs and schedule states. The run table is not filtered by the data layer (it holds every tenant's runs and the host's), so every query here starts with the tenant key it was
/// given, and nothing else in the module reads the table for the API. Tests check that a tenant reads no run of another tenant or of the host.
/// </summary>
public sealed class JobRunQueries : IJobRunReader
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the reader.</summary>
    public JobRunQueries(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public async Task<JobRun?> GetAsync(Guid tenantKey, Guid id, CancellationToken cancellationToken)
    {
        var row = await Of(tenantKey).SingleOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        return row is null ? null : EfJobRunStore.Run(row);
    }

    /// <inheritdoc />
    public async Task<JobRunPage> ListAsync(Guid tenantKey, JobRunFilter filter, int limit, bool ascending, JobRunPosition? after, bool includeTotal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var query = Of(tenantKey);
        if (filter.Jobs.Count > 0)
        {
            var jobs = filter.Jobs.ToList();
            query = query.Where(r => jobs.Contains(r.Job));
        }

        if (filter.Statuses.Count > 0)
        {
            var statuses = filter.Statuses.ToList();
            query = query.Where(r => statuses.Contains(r.Status));
        }

        if (filter.ScheduledAtGte is { } gte)
        {
            query = query.Where(r => r.ScheduledAt >= gte);
        }

        if (filter.ScheduledAtGt is { } gt)
        {
            query = query.Where(r => r.ScheduledAt > gt);
        }

        if (filter.ScheduledAtLte is { } lte)
        {
            query = query.Where(r => r.ScheduledAt <= lte);
        }

        if (filter.ScheduledAtLt is { } lt)
        {
            query = query.Where(r => r.ScheduledAt < lt);
        }

        int? total = includeTotal ? await query.CountAsync(cancellationToken).ConfigureAwait(false) : null;
        if (after is { } position)
        {
            query = ascending
                ? query.Where(r => r.ScheduledAt > position.ScheduledAt || (r.ScheduledAt == position.ScheduledAt && r.Id.CompareTo(position.Id) > 0))
                : query.Where(r => r.ScheduledAt < position.ScheduledAt || (r.ScheduledAt == position.ScheduledAt && r.Id.CompareTo(position.Id) < 0));
        }

        query = ascending
            ? query.OrderBy(static r => r.ScheduledAt).ThenBy(static r => r.Id)
            : query.OrderByDescending(static r => r.ScheduledAt).ThenByDescending(static r => r.Id);
        var rows = await query.Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new JobRunPage([.. rows.Take(limit).Select(EfJobRunStore.Run)], rows.Count > limit, total);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<JobScheduleState>> GetSchedulesAsync(Guid tenantKey, CancellationToken cancellationToken) =>
        await _context.Set<JobScheduleRow>().AsNoTracking().Where(s => s.TenantKey == tenantKey)
            .Select(static s => new JobScheduleState(s.Job, s.TenantKey, s.KnownSince, s.Cursor, s.Paused))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<JobRun?> FindStartedAsync(Guid tenantKey, string job, Guid startedById, string idempotencyKey, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var row = await Of(tenantKey)
            .Where(r => r.Job == job && r.StartedById == startedById && r.IdempotencyKey == idempotencyKey && r.ScheduledAt >= since)
            .OrderByDescending(static r => r.ScheduledAt)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return row is null ? null : EfJobRunStore.Run(row);
    }

    private IQueryable<JobRunRow> Of(Guid tenantKey) => _context.Set<JobRunRow>().AsNoTracking().Where(r => r.TenantKey == tenantKey);
}

/// <summary>The changes of the API that travel with the unit of work.</summary>
public sealed class EfJobRunWriter : IJobRunWriter
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the writer.</summary>
    public EfJobRunWriter(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public void AddRun(JobRun run, string? idempotencyKey = null)
    {
        ArgumentNullException.ThrowIfNull(run);
        // A load queues no job (spec/load.md section 6).
        if (LoadScope.IsActive)
        {
            return;
        }

        var row = EfJobRunStore.Row(run);
        row.IdempotencyKey = idempotencyKey;
        _context.Add(row);
        _context.Add(new JobActiveRow { Job = run.Job, TenantKey = run.TenantKey, RunId = run.Id });
    }

    /// <inheritdoc />
    public void AddEntry(JobRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        // A load adds no entry (spec/jobs.md section 9).
        if (!LoadScope.IsActive)
        {
            _context.Add(EfJobRunStore.Row(run));
        }
    }

    /// <inheritdoc />
    public async Task<bool> RequeueAsync(Guid tenantKey, Guid id, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var row = await _context.Set<JobRunRow>()
            .SingleOrDefaultAsync(r => r.TenantKey == tenantKey && r.Id == id && r.Trigger == JobTrigger.Queue && r.Status == JobRunStatus.Failed, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        Requeue(row, now);
        return true;
    }

    /// <inheritdoc />
    public async Task<int> RequeueFailedAsync(string job, Guid tenantKey, DateTimeOffset failedBy, DateTimeOffset now, int batch, CancellationToken cancellationToken)
    {
        var rows = await _context.Set<JobRunRow>()
            .Where(r => r.TenantKey == tenantKey && r.Job == job && r.Trigger == JobTrigger.Queue && r.Status == JobRunStatus.Failed && r.FinishedAt <= failedBy)
            .OrderBy(static r => r.FinishedAt).ThenBy(static r => r.Id)
            .Take(batch)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        rows.ForEach(row => Requeue(row, now));
        return rows.Count;
    }

    // A new set of attempts, counted from the first; the id and the key stay.
    private static void Requeue(JobRunRow row, DateTimeOffset now)
    {
        row.Status = JobRunStatus.Queued;
        row.Attempt = 0;
        row.NextAttemptAt = now;
        row.StartedAt = null;
        row.FinishedAt = null;
        row.Error = null;
        row.Traceparent = null;
    }

    /// <inheritdoc />
    public async Task SetPausedAsync(string job, Guid tenantKey, bool paused, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var row = await _context.Set<JobScheduleRow>().FindAsync([job, tenantKey], cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            _context.Add(new JobScheduleRow { Job = job, TenantKey = tenantKey, KnownSince = now, Paused = paused });
            return;
        }

        if (row.Paused && !paused)
        {
            row.Cursor = now;
        }

        row.Paused = paused;
    }
}

/// <summary>Deletes ended runs for <c>Jobs.Runs.Prune</c>.</summary>
public sealed class EfJobRunPruner : IJobRunPruner
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the pruner.</summary>
    public EfJobRunPruner(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public async Task<int> PruneAsync(DateTimeOffset before, int batch, CancellationToken cancellationToken)
    {
        var ids = await _context.Set<JobRunRow>().AsNoTracking()
            .Where(r => r.FinishedAt < before && (r.Status == JobRunStatus.Succeeded || r.Status == JobRunStatus.Failed || r.Status == JobRunStatus.Skipped))
            .OrderBy(static r => r.FinishedAt)
            .Select(static r => r.Id)
            .Take(batch)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return ids.Count == 0 ? 0 : await _context.Set<JobRunRow>().Where(r => ids.Contains(r.Id)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>The holiday overrides of the current tenant, filtered by the data layer.</summary>
public sealed class EfHolidayStore : IHolidayStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store.</summary>
    public EfHolidayStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Holiday>> ListAsync(CancellationToken cancellationToken) =>
        await _context.Set<Holiday>().AsNoTracking().OrderBy(static h => h.Date).ThenBy(static h => h.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<Holiday?> GetAsync(Guid id, CancellationToken cancellationToken) => _context.Set<Holiday>().SingleOrDefaultAsync(h => h.Id == id, cancellationToken);

    /// <inheritdoc />
    public void Add(Holiday holiday) => _context.Add(holiday);

    /// <inheritdoc />
    public void Remove(Holiday holiday) => _context.Remove(holiday);
}

/// <summary>The scheduler's view of a tenant's holiday overrides: an <c>add</c> makes a day a holiday, a <c>remove</c> a working day, and <c>add</c> wins when a day has both.</summary>
public sealed class EfHolidayOverrides : IHolidayOverrides
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the reader.</summary>
    public EfHolidayOverrides(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<DateOnly, bool>> GetAsync(Guid tenantId, string calendar, DateOnly first, DateOnly last, CancellationToken cancellationToken)
    {
        using (AmbientTenantContext.Use(tenantId))
        {
            var rows = await _context.Set<Holiday>().AsNoTracking()
                .Where(h => h.Calendar == calendar && h.Date >= first && h.Date <= last)
                .Select(static h => new { h.Date, h.Kind })
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            return rows.GroupBy(static h => h.Date).ToDictionary(static g => g.Key, static g => g.All(static h => h.Kind == HolidayKind.Remove));
        }
    }
}
