using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;

namespace Eolent.Jobs.Application;

/// <summary>A job as the API lists it, with its next occurrence and paused state in the tenant (or for the host).</summary>
/// <param name="Job">The job.</param>
/// <param name="NextOccurrenceAt">The next occurrence on a working day of its calendar, or null when it has no schedule, is paused, or none falls within a year.</param>
/// <param name="Paused">Whether its schedule is paused here.</param>
/// <param name="CanBeStarted">Whether the caller may start it by hand: it is not queued, declares a run permission and the caller holds it (spec/jobs.md section 9).</param>
/// <param name="CanRetry">Whether the caller may run a failed entry of this queued job again (spec/jobs.md section 9).</param>
public sealed record JobView(JobDefinition Job, DateTimeOffset? NextOccurrenceAt, bool Paused, bool CanBeStarted = false, bool CanRetry = false);

/// <summary>
/// The use cases of jobs (spec/jobs.md section 5): list the jobs a caller's operations show, start a run, pause and resume a schedule. The tenant operations show <c>perTenant</c> jobs, and
/// <c>boundTenant</c> jobs in their bound tenant only; the host operations show <c>host</c> jobs. A job the operations do not show is <c>404</c>.
/// </summary>
public sealed class JobService : IJobStarter
{
    /// <summary>The error of a start while a run is in progress.</summary>
    public const string AlreadyRunning = "Jobs.Runs.AlreadyRunning";

    /// <summary>The error of a start of a queued job.</summary>
    public const string QueuedJob = "Jobs.Runs.QueuedJob";

    /// <summary>The error of running again what is not a failed entry.</summary>
    public const string NotFailed = "Jobs.Runs.NotFailed";

    // How many failed entries one transaction moves back into the queue.
    private const int RetryBatch = 500;

    private readonly JobCatalog _catalog;
    private readonly IJobRunReader _reader;
    private readonly IJobRunWriter _writer;
    private readonly IUnitOfWork _unit;
    private readonly ITenantContext _tenant;
    private readonly ICallerAccessor _callers;
    private readonly IPermissionChecker _permissions;
    private readonly IAuditTrail _audit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly IServiceProvider _services;

    /// <summary>Creates the service.</summary>
    public JobService(
        JobCatalog catalog,
        IJobRunReader reader,
        IJobRunWriter writer,
        IUnitOfWork unit,
        ITenantContext tenant,
        ICallerAccessor callers,
        IPermissionChecker permissions,
        IAuditTrail audit,
        IIdGenerator ids,
        TimeProvider time,
        IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(callers);
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(services);
        _catalog = catalog;
        _reader = reader;
        _writer = writer;
        _unit = unit;
        _tenant = tenant;
        _callers = callers;
        _permissions = permissions;
        _audit = audit;
        _ids = ids;
        _time = time;
        _services = services;
    }

    /// <summary>The jobs the tenant operations (or, with <paramref name="host"/>, the host operations) show, by name.</summary>
    public async Task<IReadOnlyList<JobView>> ListAsync(bool host, CancellationToken cancellationToken)
    {
        var key = KeyOf(host);
        var states = (await _reader.GetSchedulesAsync(key, cancellationToken).ConfigureAwait(false)).ToDictionary(static s => s.Job, StringComparer.Ordinal);
        var now = _time.GetUtcNow();
        var views = new List<JobView>();
        foreach (var job in _catalog.Jobs.Where(j => Shows(j, host)).OrderBy(static j => j.Name, StringComparer.Ordinal))
        {
            var paused = states.TryGetValue(job.Name, out var state) && state.Paused;
            views.Add(await ViewAsync(job, paused, now, cancellationToken).ConfigureAwait(false));
        }

        return views;
    }

