using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Kernel.Jobs;

/// <summary>A run as the scheduler reads it (spec/jobs.md section 4).</summary>
public sealed record JobRun
{
    /// <summary>The run's id.</summary>
    public required Guid Id { get; init; }

    /// <summary>The job's name.</summary>
    public required string Job { get; init; }

    /// <summary>The tenant key: the tenant's id, or <see cref="JobTenantKey.Host"/>.</summary>
    public required Guid TenantKey { get; init; }

    /// <summary>The occurrence, or the time the run was asked for.</summary>
    public required DateTimeOffset ScheduledAt { get; init; }

    /// <summary>How the run was started.</summary>
    public required JobTrigger Trigger { get; init; }

    /// <summary>For an entry of a queued job, what to work on; null otherwise.</summary>
    public string? Key { get; init; }

    /// <summary>Who started a manual run.</summary>
    public JobStartedBy? StartedBy { get; init; }

    /// <summary>The status.</summary>
    public required JobRunStatus Status { get; init; }

    /// <summary>The number of the current or last attempt; 0 while queued.</summary>
    public int Attempt { get; init; }

    /// <summary>The number of attempts the job allowed when the run was created.</summary>
    public required int MaxAttempts { get; init; }

    /// <summary>The start of the first attempt.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>The end of the run.</summary>
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>When the next attempt may start (queued and retry waiting).</summary>
    public DateTimeOffset? NextAttemptAt { get; init; }

    /// <summary>The last heartbeat of the running attempt.</summary>
    public DateTimeOffset? HeartbeatAt { get; init; }

    /// <summary>The instance that runs the current attempt.</summary>
    public string? Owner { get; init; }

    /// <summary>A short summary of the last failure for people; never a stack trace, a body or a secret.</summary>
    public string? Error { get; init; }

    /// <summary>The W3C trace context of the last attempt.</summary>
    public string? Traceparent { get; init; }

    /// <summary>The tenant of the run; null for a host run.</summary>
    public Guid? TenantId => JobTenantKey.TenantOf(TenantKey);

    /// <summary>Whether the run has ended.</summary>
    public bool HasEnded => Status is JobRunStatus.Succeeded or JobRunStatus.Failed or JobRunStatus.Skipped;
}

/// <summary>The schedule state of a job for one tenant key (spec/jobs.md sections 3 and 5).</summary>
/// <param name="Job">The job.</param>
/// <param name="TenantKey">The tenant key.</param>
/// <param name="KnownSince">When the job became known to this target; earlier occurrences are never missed runs.</param>
/// <param name="Cursor">The latest occurrence that was claimed or decided; later ones are looked at.</param>
/// <param name="Paused">Whether new scheduled runs are paused.</param>
public sealed record JobScheduleState(string Job, Guid TenantKey, DateTimeOffset KnownSince, DateTimeOffset? Cursor, bool Paused);

/// <summary>The outcome of a claim.</summary>
public enum JobClaimResult
{
    /// <summary>The run was inserted and holds the job's lock in its tenant.</summary>
    Claimed,

    /// <summary>Another run of the job is in progress in the tenant; a scheduled occurrence was recorded as skipped, a run asked for by a person or code was not created.</summary>
    AlreadyRunning,

    /// <summary>Another instance had already claimed the occurrence (its unique key exists); nothing was written.</summary>
    AlreadyClaimed,
}

/// <summary>How an attempt ended, for <see cref="IJobRunStore.FinishAttemptAsync"/>.</summary>
/// <param name="Status"><see cref="JobRunStatus.Succeeded"/>, <see cref="JobRunStatus.RetryWaiting"/> or <see cref="JobRunStatus.Failed"/>.</param>
/// <param name="At">When it ended.</param>
/// <param name="NextAttemptAt">For a retry, when the next attempt may start.</param>
/// <param name="Error">For a failure, the summary.</param>
/// <param name="GivesAttemptBack">For <see cref="JobRunStatus.RetryWaiting"/>: the attempt was interrupted (the instance stopped), not failed, so its number is given back and the next attempt has the same number.</param>
/// <param name="TakesOver">Another instance ends the attempt because its heartbeat was too old: the change is also conditional on the heartbeat being still the one that was read, so an owner that sent a heartbeat in the meantime keeps its attempt.</param>
public sealed record JobAttemptOutcome(JobRunStatus Status, DateTimeOffset At, DateTimeOffset? NextAttemptAt = null, string? Error = null, bool GivesAttemptBack = false, bool TakesOver = false);

