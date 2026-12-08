using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;

namespace Eolent.Kernel.Tests.Jobs;

/// <summary>A clock the test moves. Timers (Task.Delay and timed cancellation over this provider) fire when the clock passes their time.</summary>
internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public void Advance(TimeSpan by)
    {
        List<ManualTimer> due;
        lock (_gate)
        {
            _now += by;
            due = [.. _timers.Where(t => t.Due is { } at && at <= _now)];
        }

        foreach (var timer in due)
        {
            timer.Fire();
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        lock (_gate)
        {
            _timers.Add(timer);
        }

        return timer;
    }

    private sealed class ManualTimer(ManualTime clock, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? Due { get; private set; }

        private TimeSpan _period = Timeout.InfiniteTimeSpan;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.GetUtcNow() + dueTime;
            _period = period;
            return true;
        }

        public void Fire()
        {
            Due = _period == Timeout.InfiniteTimeSpan || _period == TimeSpan.Zero ? null : Due + _period;
            callback(state);
        }

        public void Dispose() => Due = null;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>The store contract in memory: the unique key, the lock and the conditions of every change, under one lock.</summary>
internal sealed class InMemoryJobRunStore : IJobRunStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, JobRun> _runs = [];
    private readonly Dictionary<(string, Guid), JobScheduleState> _schedules = [];
    private readonly HashSet<(string, Guid)> _locks = [];

    public List<JobRun> Failed { get; } = [];

    public IReadOnlyList<JobRun> Runs
    {
        get
        {
            lock (_gate)
            {
                return [.. _runs.Values.OrderBy(static r => r.ScheduledAt)];
            }
        }
    }

    public JobRun Run(Guid id)
    {
        lock (_gate)
        {
            return _runs[id];
        }
    }

    public void Put(JobRun run, bool locked)
    {
        lock (_gate)
        {
            _runs[run.Id] = run;
            if (locked)
            {
                _locks.Add((run.Job, run.TenantKey));
            }
        }
    }

    public void SetSchedule(JobScheduleState state)
    {
        lock (_gate)
        {
            _schedules[(state.Job, state.TenantKey)] = state;
        }
    }

    public JobScheduleState? Schedule(string job, Guid key)
    {
        lock (_gate)
        {
            return _schedules.GetValueOrDefault((job, key));
        }
    }

    public Task<IReadOnlyList<JobScheduleState>> GetSchedulesAsync(string job, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<JobScheduleState>>([.. _schedules.Values.Where(s => s.Job == job)]);
        }
    }

    public Task EnsureScheduleAsync(string job, Guid tenantKey, DateTimeOffset now, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _schedules.TryAdd((job, tenantKey), new JobScheduleState(job, tenantKey, now, null, false));
        }

        return Task.CompletedTask;
    }

    public Task AdvanceCursorAsync(string job, Guid tenantKey, DateTimeOffset occurrence, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_schedules.TryGetValue((job, tenantKey), out var state) && (state.Cursor is null || state.Cursor < occurrence))
            {
                _schedules[(job, tenantKey)] = state with { Cursor = occurrence };
            }
        }

        return Task.CompletedTask;
    }

    public Task<JobClaimResult> ClaimAsync(JobRun run, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_runs.Values.Any(r => r.Job == run.Job && r.TenantKey == run.TenantKey && r.ScheduledAt == run.ScheduledAt))
            {
                return Task.FromResult(JobClaimResult.AlreadyClaimed);
            }

            if (!_locks.Add((run.Job, run.TenantKey)))
            {
                if (run.Trigger == JobTrigger.Schedule)
                {
                    _runs[run.Id] = run with { Status = JobRunStatus.Skipped, NextAttemptAt = null, FinishedAt = run.NextAttemptAt };
                }

                return Task.FromResult(JobClaimResult.AlreadyRunning);
            }

            _runs[run.Id] = run;
            return Task.FromResult(JobClaimResult.Claimed);
        }
    }

    public Task<IReadOnlyList<JobRun>> GetDueAsync(DateTimeOffset now, int limit, IReadOnlyCollection<string> jobs, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<JobRun>>([.. _runs.Values
                .Where(r => r.Status is JobRunStatus.Queued or JobRunStatus.RetryWaiting && r.NextAttemptAt <= now && jobs.Contains(r.Job))
                .OrderBy(static r => r.NextAttemptAt)
                .Take(limit)]);
        }
    }

    public Task<IReadOnlyList<JobRun>> GetRunningAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<JobRun>>([.. _runs.Values.Where(static r => r.Status == JobRunStatus.Running)]);
        }
    }

    public Task<bool> StartAttemptAsync(JobRun run, string owner, DateTimeOffset now, string? traceparent, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!Matches(run))
            {
                return Task.FromResult(false);
            }

            _runs[run.Id] = _runs[run.Id] with
            {
                Status = JobRunStatus.Running,
                Attempt = run.Attempt + 1,
                Owner = owner,
                HeartbeatAt = now,
                StartedAt = _runs[run.Id].StartedAt ?? now,
                NextAttemptAt = null,
                Traceparent = traceparent,
            };
            return Task.FromResult(true);
        }
    }

    public Task<bool> HeartbeatAsync(Guid runId, int attempt, string owner, DateTimeOffset now, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var current = _runs[runId];
            if (current.Status != JobRunStatus.Running || current.Attempt != attempt || current.Owner != owner)
            {
                return Task.FromResult(false);
            }

            _runs[runId] = current with { HeartbeatAt = now };
            return Task.FromResult(true);
        }
    }

    public Task<bool> FinishAttemptAsync(JobRun run, JobAttemptOutcome outcome, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!Matches(run) || run.Status != JobRunStatus.Running || (outcome.TakesOver && _runs[run.Id].HeartbeatAt != run.HeartbeatAt))
            {
                return Task.FromResult(false);
            }

            var final = outcome.Status != JobRunStatus.RetryWaiting;
            var updated = _runs[run.Id] with
            {
                Status = outcome.Status,
                NextAttemptAt = outcome.NextAttemptAt,
                FinishedAt = final ? outcome.At : null,
                Error = outcome.Error,
                Owner = null,
                Attempt = outcome.GivesAttemptBack ? run.Attempt - 1 : run.Attempt,
            };
            _runs[run.Id] = updated;
            if (final)
            {
                _locks.Remove((run.Job, run.TenantKey));
            }

            if (outcome.Status == JobRunStatus.Failed)
            {
                Failed.Add(updated);
            }

            return Task.FromResult(true);
        }
    }

    private bool Matches(JobRun run) => _runs.TryGetValue(run.Id, out var current) && current.Status == run.Status && current.Attempt == run.Attempt;
}

internal sealed class StubCatalog(params ModuleManifest[] manifests) : IModuleCatalog
{
    public IReadOnlyList<ModuleManifest> Manifests { get; } = manifests;

    public ModuleManifest? Find(string name) => Manifests.FirstOrDefault(m => m.Name == name);
}

internal sealed class StubTenants(params Guid[] tenants) : IActiveTenantList
{
    public Task<IReadOnlyList<Guid>> ListActiveAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>(tenants);
}

internal sealed class StubOverrides : IHolidayOverrides
{
    public Dictionary<(Guid Tenant, DateOnly Day), bool> Days { get; } = [];

    public Task<IReadOnlyDictionary<DateOnly, bool>> GetAsync(Guid tenantId, string calendar, DateOnly first, DateOnly last, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<DateOnly, bool>>(Days.Where(d => d.Key.Tenant == tenantId && d.Key.Day >= first && d.Key.Day <= last).ToDictionary(static d => d.Key.Day, static d => d.Value));
}