    /// <summary>
    /// Starts a run by hand (spec/jobs.md section 5): the caller must hold the job's own <c>runPermission</c> (a job without one cannot be started); the run and the job's lock are saved by the
    /// unit of work with the request's idempotency claim, and a run in progress is <c>409 Jobs.Runs.AlreadyRunning</c>. The run is audited as an action of the caller.
    /// </summary>
    /// <remarks>
    /// A tenant operation is protected by the platform's idempotency store (<c>.Idempotent()</c> on the endpoint). That store is tenant-scoped, so for a host operation the key is kept with the run
    /// instead: a repeated request of the same caller with the same key within <see cref="Eolent.Kernel.Idempotency.IdempotencyLimits.ResponseLifetime"/> returns the first run.
    /// </remarks>
    public async Task<JobRun> StartManualAsync(string name, bool host, string idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentException.ThrowIfNullOrEmpty(idempotencyKey);
        var job = Find(name, host);
        var caller = _callers.Current ?? throw EolentException.Unauthenticated();
        if (host && await _reader.FindStartedAsync(JobTenantKey.Host, job.Name, caller.Id, idempotencyKey, _time.GetUtcNow() - Eolent.Kernel.Idempotency.IdempotencyLimits.ResponseLifetime, cancellationToken).ConfigureAwait(false) is { } first)
        {
            return first;
        }

        if (job.Manifest.RunPermission is not { } permission || !await _permissions.HasAsync(caller, permission, cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Forbidden();
        }

        if (job.IsQueue)
        {
            throw EolentException.Of(QueuedJob, 409, ("job", job.Name));
        }

        var actor = CallerEvents.ContextOf(caller, null);
        return await StartAsync(job, KeyOf(host), JobTrigger.Manual, new JobStartedBy(actor.ActorType, caller.Id), host ? idempotencyKey : null, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Guid> StartAsync(string job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var definition = _catalog.Find(job) ?? throw new ArgumentException($"No installed module declares the job \"{job}\".", nameof(job));
        if (definition.IsQueue)
        {
            throw EolentException.Of(QueuedJob, 409, ("job", definition.Name));
        }

        var key = definition.Tenancy == JobTenancy.Host ? JobTenantKey.Host : _tenant.RequireTenantId();
        var run = await StartAsync(definition, key, JobTrigger.Code, null, null, cancellationToken).ConfigureAwait(false);
        return run.Id;
    }

    /// <summary>Pauses (or resumes) the schedule of a job in the current tenant, or of a host job; audited as an action of the caller.</summary>
    public async Task<JobView> SetPausedAsync(string name, bool host, bool paused, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        var job = Find(name, host);
        var now = _time.GetUtcNow();
        await _writer.SetPausedAsync(job.Name, KeyOf(host), paused, now, cancellationToken).ConfigureAwait(false);
        _audit.RecordAction("jobs", host ? "HostJobSchedule" : "JobSchedule", job.Name, paused ? "pause" : "resume");
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return await ViewAsync(job, paused, now, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs one failed entry of a queued job again (spec/jobs.md section 9): the same id and key, with a new set of attempts. It needs the job's own <c>runPermission</c>; anything that is not a
    /// failed entry is <c>409 Jobs.Runs.NotFailed</c>. Audited as an action of the caller.
    /// </summary>
    public async Task<JobRun> RetryAsync(Guid id, CancellationToken cancellationToken)
    {
        var run = await GetRunAsync(id, host: false, cancellationToken).ConfigureAwait(false);
        var job = _catalog.Find(run.Job);
        if (job?.Manifest.RunPermission is { } permission)
        {
            await RequireAsync(permission, cancellationToken).ConfigureAwait(false);
        }

        var now = _time.GetUtcNow();
        if (job is not { IsQueue: true } || !await _writer.RequeueAsync(run.TenantKey, run.Id, now, cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Of(NotFailed, 409);
        }

        _audit.RecordAction("jobs", "JobSchedule", job.Name, "retry");
        try
        {
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ConcurrencyConflictException)
        {
            // Another request ran it again first.
            throw EolentException.Of(NotFailed, 409);
        }

        Notify();
        return run with { Status = JobRunStatus.Queued, Attempt = 0, NextAttemptAt = now, StartedAt = null, FinishedAt = null, Error = null, Traceparent = null };
    }

    /// <summary>
    /// Runs again every entry of a queued job that had failed when the call began, in transactions of bounded size, and returns how many this call queued. A job that is not queued is
    /// <c>404</c>. Audited once as an action of the caller.
    /// </summary>
    public async Task<int> RetryFailedAsync(string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        var job = Find(name, host: false);
        if (!job.IsQueue)
        {
            throw EolentException.NotFound();
        }

        await RequireAsync(job.Manifest.RunPermission!, cancellationToken).ConfigureAwait(false);
        var key = KeyOf(host: false);
        var began = _time.GetUtcNow();
        var batches = (IConflictRetry)_services.GetService(typeof(IConflictRetry))!;
        var count = 0;
        var first = true;
        int moved;
        do
        {
            // Each batch is a transaction of its own scope; one that loses a race with another request is read again.
            var audit = first;
            moved = await batches.RunAsync(
                async (services, token) =>
                {
                    var writer = (IJobRunWriter)services.GetService(typeof(IJobRunWriter))!;
                    var rows = await writer.RequeueFailedAsync(job.Name, key, began, _time.GetUtcNow(), RetryBatch, token).ConfigureAwait(false);
                    if (audit)
                    {
                        ((IAuditTrail)services.GetService(typeof(IAuditTrail))!).RecordAction("jobs", "JobSchedule", job.Name, "retry-failed");
                    }

                    await ((IUnitOfWork)services.GetService(typeof(IUnitOfWork))!).CommitAsync(token).ConfigureAwait(false);
                    return rows;
                },
                cancellationToken).ConfigureAwait(false);
            first = false;
            count += moved;
            Notify();
        }
        while (moved == RetryBatch);

        return count;
    }

    /// <summary>One run under the current tenant (or of a host job); <c>404</c> otherwise, also for a run of another tenant.</summary>
    public async Task<JobRun> GetRunAsync(Guid id, bool host, CancellationToken cancellationToken)
        => await _reader.GetAsync(KeyOf(host), id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>A page of the runs under the current tenant (or of host jobs).</summary>
    public Task<JobRunPage> ListRunsAsync(bool host, JobRunFilter filter, int limit, bool ascending, JobRunPosition? after, bool includeTotal, CancellationToken cancellationToken)
        => _reader.ListAsync(KeyOf(host), filter, limit, ascending, after, includeTotal, cancellationToken);

    private async Task<JobRun> StartAsync(JobDefinition job, Guid key, JobTrigger trigger, JobStartedBy? startedBy, string? idempotencyKey, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var run = new JobRun
        {
            Id = _ids.NewId(),
            Job = job.Name,
            TenantKey = key,
            ScheduledAt = now,
            Trigger = trigger,
            StartedBy = startedBy,
            Status = JobRunStatus.Queued,
            MaxAttempts = job.MaxAttempts,
            NextAttemptAt = now,
        };
        _writer.AddRun(run, idempotencyKey);
        if (trigger == JobTrigger.Manual)
        {
            // The run is not audited (it records itself); the start by a person is an action on the job's schedule (spec/jobs.md section 7).
            _audit.RecordAction("jobs", key == JobTenantKey.Host ? "HostJobSchedule" : "JobSchedule", job.Name, "run");
        }
        try
        {
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // The lock of the job in this tenant is held by a run in progress (the run's own key is the request time, which no other run has).
            throw EolentException.Of(AlreadyRunning, 409, ("job", job.Name));
        }

        Notify();
        return run;
    }

    private void Notify() => (_services.GetService(typeof(JobSignal)) as JobSignal)?.Notify();

    // What the caller may do with the job by hand (spec/jobs.md section 9), so a client offers it only to who may: start it, or for a queued job run a failed entry again. Both need the job's run permission.
    private async Task<JobView> ViewAsync(JobDefinition job, bool paused, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var holds = job.Manifest.RunPermission is { } permission && _callers.Current is { } caller
            && await _permissions.HasAsync(caller, permission, cancellationToken).ConfigureAwait(false);
        return new JobView(job, paused ? null : NextOccurrence(job, now), paused, holds && !job.IsQueue, holds && job.IsQueue);
    }

    private async Task RequireAsync(string permission, CancellationToken cancellationToken)
    {
        var caller = _callers.Current ?? throw EolentException.Unauthenticated();
        if (!await _permissions.HasAsync(caller, permission, cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Forbidden();
        }
    }

    private JobDefinition Find(string name, bool host) =>
        _catalog.Find(name) is { } job && Shows(job, host) ? job : throw EolentException.NotFound();

    private bool Shows(JobDefinition job, bool host) => job.Tenancy switch
    {
        JobTenancy.Host => host,
        JobTenancy.PerTenant => !host,
        _ => !host && (_services.GetService(typeof(IBoundTenantProvider)) as IBoundTenantProvider)?.BoundTenantOf(job.Module) == _tenant.CurrentTenantId,
    };

    private Guid KeyOf(bool host) => host ? JobTenantKey.Host : _tenant.RequireTenantId();

    // The next occurrence on a working day of the job's calendar (without the tenant's overrides, which only the scheduler reads), within a year.
    private DateTimeOffset? NextOccurrence(JobDefinition job, DateTimeOffset now)
    {
        if (job.Schedule is not { } schedule)
        {
            return null;
        }

        var calendar = job.Calendar is { } name ? _catalog.Calendar(name) : null;
        var limit = now.AddYears(1);
        for (var next = schedule.NextAfter(now); next is { } at && at <= limit; next = schedule.NextAfter(at))
        {
            if (calendar is null || calendar.IsWorkingDay(schedule.LocalDate(at)))
            {
                return at;
            }
        }

        return null;
    }
}
