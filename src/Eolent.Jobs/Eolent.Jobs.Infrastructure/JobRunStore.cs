using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Jobs.Infrastructure;

/// <summary>
/// The scheduler's store over the application's database (spec/jobs.md section 4). The claim is a unique insert of the run with the job's lock, in one transaction; starting, heartbeats and ends of
/// attempts are updates conditional on the status and attempt that were read, so two instances never take the same attempt. Nothing in it depends on one database.
/// </summary>
public sealed class EfJobRunStore : IJobRunStore
{
    private readonly EolentDbContext _context;
    private readonly IServiceProvider _services;

    /// <summary>Creates the store; it lives as long as the scope of one round or one attempt of the scheduler.</summary>
    public EfJobRunStore(EolentDbContext context, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(services);
        _context = context;
        _services = services;
    }

    private DbSet<JobRunRow> Runs => _context.Set<JobRunRow>();

    /// <inheritdoc />
    public async Task<IReadOnlyList<JobScheduleState>> GetSchedulesAsync(string job, CancellationToken cancellationToken) =>
        await _context.Set<JobScheduleRow>().AsNoTracking().Where(s => s.Job == job)
            .Select(static s => new JobScheduleState(s.Job, s.TenantKey, s.KnownSince, s.Cursor, s.Paused))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task EnsureScheduleAsync(string job, Guid tenantKey, DateTimeOffset now, CancellationToken cancellationToken)
    {
        _context.Add(new JobScheduleRow { Job = job, TenantKey = tenantKey, KnownSince = now });
        try
        {
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // Another instance created it first; it is the same state.
        }
        finally
        {
            _context.ChangeTracker.Clear();
        }
    }

