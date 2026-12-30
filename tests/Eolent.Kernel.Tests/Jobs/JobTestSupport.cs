using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;

namespace Eolent.Kernel.Tests.Jobs;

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
                .Where(r => r.Status is JobRunStatus.Queued or JobRunStatus.RetryWaiting && r.Trigger != JobTrigger.Queue && r.NextAttemptAt <= now && jobs.Contains(r.Job))
                .OrderBy(static r => r.NextAttemptAt)
                .Take(limit)]);
        }
    }

    public Task<IReadOnlyList<Guid>> GetDueEntryTenantsAsync(DateTimeOffset now, IReadOnlyCollection<string> jobs, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<Guid>>([.. DueEntries(now, jobs).Select(static r => r.TenantKey).Distinct()]);
        }
    }

    public Task<IReadOnlyList<JobRun>> GetDueEntriesAsync(Guid tenantKey, DateTimeOffset now, int limit, IReadOnlyCollection<string> jobs, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<JobRun>>([.. DueEntries(now, jobs).Where(r => r.TenantKey == tenantKey).OrderBy(static r => r.NextAttemptAt).ThenBy(static r => r.Id).Take(limit)]);
        }
    }

    private IEnumerable<JobRun> DueEntries(DateTimeOffset now, IReadOnlyCollection<string> jobs) => _runs.Values.Where(r =>
        r.Status is JobRunStatus.Queued or JobRunStatus.RetryWaiting && r.Trigger == JobTrigger.Queue && r.NextAttemptAt <= now && jobs.Contains(r.Job)
        && !(_schedules.TryGetValue((r.Job, r.TenantKey), out var state) && state.Paused));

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
            if (final && run.Trigger != JobTrigger.Queue)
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
