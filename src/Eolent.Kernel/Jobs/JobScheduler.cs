using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Events;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Kernel.Jobs;

/// <summary>Wakes the scheduler when a run was asked for, so it does not wait for the next poll.</summary>
public sealed class JobSignal : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(0, 1);

    /// <summary>Called after a run was created.</summary>
    public void Notify()
    {
        try
        {
            _semaphore.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signalled.
        }
    }

    /// <inheritdoc />
    public void Dispose() => _semaphore.Dispose();

    internal Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) => _semaphore.WaitAsync(timeout, cancellationToken);
}

/// <summary>
/// The scheduler of one instance (spec/jobs.md, ADR 0019). Every <see cref="TickAsync"/> it claims the due occurrences of the scheduled jobs by a unique insert, takes over the attempts of
/// stopped instances, and starts the due attempts, each in a scope of its own with the run's tenant and the <c>system</c> actor. Several instances run the same scheduler over the same
/// store; the store's unique key and conditional updates decide which instance does what.
/// </summary>
public sealed partial class JobScheduler : IAsyncDisposable
{
    /// <summary>The source of the activity of each attempt, so its traces and logs can be found from the run's <c>traceparent</c>.</summary>
    public static readonly ActivitySource Activities = new("Eolent.Jobs");

    private const int MaxError = 1000;

    private readonly JobCatalog _catalog;
    private readonly IServiceScopeFactory _scopes;
    private readonly JobsOptions _options;
    private readonly TimeProvider _time;
    private readonly IIdGenerator _ids;
    private readonly ILogger<JobScheduler> _logger;
    private readonly ConcurrentDictionary<Guid, Task> _attempts = new();
    private readonly ConcurrentDictionary<Guid, byte> _entries = new();
    private readonly string[] _runJobs;
    private readonly string[] _queueJobs;
    private Guid _lastTenant;
    private bool _entriesWaiting;
    private readonly CancellationTokenSource _stopping = new();
    private int _stopped;

