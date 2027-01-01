using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Jobs.Domain;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Persistence;

namespace Eolent.Jobs.Application;

/// <summary>The filters of a list of runs (spec/jobs.md section 5): each list means any of; empty means no filter.</summary>
public sealed record JobRunFilter
{
    /// <summary>Job names.</summary>
    public IReadOnlyList<string> Jobs { get; init; } = [];

    /// <summary>Statuses.</summary>
    public IReadOnlyList<JobRunStatus> Statuses { get; init; } = [];

    /// <summary>Inclusive lower bound of the scheduled time.</summary>
    public DateTimeOffset? ScheduledAtGte { get; init; }

    /// <summary>Exclusive lower bound of the scheduled time.</summary>
    public DateTimeOffset? ScheduledAtGt { get; init; }

    /// <summary>Inclusive upper bound of the scheduled time.</summary>
    public DateTimeOffset? ScheduledAtLte { get; init; }

    /// <summary>Exclusive upper bound of the scheduled time.</summary>
    public DateTimeOffset? ScheduledAtLt { get; init; }
}

/// <summary>Where a page of runs ends: the scheduled time and the id of its last item.</summary>
public sealed record JobRunPosition(DateTimeOffset ScheduledAt, Guid Id);

/// <summary>A page of runs.</summary>
public sealed record JobRunPage(IReadOnlyList<JobRun> Items, bool HasMore, int? Total);

/// <summary>
/// Reads runs and schedule states for the API. Every method takes the tenant key whose rows it may return (a tenant's id, or <see cref="JobTenantKey.Host"/> for the host operations), and returns
/// nothing else: the run table holds the runs of every tenant and the host, so this is where they are kept apart (docs/plans/background-jobs.md).
/// </summary>
public interface IJobRunReader
{
    /// <summary>The run of that id under <paramref name="tenantKey"/>, or null (also when it belongs to another tenant key).</summary>
    Task<JobRun?> GetAsync(Guid tenantKey, Guid id, CancellationToken cancellationToken);

    /// <summary>A page of the runs under <paramref name="tenantKey"/>, newest first unless <paramref name="ascending"/>.</summary>
    Task<JobRunPage> ListAsync(Guid tenantKey, JobRunFilter filter, int limit, bool ascending, JobRunPosition? after, bool includeTotal, CancellationToken cancellationToken);

    /// <summary>The schedule states under <paramref name="tenantKey"/>, one per job that has one.</summary>
    Task<IReadOnlyList<JobScheduleState>> GetSchedulesAsync(Guid tenantKey, CancellationToken cancellationToken);

    /// <summary>The run of <paramref name="job"/> under <paramref name="tenantKey"/> that <paramref name="startedById"/> started with <paramref name="idempotencyKey"/> since <paramref name="since"/>, or null.</summary>
    Task<JobRun?> FindStartedAsync(Guid tenantKey, string job, Guid startedById, string idempotencyKey, DateTimeOffset since, CancellationToken cancellationToken);
}

/// <summary>Changes that travel with the unit of work: a run asked for by a person or code (with its lock), and the paused state of a schedule.</summary>
public interface IJobRunWriter
{
    /// <summary>Adds a queued run and the lock of its job in its tenant; the unit of work saves them. A lock that exists fails the commit with a <see cref="UniqueViolationException"/>.</summary>
    /// <param name="run">The run.</param>
    /// <param name="idempotencyKey">The <c>Idempotency-Key</c> of a run started by a person, kept with the run so that a repeated host request finds it.</param>
    void AddRun(JobRun run, string? idempotencyKey = null);

    /// <summary>Adds an entry of a queued job (no lock: entries do not overlap-block); the unit of work saves it.</summary>
    void AddEntry(JobRun run);

    /// <summary>Puts the failed entry of that id under <paramref name="tenantKey"/> back in the queue with a new set of attempts, to be saved by the unit of work; false when there is no such failed entry.</summary>
    Task<bool> RequeueAsync(Guid tenantKey, Guid id, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The same for at most <paramref name="batch"/> entries of <paramref name="job"/> that had failed by <paramref name="failedBy"/>; returns how many.</summary>
    Task<int> RequeueFailedAsync(string job, Guid tenantKey, DateTimeOffset failedBy, DateTimeOffset now, int batch, CancellationToken cancellationToken);

    /// <summary>Pauses or resumes the schedule of a job under a tenant key. Resuming moves the cursor to <paramref name="now"/>, so occurrences that fell while paused are not missed runs.</summary>
    Task SetPausedAsync(string job, Guid tenantKey, bool paused, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>Removes old runs for <c>Jobs.Runs.Prune</c>.</summary>
public interface IJobRunPruner
{
    /// <summary>Deletes at most <paramref name="batch"/> runs that ended before <paramref name="before"/>; returns how many.</summary>
    Task<int> PruneAsync(DateTimeOffset before, int batch, CancellationToken cancellationToken);
}

/// <summary>The holiday overrides of the current tenant.</summary>
public interface IHolidayStore
{
    /// <summary>The overrides of the current tenant, by date then id.</summary>
    Task<IReadOnlyList<Holiday>> ListAsync(CancellationToken cancellationToken);

    /// <summary>One override of the current tenant, tracked, or null.</summary>
    Task<Holiday?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new override.</summary>
    void Add(Holiday holiday);

    /// <summary>Marks an override for deletion.</summary>
    void Remove(Holiday holiday);
}