    /// <inheritdoc />
    public async Task AdvanceCursorAsync(string job, Guid tenantKey, DateTimeOffset occurrence, CancellationToken cancellationToken) =>
        await _context.Set<JobScheduleRow>()
            .Where(s => s.Job == job && s.TenantKey == tenantKey && (s.Cursor == null || s.Cursor < occurrence))
            .ExecuteUpdateAsync(s => s.SetProperty(static r => r.Cursor, occurrence), cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<JobClaimResult> ClaimAsync(JobRun run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        _context.Add(Row(run));
        _context.Add(new JobActiveRow { Job = run.Job, TenantKey = run.TenantKey, RunId = run.Id });
        try
        {
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return JobClaimResult.Claimed;
        }
        catch (UniqueViolationException)
        {
            _context.ChangeTracker.Clear();
        }

        // Which of the two keys refused the insert: the occurrence's (another instance has it) or the lock (a run is in progress). Reading it back works the same on every database.
        if (await OccurrenceExistsAsync(run, cancellationToken).ConfigureAwait(false))
        {
            return JobClaimResult.AlreadyClaimed;
        }

        if (run.Trigger == JobTrigger.Schedule)
        {
            // The occurrence keeps a row, recorded as skipped, so no instance claims it later.
            _context.Add(Row(run with { Status = JobRunStatus.Skipped, NextAttemptAt = null, FinishedAt = run.NextAttemptAt ?? run.ScheduledAt }));
            try
            {
                await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (UniqueViolationException)
            {
                return JobClaimResult.AlreadyClaimed;
            }
            finally
            {
                _context.ChangeTracker.Clear();
            }
        }

        return JobClaimResult.AlreadyRunning;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<JobRun>> GetDueAsync(DateTimeOffset now, int limit, IReadOnlyCollection<string> jobs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        var names = jobs.ToList();
        var rows = await Runs.AsNoTracking()
            .Where(r => (r.Status == JobRunStatus.Queued || r.Status == JobRunStatus.RetryWaiting) && r.Trigger != JobTrigger.Queue && r.NextAttemptAt <= now && names.Contains(r.Job))
            .OrderBy(static r => r.NextAttemptAt).ThenBy(static r => r.Id)
            .Take(limit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(Run)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> GetDueEntryTenantsAsync(DateTimeOffset now, IReadOnlyCollection<string> jobs, CancellationToken cancellationToken) =>
        await DueEntries(now, jobs).Select(static r => r.TenantKey).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<JobRun>> GetDueEntriesAsync(Guid tenantKey, DateTimeOffset now, int limit, IReadOnlyCollection<string> jobs, CancellationToken cancellationToken)
    {
        var rows = await DueEntries(now, jobs)
            .Where(r => r.TenantKey == tenantKey)
            .OrderBy(static r => r.NextAttemptAt).ThenBy(static r => r.Id)
            .Take(limit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(Run)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<JobRun>> GetRunningAsync(CancellationToken cancellationToken)
    {
        var rows = await Runs.AsNoTracking().Where(static r => r.Status == JobRunStatus.Running).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(Run)];
    }

    /// <inheritdoc />
    public async Task<bool> StartAttemptAsync(JobRun run, string owner, DateTimeOffset now, string? traceparent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        var changed = await Runs
            .Where(r => r.Id == run.Id && r.Status == run.Status && r.Attempt == run.Attempt)
            .ExecuteUpdateAsync(
                s => s.SetProperty(static r => r.Status, JobRunStatus.Running)
                    .SetProperty(static r => r.Attempt, static r => r.Attempt + 1)
                    .SetProperty(static r => r.Owner, owner)
                    .SetProperty(static r => r.HeartbeatAt, now)
                    .SetProperty(static r => r.StartedAt, r => r.StartedAt ?? now)
                    .SetProperty(static r => r.NextAttemptAt, (DateTimeOffset?)null)
                    .SetProperty(static r => r.Traceparent, traceparent),
                cancellationToken).ConfigureAwait(false);
        return changed == 1;
    }

    /// <inheritdoc />
    public async Task<bool> HeartbeatAsync(Guid runId, int attempt, string owner, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var changed = await Runs
            .Where(r => r.Id == runId && r.Status == JobRunStatus.Running && r.Attempt == attempt && r.Owner == owner)
            .ExecuteUpdateAsync(s => s.SetProperty(static r => r.HeartbeatAt, now), cancellationToken).ConfigureAwait(false);
        return changed == 1;
    }

    /// <inheritdoc />
    public async Task<bool> FinishAttemptAsync(JobRun run, JobAttemptOutcome outcome, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(outcome);

        // The end, the release of the lock and the failure event are one unit of work: the event is published in the run's tenant (none for a host run), by the system naming the job.
        using (AmbientTenantContext.Use(run.TenantId))
        using (AmbientEventContext.Use(new EventContext(run.TenantId, ActorType.System, null)
        {
            ActorExtensions = new Dictionary<string, string> { ["x-component"] = run.Job, ["x-jobRun"] = run.Id.ToString() },
        }))
        {
            var row = await Runs.SingleOrDefaultAsync(r => r.Id == run.Id, cancellationToken).ConfigureAwait(false);
            // A takeover also needs the heartbeat it judged too old: an owner that sent one since keeps its attempt (the heartbeat is a concurrency token too, so one sent between this read and
            // the save makes the save fail).
            if (row is null || row.Status != JobRunStatus.Running || row.Attempt != run.Attempt || (outcome.TakesOver && row.HeartbeatAt != run.HeartbeatAt))
            {
                return false;
            }

            var final = outcome.Status != JobRunStatus.RetryWaiting;
            row.Status = outcome.Status;
            if (outcome.GivesAttemptBack)
            {
                // An attempt interrupted by a stop is given back: the next one has the same number (the concurrency token still names the attempt that was read).
                row.Attempt = run.Attempt - 1;
            }

            row.NextAttemptAt = outcome.NextAttemptAt;
            row.FinishedAt = final ? outcome.At : null;
            row.Error = outcome.Error is { Length: > JobsModel.ErrorLength } error ? error[..JobsModel.ErrorLength] : outcome.Error;
            row.Owner = null;
            row.HeartbeatAt = null;
            if (final && await _context.Set<JobActiveRow>().FindAsync([run.Job, run.TenantKey], cancellationToken).ConfigureAwait(false) is { } active && active.RunId == run.Id)
            {
                _context.Remove(active);
            }

            if (outcome.Status == JobRunStatus.Failed)
            {
                _services.GetRequiredService<IOutbox>().Publish(
                    run.TenantKey == JobTenantKey.Host ? "jobs.host-run.failed" : "jobs.run.failed",
                    new JobRunFailed(run.Id, run.Job, run.ScheduledAt, run.Attempt, row.Error, row.Key));
            }

            try
            {
                await _services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (Exception exception) when (exception is DbUpdateConcurrencyException or ConcurrencyConflictException)
            {
                return false;
            }
        }
    }

    // The due entries of jobs that are not paused under their tenant key.
    private IQueryable<JobRunRow> DueEntries(DateTimeOffset now, IReadOnlyCollection<string> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        var names = jobs.ToList();
        var paused = _context.Set<JobScheduleRow>().Where(static s => s.Paused);
        return Runs.AsNoTracking()
            .Where(r => (r.Status == JobRunStatus.Queued || r.Status == JobRunStatus.RetryWaiting) && r.Trigger == JobTrigger.Queue && r.NextAttemptAt <= now && names.Contains(r.Job)
                && !paused.Any(s => s.Job == r.Job && s.TenantKey == r.TenantKey));
    }

    internal static JobRunRow Row(JobRun run) => new()
    {
        Id = run.Id,
        Job = run.Job,
        TenantKey = run.TenantKey,
        ScheduledAt = run.ScheduledAt,
        EntryId = run.Trigger == JobTrigger.Queue ? run.Id : Guid.Empty,
        Key = run.Key,
        Trigger = run.Trigger,
        StartedByType = run.StartedBy is { } by ? ActorTypes.Name(by.Type) : null,
        StartedById = run.StartedBy?.Id,
        Status = run.Status,
        Attempt = run.Attempt,
        MaxAttempts = run.MaxAttempts,
        StartedAt = run.StartedAt,
        FinishedAt = run.FinishedAt,
        NextAttemptAt = run.NextAttemptAt,
        HeartbeatAt = run.HeartbeatAt,
        Owner = run.Owner,
        Error = run.Error,
        Traceparent = run.Traceparent,
    };

    internal static JobRun Run(JobRunRow row) => new()
    {
        Id = row.Id,
        Job = row.Job,
        TenantKey = row.TenantKey,
        ScheduledAt = row.ScheduledAt,
        Key = row.Key,
        Trigger = row.Trigger,
        StartedBy = row.StartedByType is { } type ? new JobStartedBy(ActorTypes.Parse(type), row.StartedById) : null,
        Status = row.Status,
        Attempt = row.Attempt,
        MaxAttempts = row.MaxAttempts,
        StartedAt = row.StartedAt,
        FinishedAt = row.FinishedAt,
        NextAttemptAt = row.NextAttemptAt,
        HeartbeatAt = row.HeartbeatAt,
        Owner = row.Owner,
        Error = row.Error,
        Traceparent = row.Traceparent,
    };

    private Task<bool> OccurrenceExistsAsync(JobRun run, CancellationToken cancellationToken) =>
        Runs.AsNoTracking().AnyAsync(r => r.Job == run.Job && r.TenantKey == run.TenantKey && r.ScheduledAt == run.ScheduledAt, cancellationToken);
}

/// <summary>The data of <c>jobs.run.failed</c> and <c>jobs.host-run.failed</c> (spec/jobs.md section 7).</summary>
/// <param name="JobRunId">The run.</param>
/// <param name="Job">The job's name.</param>
/// <param name="ScheduledAt">The occurrence, or the time the run was asked for.</param>
/// <param name="Attempt">The last attempt.</param>
/// <param name="Error">The summary of the last failure.</param>
/// <param name="Key">For an entry of a queued job, its key (spec/jobs.md section 9); left out otherwise.</param>
public sealed record JobRunFailed(Guid JobRunId, string Job, DateTimeOffset ScheduledAt, int Attempt, string? Error, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Key = null);

internal static class ActorTypes
{
    public static string Name(ActorType type) => type switch
    {
        ActorType.User => "user",
        ActorType.Agent => "agent",
        _ => "system",
    };

    public static ActorType Parse(string name) => name switch
    {
        "user" => ActorType.User,
        "agent" => ActorType.Agent,
        _ => ActorType.System,
    };
}