/// <summary>
/// Where runs, their locks and the schedule state are kept. The jobs module implements it over the application's database. Every change of an existing run is conditional on the
/// status and attempt the caller read (spec/jobs.md section 4: two instances never take the same attempt); a method that lost the condition returns false and changes nothing.
/// </summary>
public interface IJobRunStore
{
    /// <summary>The schedule states of <paramref name="job"/>, one per tenant key that has one.</summary>
    Task<IReadOnlyList<JobScheduleState>> GetSchedulesAsync(string job, CancellationToken cancellationToken);

    /// <summary>Creates the schedule state of a job and tenant key, known since <paramref name="now"/>, unless it exists (then nothing changes).</summary>
    Task EnsureScheduleAsync(string job, Guid tenantKey, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Moves the cursor of a job and tenant key to <paramref name="occurrence"/>, unless it is already there or later.</summary>
    Task AdvanceCursorAsync(string job, Guid tenantKey, DateTimeOffset occurrence, CancellationToken cancellationToken);

    /// <summary>
    /// Claims a run: inserts it under the unique key (job, tenant key, scheduled time) together with the job's lock in its tenant, in one transaction. When the key exists the result is
    /// <see cref="JobClaimResult.AlreadyClaimed"/>; when the lock exists, a scheduled run is inserted as <see cref="JobRunStatus.Skipped"/> instead and others are not inserted
    /// (<see cref="JobClaimResult.AlreadyRunning"/>).
    /// </summary>
    Task<JobClaimResult> ClaimAsync(JobRun run, CancellationToken cancellationToken);

    /// <summary>
    /// Runs of the jobs named in <paramref name="jobs"/> that are queued or waiting for a retry and whose next attempt is due at <paramref name="now"/>, oldest first, at most <paramref name="limit"/>.
    /// The scheduler names the jobs it knows, so a run of a job that no installed module declares any more (a module was removed) never takes a place another run needs. Entries of queued jobs (trigger <see cref="JobTrigger.Queue"/>) are never among them.
    /// </summary>
    Task<IReadOnlyList<JobRun>> GetDueAsync(DateTimeOffset now, int limit, IReadOnlyCollection<string> jobs, CancellationToken cancellationToken);

    /// <summary>
    /// The tenant keys that have a due entry of one of the queued <paramref name="jobs"/> whose job is not paused for them.
    /// </summary>
    Task<IReadOnlyList<Guid>> GetDueEntryTenantsAsync(DateTimeOffset now, IReadOnlyCollection<string> jobs, CancellationToken cancellationToken);

    /// <summary>The due entries of <paramref name="tenantKey"/> of the queued <paramref name="jobs"/> whose job is not paused there, longest waiting first, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<JobRun>> GetDueEntriesAsync(Guid tenantKey, DateTimeOffset now, int limit, IReadOnlyCollection<string> jobs, CancellationToken cancellationToken);

    /// <summary>Runs whose status is running.</summary>
    Task<IReadOnlyList<JobRun>> GetRunningAsync(CancellationToken cancellationToken);

    /// <summary>Starts the next attempt of <paramref name="run"/> (status and attempt as read): status running, attempt plus one, the owner, the heartbeat and the trace. False when another instance was first.</summary>
    Task<bool> StartAttemptAsync(JobRun run, string owner, DateTimeOffset now, string? traceparent, CancellationToken cancellationToken);

    /// <summary>Records a heartbeat of the running attempt; false when the run is no longer running that attempt for this owner (it was taken over).</summary>
    Task<bool> HeartbeatAsync(Guid runId, int attempt, string owner, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Ends the running attempt of <paramref name="run"/> (status running and attempt as read). A final outcome releases the lock in the same transaction, and a final failure publishes
    /// the failure event (spec/jobs.md section 7). False when another instance changed the run first.
    /// </summary>
    Task<bool> FinishAttemptAsync(JobRun run, JobAttemptOutcome outcome, CancellationToken cancellationToken);
}