    /// <summary>Creates the scheduler.</summary>
    public JobScheduler(JobCatalog catalog, IServiceScopeFactory scopes, JobsOptions options, TimeProvider time, IIdGenerator ids, ILogger<JobScheduler> logger)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(logger);
        _catalog = catalog;
        _runJobs = [.. catalog.Jobs.Where(static j => !j.IsQueue).Select(static j => j.Name)];
        _queueJobs = [.. catalog.Jobs.Where(static j => j.IsQueue).Select(static j => j.Name)];
        _scopes = scopes;
        _options = options;
        _time = time;
        _ids = ids;
        _logger = logger;
    }

    /// <summary>The number of attempts this instance is running.</summary>
    public int RunningAttempts => _attempts.Count;

    /// <summary>
    /// Checks at startup what the jobs need from the host: an <see cref="IActiveTenantList"/> or a single deployment for <c>perTenant</c> jobs, a bound tenant for each module with
    /// <c>boundTenant</c> jobs. Throws <see cref="InvalidOperationException"/> naming what is missing.
    /// </summary>
    public void CheckHost(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var problems = new List<string>();
        if (_catalog.Jobs.Any(static j => j.Tenancy == JobTenancy.PerTenant)
            && services.GetService<IServiceProviderIsService>()?.IsService(typeof(IActiveTenantList)) != true
            && SingleTenantOf(services) is null)
        {
            problems.Add("perTenant jobs need the active tenants: add the tenants module (it registers IActiveTenantList), or run a single deployment (TenancyOptions.Mode SingleTenant with its BuiltInTenantId)");
        }

        // In a scope of its own: an application's provider may be scoped.
        using var scope = services.CreateScope();
        var bound = scope.ServiceProvider.GetService<IBoundTenantProvider>();
        foreach (var module in _catalog.Jobs.Where(static j => j.Tenancy == JobTenancy.BoundTenant).Select(static j => j.Module).Distinct())
        {
            if (bound?.BoundTenantOf(module) is null)
            {
                problems.Add($"module \"{module}\" has boundTenant jobs but no bound tenant: set Eolent:BoundTenants:<module> to the tenant's id, run a single deployment (its built-in tenant is the bound tenant) or register an IBoundTenantProvider");
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException("The background jobs cannot run: " + string.Join("; ", problems) + ".");
        }
    }

    /// <summary>One round: claim due occurrences, take over stopped attempts, start due attempts. The attempts run on after it returns.</summary>
    public async Task TickAsync(CancellationToken cancellationToken)
    {
        await ScheduleAsync(cancellationToken).ConfigureAwait(false);
        await TakeOverAsync(cancellationToken).ConfigureAwait(false);
        await StartDueAsync(cancellationToken).ConfigureAwait(false);
        await StartEntriesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Waits until the attempts this instance runs now have ended.</summary>
    public Task WhenIdleAsync() => Task.WhenAll(_attempts.Values);

    /// <summary>Cancels the running attempts (the application stops) and waits for them to record their end.</summary>
    /// <remarks>Called by the container; waits at most 30 seconds, like <see cref="StopAsync"/>.</remarks>
    public async ValueTask DisposeAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await StopAsync(limit.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Cancels the running attempts (the application stops) and waits for them to record their end until <paramref name="cancellationToken"/> is cancelled (the host's shutdown timeout).
    /// An attempt that has not ended by then is left as it is: another instance takes it over after its timeout. Calling it again does nothing more.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 0)
        {
            await _stopping.CancelAsync().ConfigureAwait(false);
        }

        try
        {
            await WhenIdleAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LogStopTimedOut(_attempts.Count);
        }
    }

    private TimeSpan OnTime => _options.OnTime > _options.PollInterval * 2 ? _options.OnTime : _options.PollInterval * 2;

    private async Task ScheduleAsync(CancellationToken cancellationToken)
    {
        var scope = _scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var services = scope.ServiceProvider;
            var store = services.GetRequiredService<IJobRunStore>();
            IReadOnlyList<Guid>? active = null;
            foreach (var job in _catalog.Jobs.Where(static j => j.Schedule is not null))
            {
                try
                {
                    if (job.Tenancy == JobTenancy.PerTenant)
                    {
                        active ??= await ActiveTenantsAsync(services, cancellationToken).ConfigureAwait(false);
                    }

                    IReadOnlyList<Guid> targets = job.Tenancy switch
                    {
                        JobTenancy.Host => [JobTenantKey.Host],
                        JobTenancy.PerTenant => active!,
                        _ => services.GetService<IBoundTenantProvider>()?.BoundTenantOf(job.Module) is { } bound ? [bound] : [],
                    };
                    await ScheduleAsync(job, targets, store, services, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    LogScheduleFailed(exception, job.Name);
                }
            }
        }
    }

    private async Task ScheduleAsync(JobDefinition job, IReadOnlyList<Guid> targets, IJobRunStore store, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (targets.Count == 0)
        {
            return;
        }

        var schedule = job.Schedule!;
        var states = (await store.GetSchedulesAsync(job.Name, cancellationToken).ConfigureAwait(false)).ToDictionary(static s => s.TenantKey);
        foreach (var key in targets)
        {
            var now = _time.GetUtcNow();
            if (!states.TryGetValue(key, out var state))
            {
                // A job counts its occurrences from the moment it is known to the target: installing a module or creating a tenant starts no catch-up run (spec/jobs.md section 3).
                await store.EnsureScheduleAsync(job.Name, key, now, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (state.Paused)
            {
                continue;
            }

            var after = state.Cursor is { } cursor && cursor > state.KnownSince ? cursor : state.KnownSince;
            if (schedule.NextAfter(after) is not { } first || first > now)
            {
                continue;
            }

            var calendar = await CalendarAsync(job, key, schedule, after, now, services, cancellationToken).ConfigureAwait(false);
            var occurrence = schedule.LatestBetween(after, now, calendar);
            if (occurrence is not { } due)
            {
                // Every occurrence since the cursor fell on a day that is not a working day: skipped, not moved.
                await store.AdvanceCursorAsync(job.Name, key, schedule.LatestBetween(after, now)!.Value, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (job.Manifest.MissedRuns == MissedRuns.Skip && now - due > OnTime)
            {
                LogMissedSkipped(job.Name, key, due);
                await store.AdvanceCursorAsync(job.Name, key, due, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var result = await store.ClaimAsync(
                new JobRun
                {
                    Id = _ids.NewId(),
                    Job = job.Name,
                    TenantKey = key,
                    ScheduledAt = due,
                    Trigger = JobTrigger.Schedule,
                    Status = JobRunStatus.Queued,
                    MaxAttempts = job.MaxAttempts,
                    NextAttemptAt = now,
                },
                cancellationToken).ConfigureAwait(false);
            await store.AdvanceCursorAsync(job.Name, key, due, cancellationToken).ConfigureAwait(false);
            if (result == JobClaimResult.AlreadyRunning)
            {
                LogOverlapSkipped(job.Name, key, due);
            }
        }
    }

    private static async Task<IReadOnlyList<Guid>> ActiveTenantsAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        if (services.GetService<ITenancyMode>() is not { Mode: TenancyMode.SingleTenant } && services.GetService<IActiveTenantList>() is { } list)
        {
            return await list.ListActiveAsync(cancellationToken).ConfigureAwait(false);
        }

        return SingleTenantOf(services) is { } single ? [single] : [];
    }

    /// <summary>
    /// The one tenant of a deployment that has only one: the built-in tenant of a single deployment (spec/jobs.md section 4: <c>perTenant</c> and <c>boundTenant</c> jobs run once, in it).
    /// </summary>
    internal static Guid? SingleTenantOf(IServiceProvider services)
    {
        return services.GetService<ITenancyMode>() is { Mode: TenancyMode.SingleTenant, BuiltInTenantId: { } builtIn } ? builtIn : null;
    }

    // The calendar of a target: the job's calendar, with the tenant's holiday overrides for tenant runs (host jobs use the calendars without them, spec/jobs.md section 6).
    private async Task<Func<DateOnly, bool>?> CalendarAsync(JobDefinition job, Guid key, JobSchedule schedule, DateTimeOffset after, DateTimeOffset now, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (job.Calendar is not { } name)
        {
            return null;
        }

        var calendar = _catalog.Calendar(name)!;
        if (JobTenantKey.TenantOf(key) is not { } tenant || services.GetService<IHolidayOverrides>() is not { } overrides)
        {
            return calendar.IsWorkingDay;
        }

        var from = schedule.LocalDate(after);
        var to = schedule.LocalDate(now);
        var days = await overrides.GetAsync(tenant, name, from, to, cancellationToken).ConfigureAwait(false);
        return days.Count == 0 ? calendar.IsWorkingDay : day => days.TryGetValue(day, out var working) ? working : calendar.IsWorkingDay(day);
    }

    private async Task TakeOverAsync(CancellationToken cancellationToken)
    {
        var scope = _scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var store = scope.ServiceProvider.GetRequiredService<IJobRunStore>();
            var now = _time.GetUtcNow();
            foreach (var run in await store.GetRunningAsync(cancellationToken).ConfigureAwait(false))
            {
                var timeout = _catalog.Find(run.Job)?.Timeout ?? TimeSpan.FromMinutes(10);
                if (_attempts.ContainsKey(run.Id) || run.HeartbeatAt is not { } heartbeat || now - heartbeat <= timeout)
                {
                    continue;
                }

                // The instance that ran the attempt stopped: the attempt counts as failed, and the run waits for its next attempt or ends.
                var outcome = Failure(run, now, "The instance running the attempt stopped.", _catalog.Find(run.Job)) with { TakesOver = true };
                if (await store.FinishAttemptAsync(run, outcome, cancellationToken).ConfigureAwait(false))
                {
                    LogTakenOver(run.Job, run.Id, run.Attempt, run.Owner);
                }
            }
        }
    }

    private async Task StartDueAsync(CancellationToken cancellationToken)
    {
        var free = _options.MaxConcurrentRuns - (_attempts.Count - _entries.Count);
        if (free <= 0)
        {
            return;
        }

        var scope = _scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var store = scope.ServiceProvider.GetRequiredService<IJobRunStore>();
            foreach (var run in await store.GetDueAsync(_time.GetUtcNow(), free, _runJobs, cancellationToken).ConfigureAwait(false))
            {
                await StartAsync(store, run, null, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // Entries have a share of their own, and the tenants with waiting entries take turns: the next round starts with the tenant after the last one served, one entry each until the share
    // is full (spec/jobs.md section 9, fairness).
    private async Task StartEntriesAsync(CancellationToken cancellationToken)
    {
        var free = _options.MaxConcurrentEntries - _entries.Count;
        if (_queueJobs.Length == 0 || free <= 0)
        {
            return;
        }

        var scope = _scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var services = scope.ServiceProvider;
            var store = services.GetRequiredService<IJobRunStore>();
            var waiting = await store.GetDueEntryTenantsAsync(_time.GetUtcNow(), _queueJobs, cancellationToken).ConfigureAwait(false);
            if (waiting.Count == 0)
            {
                return;
            }

            // Entries of a suspended tenant wait. A boundTenant job's entries are of its bound tenant, which is one of these.
            var active = (await ActiveTenantsAsync(services, cancellationToken).ConfigureAwait(false)).ToHashSet();
            var tenants = waiting.Where(active.Contains).Order().ToList();
            var after = tenants.FindIndex(t => t.CompareTo(_lastTenant) > 0);
            var queues = new Queue<(Guid Tenant, Queue<JobRun> Entries)>();
            foreach (var tenant in tenants.Skip(Math.Max(after, 0)).Concat(tenants.Take(Math.Max(after, 0))).Take(free))
            {
                var entries = await store.GetDueEntriesAsync(tenant, _time.GetUtcNow(), free, _queueJobs, cancellationToken).ConfigureAwait(false);
                queues.Enqueue((tenant, new Queue<JobRun>(entries)));
            }

            // An entry that ends starts the next round only when this one may have left others waiting (the share was full, or another instance took one); otherwise the poll finds new ones.
            var signal = services.GetService<JobSignal>();
            var lost = false;
            while (free > 0 && queues.TryDequeue(out var next))
            {
                if (!next.Entries.TryDequeue(out var run))
                {
                    continue;
                }

                if (await StartAsync(store, run, signal, cancellationToken).ConfigureAwait(false))
                {
                    free--;
                    _lastTenant = next.Tenant;
                }
                else
                {
                    lost = true;
                }

                queues.Enqueue(next);
            }

            _entriesWaiting = free == 0 || lost;
        }
    }

    // Claims the next attempt of a run and starts it; false when another instance was first or the job is not known here. A signal is given when the attempt of an entry ends, so the
    // entries that wait are started without waiting for the next poll.
    private async Task<bool> StartAsync(IJobRunStore store, JobRun run, JobSignal? refill, CancellationToken cancellationToken)
    {
        if (_catalog.Find(run.Job) is not { } job)
        {
            LogUnknownJob(run.Job, run.Id);
            return false;
        }

        // Each attempt is a trace of its own (a root activity, also when no listener samples it), so the run's traceparent finds its logs and spans.
        var previous = Activity.Current;
        Activity.Current = null;
        var activity = Activities.StartActivity("eolent.job " + job.Name, ActivityKind.Internal) ?? new Activity("eolent.job " + job.Name).Start();
        activity.SetTag("eolent.job", job.Name);
        activity.SetTag("eolent.job_run", run.Id.ToString());
        var now = _time.GetUtcNow();
        bool started;
        try
        {
            started = await store.StartAttemptAsync(run, _options.InstanceName, now, activity.Id, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            activity.Dispose();
            Activity.Current = previous;
            throw;
        }

        if (!started)
        {
            activity.Dispose();
            Activity.Current = previous;
            return false;
        }

        var running = run with
        {
            Status = JobRunStatus.Running,
            Attempt = run.Attempt + 1,
            Owner = _options.InstanceName,
            HeartbeatAt = now,
            StartedAt = run.StartedAt ?? now,
            Traceparent = activity.Id,
        };
        var entry = run.Trigger == JobTrigger.Queue;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = Task.Run(async () =>
        {
            await gate.Task.ConfigureAwait(false);
            await RunAttemptAsync(job, running, activity).ConfigureAwait(false);
        }, CancellationToken.None);
        _attempts[run.Id] = attempt;
        if (entry)
        {
            _entries[run.Id] = 0;
        }

        _ = attempt.ContinueWith(
            _ =>
            {
                _entries.TryRemove(run.Id, out var _);
                _attempts.TryRemove(run.Id, out var _);
                if (entry && _entriesWaiting)
                {
                    refill?.Notify();
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        Activity.Current = previous;
        gate.SetResult();
        return true;
    }

    private async Task RunAttemptAsync(JobDefinition job, JobRun run, Activity activity)
    {
        using var activityScope = activity;
        using var lost = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(job.Timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token, timeout.Token, lost.Token);
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = HeartbeatAsync(job, run, lost, heartbeatStop.Token);
        Exception? failure = null;
        try
        {
            var scope = _scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                using (AmbientTenantContext.Use(run.TenantId))
                using (AmbientEventContext.Use(SystemActor(run)))
                {
                    var instance = (IJob)scope.ServiceProvider.GetRequiredService(_catalog.TypeOf(job.Name));
                    var context = new JobContext(job.Name, run.Id, run.TenantId, run.ScheduledAt, run.Trigger, run.Attempt, run.MaxAttempts) { Key = run.Key };
                    await instance.RunAsync(context, linked.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
        }

        if (lost.IsCancellationRequested)
        {
            // Another instance took the attempt over; the run is no longer this instance's to record.
            LogLost(job.Name, run.Id, run.Attempt);
            return;
        }

        var now = _time.GetUtcNow();
        JobAttemptOutcome outcome;
        if (failure is null)
        {
            outcome = new JobAttemptOutcome(JobRunStatus.Succeeded, now);
        }
        else if (_stopping.IsCancellationRequested && !timeout.IsCancellationRequested)
        {
            // The application is stopping: the attempt was interrupted, not failed. It gives its attempt back and the run is started again at once by an instance that runs (this one after a
            // restart), so a deployment does not use up the attempts of a run (spec/jobs.md section 1: an interrupted attempt is run again).
            LogInterrupted(job.Name, run.Id, run.Attempt);
            outcome = new JobAttemptOutcome(JobRunStatus.RetryWaiting, now, now, "The instance stopped during the attempt; it runs again.", GivesAttemptBack: true);
        }
        else
        {
            var reason = timeout.IsCancellationRequested ? $"The attempt exceeded its timeout of {job.Manifest.Timeout}." : Summary(failure);
            LogAttemptFailed(failure, job.Name, run.Id, run.Attempt);
            outcome = Failure(run, now, reason, job);
        }

        try
        {
            var scope = _scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var store = scope.ServiceProvider.GetRequiredService<IJobRunStore>();
                if (!await store.FinishAttemptAsync(run, outcome, CancellationToken.None).ConfigureAwait(false))
                {
                    LogLost(job.Name, run.Id, run.Attempt);
                }
            }
        }
        catch (Exception exception)
        {
            // The end could not be recorded (the database is down): the heartbeat stops, so another instance takes the attempt over after the timeout and runs it again.
            LogFinishFailed(exception, job.Name, run.Id);
        }
    }

    private async Task HeartbeatAsync(JobDefinition job, JobRun run, CancellationTokenSource lost, CancellationToken stop)
    {
        var interval = job.Timeout / 3 < _options.MaxHeartbeatInterval ? job.Timeout / 3 : _options.MaxHeartbeatInterval;
        if (interval < TimeSpan.FromMilliseconds(200))
        {
            interval = TimeSpan.FromMilliseconds(200);
        }

        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, _time, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                var scope = _scopes.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    var store = scope.ServiceProvider.GetRequiredService<IJobRunStore>();
                    if (!await store.HeartbeatAsync(run.Id, run.Attempt, _options.InstanceName, _time.GetUtcNow(), CancellationToken.None).ConfigureAwait(false))
                    {
                        await lost.CancelAsync().ConfigureAwait(false);
                        return;
                    }
                }
            }
            catch (Exception exception)
            {
                // A missed heartbeat is not fatal; if they keep failing, another instance takes the attempt over after the timeout.
                LogHeartbeatFailed(exception, job.Name, run.Id);
            }
        }
    }

    // A failed attempt: the run waits for the job's backoff before the next attempt (a takeover included), or ends failed after the last one. A run of a job no installed module declares any more
    // gets no backoff; nothing will start it again anyway.
    private static JobAttemptOutcome Failure(JobRun run, DateTimeOffset now, string error, JobDefinition? job)
    {
        if (run.Attempt >= run.MaxAttempts)
        {
            return new JobAttemptOutcome(JobRunStatus.Failed, now, Error: error);
        }

        var wait = job?.BackoffBefore(run.Attempt + 1) ?? TimeSpan.Zero;
        return new JobAttemptOutcome(JobRunStatus.RetryWaiting, now, now + wait, error);
    }

    private static EventContext SystemActor(JobRun run) => new(run.TenantId, ActorType.System, null)
    {
        ActorExtensions = new Dictionary<string, string> { ["x-component"] = run.Job, ["x-jobRun"] = run.Id.ToString() },
    };

    // The summary people see: the type and the message, on one line, cut. Never the stack trace (spec/jobs.md section 4).
    internal static string Summary(Exception exception)
    {
        var text = (exception.GetType().Name + ": " + exception.Message).ReplaceLineEndings(" ");
        return text.Length <= MaxError ? text : text[..(MaxError - 1)] + "…";
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The application stopped with {Count} job attempts still running; other instances take them over after their timeout")]
    private partial void LogStopTimedOut(int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Scheduling the job {Job} failed; the other jobs go on")]
    private partial void LogScheduleFailed(Exception exception, string job);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job}: the missed occurrence {Occurrence} of tenant key {TenantKey} is not run (missedRuns skip)")]
    private partial void LogMissedSkipped(string job, Guid tenantKey, DateTimeOffset occurrence);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job}: the occurrence {Occurrence} of tenant key {TenantKey} is skipped because a run is in progress")]
    private partial void LogOverlapSkipped(string job, Guid tenantKey, DateTimeOffset occurrence);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job}: attempt {Attempt} of run {RunId} was taken over; its instance {Owner} stopped sending heartbeats")]
    private partial void LogTakenOver(string job, Guid runId, int attempt, string? owner);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {RunId} names the job {Job}, which no installed module declares; it is left as it is")]
    private partial void LogUnknownJob(string job, Guid runId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job}: attempt {Attempt} of run {RunId} was interrupted because the instance is stopping; the run starts again")]
    private partial void LogInterrupted(string job, Guid runId, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job}: attempt {Attempt} of run {RunId} failed")]
    private partial void LogAttemptFailed(Exception exception, string job, Guid runId, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job}: attempt {Attempt} of run {RunId} was taken over by another instance; its end is not recorded here")]
    private partial void LogLost(string job, Guid runId, int attempt);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {Job}: the end of run {RunId} could not be recorded; another instance will take the attempt over")]
    private partial void LogFinishFailed(Exception exception, string job, Guid runId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job}: a heartbeat of run {RunId} could not be recorded")]
    private partial void LogHeartbeatFailed(Exception exception, string job, Guid runId);
}
