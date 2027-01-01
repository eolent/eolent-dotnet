using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Jobs.Api;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Shared.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Jobs.DataContract;

/// <summary>
/// The scheduler's claim on a real database (spec/jobs.md section 4, ADR 0019 decision 3, plan docs/plans/background-jobs.md): the unique insert gives one run per occurrence however many instances
/// race, the lock keeps runs of a job from overlapping, every change of an attempt is conditional, and two scheduler instances, one of them stopped in the middle of an attempt, give each occurrence
/// one run and one successful outcome. An attempt runs at least once, so the interrupted one runs again: that is why a job must be idempotent. If these fail on a database, decision IQ1 is reopened.
/// </summary>
public abstract class JobsDataContract
{
    private const string Every = "Probe.Jobs.Every";
    private const string Slow = "Probe.Jobs.Slow";
    private const string Send = "Probe.Jobs.Send";

    private static readonly Guid TenantA = Guid.Parse("6b1f0f7e-0000-4000-8000-00000000000a");
    private static readonly Guid TenantB = Guid.Parse("c2d4e6f8-0000-4000-8000-00000000000b");

    private static readonly DateTimeOffset Start = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);

    /// <summary>Configures the provider for the database called <paramref name="database"/>, creating the database and its schema when the provider needs it.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    [Fact]
    public async Task Of_many_instances_that_claim_the_same_occurrence_at_once_exactly_one_inserts_it()
    {
        var database = Guid.NewGuid().ToString();
        await using var one = Instance(database, "one", new ManualClock(Start), new Probe());
        var run = NewRun(Every, Start);

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            await using var scope = one.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IJobRunStore>().ClaimAsync(run with { Id = Guid.CreateVersion7() }, CancellationToken.None);
        })));

        Assert.Equal(1, results.Count(static r => r == JobClaimResult.Claimed));
        Assert.All(results.Where(static r => r != JobClaimResult.Claimed), static r => Assert.Equal(JobClaimResult.AlreadyClaimed, r));
        Assert.Single(await RunsAsync(one));
    }

    [Fact]
    public async Task The_lock_records_an_overlapping_occurrence_as_skipped_and_refuses_a_run_asked_for_by_hand()
    {
        var database = Guid.NewGuid().ToString();
        await using var one = Instance(database, "one", new ManualClock(Start), new Probe());
        var store = Store(one);

        Assert.Equal(JobClaimResult.Claimed, await store.ClaimAsync(NewRun(Every, Start), CancellationToken.None));
        Assert.Equal(JobClaimResult.AlreadyRunning, await Store(one).ClaimAsync(NewRun(Every, Start.AddMinutes(1)), CancellationToken.None));
        Assert.Equal(JobClaimResult.AlreadyRunning, await Store(one).ClaimAsync(NewRun(Every, Start.AddMinutes(1).AddSeconds(5)) with { Trigger = JobTrigger.Manual }, CancellationToken.None));
        Assert.Equal(JobClaimResult.AlreadyClaimed, await Store(one).ClaimAsync(NewRun(Every, Start.AddMinutes(1)), CancellationToken.None));

        // Another tenant key has a lock of its own, and the reads keep the keys apart.
        var tenant = Guid.CreateVersion7();
        Assert.Equal(JobClaimResult.Claimed, await Store(one).ClaimAsync(NewRun(Every, Start.AddMinutes(1)) with { TenantKey = tenant }, CancellationToken.None));

        Assert.Equal([JobRunStatus.Queued, JobRunStatus.Skipped], (await RunsAsync(one)).Select(static r => r.Status));
        Assert.Equal(tenant, Assert.Single(await RunsAsync(one, tenant)).TenantKey);
    }

    [Fact]
    public async Task Of_two_instances_that_start_the_same_attempt_at_once_exactly_one_does_and_a_stale_end_changes_nothing()
    {
        var database = Guid.NewGuid().ToString();
        await using var one = Instance(database, "one", new ManualClock(Start), new Probe());
        var run = NewRun(Every, Start);
        await Store(one).ClaimAsync(run, CancellationToken.None);

        var started = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => Store(one).StartAttemptAsync(run, "instance-" + i, Start, null, CancellationToken.None))));
        Assert.Equal(1, started.Count(static s => s));

        var running = run with { Status = JobRunStatus.Running, Attempt = 1 };
        Assert.False(await Store(one).FinishAttemptAsync(running with { Attempt = 2 }, new JobAttemptOutcome(JobRunStatus.Succeeded, Start), CancellationToken.None));
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Store(one).FinishAttemptAsync(running, new JobAttemptOutcome(JobRunStatus.Failed, Start, Error: "x"), CancellationToken.None))));
        Assert.Equal(1, outcomes.Count(static o => o));

        var stored = Assert.Single(await RunsAsync(one));
        Assert.Equal(JobRunStatus.Failed, stored.Status);
        await using var scope = one.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<EolentDbContext>();
        Assert.Single(await context.Outbox.Where(static o => o.Type == "jobs.host-run.failed").ToListAsync());

        // The lock went with the end, so the job can run again.
        Assert.Equal(JobClaimResult.Claimed, await Store(one).ClaimAsync(NewRun(Every, Start.AddMinutes(1)), CancellationToken.None));
    }

    [Fact]
    public async Task Two_instances_give_every_occurrence_one_run_and_one_success()
    {
        var database = Guid.NewGuid().ToString();
        var time = new ManualClock(Start);
        var probe = new Probe();
        await using var one = Instance(database, "one", time, probe);
        await using var two = Instance(database, "two", time, probe);
        var schedulers = new[] { one.GetRequiredService<JobScheduler>(), two.GetRequiredService<JobScheduler>() };
        await TickAsync(schedulers);

        for (var minute = 1; minute <= 6; minute++)
        {
            time.Advance(TimeSpan.FromMinutes(1));
            await TickAsync(schedulers);
        }

        var runs = (await RunsAsync(one)).Where(static r => r.Job == Every).ToList();
        Assert.Equal(6, runs.Count);
        Assert.Equal(6, runs.Select(static r => r.ScheduledAt).Distinct().Count());
        Assert.All(runs, static r => Assert.Equal((JobRunStatus.Succeeded, 1), (r.Status, r.Attempt)));
        Assert.All(runs, r => Assert.Equal(1, probe.Attempts[r.Id]));
    }

    [Fact]
    public async Task An_attempt_of_a_stopped_instance_is_taken_over_and_the_run_succeeds_once()
    {
        var database = Guid.NewGuid().ToString();
        var probe = new Probe();
        try
        {
            await TakeOverAsync(database, probe);
        }
        finally
        {
            // The slow job ignores its cancellation; an assertion that failed must not leave it running, or disposing the instances waits for it.
            probe.Release.TrySetResult();
        }
    }

    private async Task TakeOverAsync(string database, Probe probe)
    {
        // Each instance has its own clock, as machines do: the one that stops has a clock nobody moves, so it never sends another heartbeat.
        var stopped = new ManualClock(Start);
        var time = new ManualClock(Start);
        await using var one = Instance(database, "one", stopped, probe);
        await using var two = Instance(database, "two", time, probe);
        var run = NewRun(Slow, Start) with { Trigger = JobTrigger.Manual, MaxAttempts = 3 };
        await Store(one).ClaimAsync(run, CancellationToken.None);
        var first = one.GetRequiredService<JobScheduler>();
        await first.TickAsync(CancellationToken.None);
        await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // The timeout of the slow job is two minutes: until then the attempt belongs to the stopped instance.
        var second = two.GetRequiredService<JobScheduler>();
        time.Advance(TimeSpan.FromMinutes(2));
        await second.TickAsync(CancellationToken.None);
        Assert.Equal((JobRunStatus.Running, 1, "one"), Shape(await SlowRunAsync(two)));

        time.Advance(TimeSpan.FromSeconds(1));
        await second.TickAsync(CancellationToken.None);
        Assert.Equal((JobRunStatus.Running, 2, "two"), Shape(await SlowRunAsync(two)));

        probe.Release.TrySetResult();
        await second.WhenIdleAsync();
        await first.WhenIdleAsync();

        var stored = await SlowRunAsync(two);
        Assert.Equal((JobRunStatus.Succeeded, 2), (stored.Status, stored.Attempt));
        Assert.Equal(2, probe.Attempts[stored.Id]);
    }

    [Fact]
    public async Task An_attempt_interrupted_by_a_stop_gives_its_number_back_and_keeps_the_lock()
    {
        var database = Guid.NewGuid().ToString();
        await using var one = Instance(database, "one", new ManualClock(Start), new Probe());
        var run = NewRun(Every, Start) with { MaxAttempts = 1 };
        await Store(one).ClaimAsync(run, CancellationToken.None);
        Assert.True(await Store(one).StartAttemptAsync(run, "one", Start, null, CancellationToken.None));

        var running = run with { Status = JobRunStatus.Running, Attempt = 1 };
        Assert.True(await Store(one).FinishAttemptAsync(running, new JobAttemptOutcome(JobRunStatus.RetryWaiting, Start, Start, "stopped", GivesAttemptBack: true), CancellationToken.None));

        var stored = Assert.Single(await RunsAsync(one));
        Assert.Equal((JobRunStatus.RetryWaiting, 0), (stored.Status, stored.Attempt));
        Assert.Equal(JobClaimResult.AlreadyRunning, await Store(one).ClaimAsync(NewRun(Every, Start.AddMinutes(1)), CancellationToken.None));
        Assert.True(await Store(one).StartAttemptAsync(stored, "one", Start, null, CancellationToken.None));
    }

    [Fact]
    public async Task The_reads_of_the_api_never_return_a_run_of_another_tenant_or_of_the_host()
    {
        var database = Guid.NewGuid().ToString();
        await using var one = Instance(database, "one", new ManualClock(Start), new Probe());
        var tenantA = Guid.CreateVersion7();
        var tenantB = Guid.CreateVersion7();
        var runA = NewRun(Every, Start) with { TenantKey = tenantA };
        var runB = NewRun(Every, Start) with { TenantKey = tenantB };
        var runHost = NewRun(Every, Start);
        foreach (var run in new[] { runA, runB, runHost })
        {
            Assert.Equal(JobClaimResult.Claimed, await Store(one).ClaimAsync(run, CancellationToken.None));
        }

        var starter = Guid.CreateVersion7();
        var manual = NewRun(Slow, Start.AddSeconds(1)) with { Trigger = JobTrigger.Manual, StartedBy = new JobStartedBy(Eolent.Kernel.Events.ActorType.User, starter) };
        await using (var scope = one.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<Eolent.Jobs.Application.IJobRunWriter>().AddRun(manual, "key-1");
            await scope.ServiceProvider.GetRequiredService<EolentDbContext>().SaveChangesAsync();
        }

        await using var read = one.CreateAsyncScope();
        var reader = read.ServiceProvider.GetRequiredService<Eolent.Jobs.Application.IJobRunReader>();
        Assert.NotNull(await reader.GetAsync(tenantA, runA.Id, CancellationToken.None));
        Assert.Null(await reader.GetAsync(tenantA, runB.Id, CancellationToken.None));
        Assert.Null(await reader.GetAsync(tenantA, runHost.Id, CancellationToken.None));
        Assert.Null(await reader.GetAsync(JobTenantKey.Host, runA.Id, CancellationToken.None));
        Assert.Equal([runA.Id], (await RunsAsync(one, tenantA)).Select(static r => r.Id));
        Assert.Equal([runB.Id], (await RunsAsync(one, tenantB)).Select(static r => r.Id));
        Assert.Equal([runHost.Id, manual.Id], (await RunsAsync(one)).Select(static r => r.Id));
        Assert.Equal(manual.Id, (await reader.FindStartedAsync(JobTenantKey.Host, Slow, starter, "key-1", Start, CancellationToken.None))?.Id);
        Assert.Null(await reader.FindStartedAsync(tenantA, Slow, starter, "key-1", Start, CancellationToken.None));
        Assert.Null(await reader.FindStartedAsync(JobTenantKey.Host, Slow, Guid.CreateVersion7(), "key-1", Start, CancellationToken.None));
    }

    [Fact]
    public async Task A_takeover_loses_to_a_heartbeat_sent_after_it_read_the_run()
    {
        var database = Guid.NewGuid().ToString();
        await using var one = Instance(database, "one", new ManualClock(Start), new Probe());
        var run = NewRun(Every, Start);
        await Store(one).ClaimAsync(run, CancellationToken.None);
        Assert.True(await Store(one).StartAttemptAsync(run, "one", Start, null, CancellationToken.None));
        var read = Assert.Single(await Store(one).GetRunningAsync(CancellationToken.None));

        Assert.True(await Store(one).HeartbeatAsync(run.Id, 1, "one", Start.AddMinutes(11), CancellationToken.None));
        Assert.False(await Store(one).FinishAttemptAsync(read, new JobAttemptOutcome(JobRunStatus.RetryWaiting, Start.AddMinutes(11), Start.AddMinutes(12), "stopped", TakesOver: true), CancellationToken.None));

        var current = Assert.Single(await Store(one).GetRunningAsync(CancellationToken.None));
        Assert.Equal(("one", Start.AddMinutes(11)), (current.Owner, current.HeartbeatAt));
        Assert.True(await Store(one).FinishAttemptAsync(current, new JobAttemptOutcome(JobRunStatus.RetryWaiting, Start.AddMinutes(30), Start.AddMinutes(31), "stopped", TakesOver: true), CancellationToken.None));
    }

    [Fact]
    public async Task Paging_through_runs_that_share_a_scheduled_time_returns_each_once_in_both_directions()
    {
        var database = Guid.NewGuid().ToString();
        await using var one = Instance(database, "one", new ManualClock(Start), new Probe());
        var ids = new List<Guid>();
        for (var i = 0; i < 7; i++)
        {
            // Different jobs, so the unique key and the lock allow them all at the same instant; random ids, so the database's Guid order is what is tested.
            var run = NewRun("Probe.Paging.J" + i, Start) with { Id = Guid.NewGuid() };
            Assert.Equal(JobClaimResult.Claimed, await Store(one).ClaimAsync(run, CancellationToken.None));
            ids.Add(run.Id);
        }

        foreach (var ascending in new[] { true, false })
        {
            var seen = new List<Guid>();
            Eolent.Jobs.Application.JobRunPosition? after = null;
            while (true)
            {
                await using var scope = one.CreateAsyncScope();
                var page = await scope.ServiceProvider.GetRequiredService<Eolent.Jobs.Application.IJobRunReader>()
                    .ListAsync(JobTenantKey.Host, new Eolent.Jobs.Application.JobRunFilter(), 2, ascending, after, false, CancellationToken.None);
                seen.AddRange(page.Items.Select(static r => r.Id));
                if (!page.HasMore)
                {
                    break;
                }

                after = new Eolent.Jobs.Application.JobRunPosition(page.Items[^1].ScheduledAt, page.Items[^1].Id);
            }

            Assert.Equal(ids.Order(), seen.Order());
            Assert.Equal(seen.Count, seen.Distinct().Count());
        }
    }

    [Fact]
    public async Task The_schedule_state_is_created_once_and_its_cursor_only_moves_forward()
    {
        var database = Guid.NewGuid().ToString();
        await using var one = Instance(database, "one", new ManualClock(Start), new Probe());

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Store(one).EnsureScheduleAsync(Every, JobTenantKey.Host, Start, CancellationToken.None))));
        await Store(one).AdvanceCursorAsync(Every, JobTenantKey.Host, Start.AddMinutes(5), CancellationToken.None);
        await Store(one).AdvanceCursorAsync(Every, JobTenantKey.Host, Start.AddMinutes(3), CancellationToken.None);

        var state = Assert.Single(await Store(one).GetSchedulesAsync(Every, CancellationToken.None));
        Assert.Equal(Start.AddMinutes(5), state.Cursor);
    }

    [Fact]
    public async Task Entries_are_saved_with_the_change_and_two_instances_work_each_of_them_once_in_its_tenant()
    {
        var database = Guid.NewGuid().ToString();
        var time = new ManualClock(Start);
        var probe = new Probe();
        await using var one = Instance(database, "one", time, probe);
        await using var two = Instance(database, "two", time, probe);

        // Without a save there is no entry.
        await AddAsync(one, TenantA, save: false, "lost");

        // Two entries of one key at one instant are two.
        await AddAsync(one, TenantA, save: true, "a", "a", "a2", "a3", "a4");
        await AddAsync(one, TenantB, save: true, "b");
        var schedulers = new[] { one.GetRequiredService<JobScheduler>(), two.GetRequiredService<JobScheduler>() };
        for (var round = 0; round < 6; round++)
        {
            await TickAsync(schedulers);
        }

        var a = await RunsAsync(one, TenantA);
        var b = Assert.Single(await RunsAsync(one, TenantB));
        Assert.Equal(["a", "a", "a2", "a3", "a4"], a.Select(static r => r.Key).Order());
        Assert.All(a.Append(b), static r => Assert.Equal((JobRunStatus.Succeeded, 1, JobTrigger.Queue), (r.Status, r.Attempt, r.Trigger)));
        Assert.All(a.Append(b), r => Assert.Equal(1, probe.Attempts[r.Id]));
    }

    [Fact]
    public async Task The_due_entries_are_read_by_tenant_without_those_of_a_paused_job_and_apart_from_other_runs()
    {
        var database = Guid.NewGuid().ToString();
        await using var one = Instance(database, "one", new ManualClock(Start), new Probe());
        await AddAsync(one, TenantA, save: true, "a");
        await AddAsync(one, TenantB, save: true, "b");
        string[] jobs = [Send];

        Assert.Empty(await Store(one).GetDueAsync(Start, 10, jobs, CancellationToken.None));
        Assert.Equal(new[] { TenantA, TenantB }.Order(), (await Store(one).GetDueEntryTenantsAsync(Start, jobs, CancellationToken.None)).Order());
        Assert.Equal("a", Assert.Single(await Store(one).GetDueEntriesAsync(TenantA, Start, 10, jobs, CancellationToken.None)).Key);

        await using (var scope = one.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<Eolent.Jobs.Application.IJobRunWriter>().SetPausedAsync(Send, TenantA, true, Start, CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<EolentDbContext>().SaveChangesAsync();
        }

        Assert.Equal([TenantB], await Store(one).GetDueEntryTenantsAsync(Start, jobs, CancellationToken.None));
        Assert.Empty(await Store(one).GetDueEntriesAsync(TenantA, Start, 10, jobs, CancellationToken.None));
    }

    [Fact]
    public async Task A_failed_entry_goes_back_in_the_queue_once_however_many_ask_and_the_failed_ones_in_batches()
    {
        var database = Guid.NewGuid().ToString();
        await using var one = Instance(database, "one", new ManualClock(Start), new Probe());
        await AddAsync(one, TenantA, save: true, "a1", "a2", "a3");
        var entries = await RunsAsync(one, TenantA);
        foreach (var entry in entries)
        {
            Assert.True(await Store(one).StartAttemptAsync(entry, "one", Start, null, CancellationToken.None));
            Assert.True(await Store(one).FinishAttemptAsync(entry with { Status = JobRunStatus.Running, Attempt = 1 }, new JobAttemptOutcome(JobRunStatus.Failed, Start, Error: "x"), CancellationToken.None));
        }

        // Another tenant cannot run it again.
        Assert.False(await RequeueAsync(one, TenantB, entries[0].Id));

        await using (var first = one.CreateAsyncScope())
        await using (var second = one.CreateAsyncScope())
        {
            var units = new[] { first, second }.Select(static s => s.ServiceProvider).ToList();
            foreach (var services in units)
            {
                Assert.True(await services.GetRequiredService<Eolent.Jobs.Application.IJobRunWriter>().RequeueAsync(TenantA, entries[0].Id, Start, CancellationToken.None));
            }

            await units[0].GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            await Assert.ThrowsAsync<ConcurrencyConflictException>(() => units[1].GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));
        }

        Assert.False(await RequeueAsync(one, TenantA, entries[0].Id));
        var counts = new List<int>();
        while (counts.Count == 0 || counts[^1] > 0)
        {
            await using var scope = one.CreateAsyncScope();
            counts.Add(await scope.ServiceProvider.GetRequiredService<Eolent.Jobs.Application.IJobRunWriter>().RequeueFailedAsync(Send, TenantA, Start, Start, 1, CancellationToken.None));
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        Assert.Equal([1, 1, 0], counts);
        Assert.All(await RunsAsync(one, TenantA), static r => Assert.Equal((JobRunStatus.Queued, 0, (string?)null), (r.Status, r.Attempt, r.Error)));
    }

    private static async Task<bool> RequeueAsync(IServiceProvider instance, Guid tenant, Guid id)
    {
        await using var scope = instance.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<Eolent.Jobs.Application.IJobRunWriter>().RequeueAsync(tenant, id, Start, CancellationToken.None);
    }

    private static async Task AddAsync(IServiceProvider instance, Guid tenant, bool save, params string[] keys)
    {
        using (AmbientTenantContext.Use(tenant))
        {
            await using var scope = instance.CreateAsyncScope();
            var queue = scope.ServiceProvider.GetRequiredService<IJobEntries>();
            foreach (var key in keys)
            {
                queue.Add(Send, key);
            }

            if (save)
            {
                await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            }
        }
    }

    private static async Task<JobRun> SlowRunAsync(IServiceProvider instance) => Assert.Single(await RunsAsync(instance), static r => r.Job == Slow);

    private static (JobRunStatus, int, string?) Shape(JobRun run) => (run.Status, run.Attempt, run.Owner);

    private static async Task TickAsync(JobScheduler[] schedulers)
    {
        await Task.WhenAll(schedulers.Select(static s => s.TickAsync(CancellationToken.None)));
        await Task.WhenAll(schedulers.Select(static s => s.WhenIdleAsync()));
    }

    private static JobRun NewRun(string job, DateTimeOffset at) => new()
    {
        Id = Guid.CreateVersion7(),
        Job = job,
        TenantKey = JobTenantKey.Host,
        ScheduledAt = at,
        Trigger = JobTrigger.Schedule,
        Status = JobRunStatus.Queued,
        MaxAttempts = 3,
        NextAttemptAt = at,
    };

    private static IJobRunStore Store(IServiceProvider instance) => instance.CreateScope().ServiceProvider.GetRequiredService<IJobRunStore>();

    private static async Task<IReadOnlyList<JobRun>> RunsAsync(IServiceProvider instance, Guid? tenantKey = null)
    {
        await using var scope = instance.CreateAsyncScope();
        var reader = scope.ServiceProvider.GetRequiredService<Eolent.Jobs.Application.IJobRunReader>();
        var page = await reader.ListAsync(tenantKey ?? JobTenantKey.Host, new Eolent.Jobs.Application.JobRunFilter(), 200, ascending: true, null, false, CancellationToken.None);
        return page.Items;
    }

    private ServiceProvider Instance(string database, string name, TimeProvider time, Probe probe)
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton(time);
        services.AddSingleton(probe);
        services.AddSingleton<IActiveTenantList>(new Tenants());
        services.AddEolent(b => b.AddModule(new JobsModule()).AddModule(new ProbeModule()));
        services.AddEolentTenancy();
        services.AddEolentData<JobsContractContext>((_, o) => UseProvider(o, database));
        services.AddEolentJobs(o =>
        {
            o.InstanceName = name;
            o.MaxConcurrentRuns = 8;
        });
        return services.BuildServiceProvider();
    }

    private sealed class JobsContractContext(DbContextOptions<JobsContractContext> options, ITenantContext tenant, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, null, models);

    private sealed class Tenants : IActiveTenantList
    {
        public Task<IReadOnlyList<Guid>> ListActiveAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>([TenantA, TenantB]);
    }

    private sealed class Probe
    {
        public ConcurrentDictionary<Guid, int> Attempts { get; } = new();

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class EveryJob(Probe probe) : IJob
    {
        public Task RunAsync(JobContext context, CancellationToken cancellationToken)
        {
            probe.Attempts.AddOrUpdate(context.RunId, 1, static (_, n) => n + 1);
            return Task.CompletedTask;
        }
    }

    private sealed class SlowJob(Probe probe) : IJob
    {
        public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
        {
            probe.Attempts.AddOrUpdate(context.RunId, 1, static (_, n) => n + 1);
            probe.Started.TrySetResult();

            // Like a job that does not observe its cancellation: the stopped instance's attempt goes on until released, and its end must not be recorded.
            await probe.Release.Task.ConfigureAwait(false);
        }
    }

    private sealed class ProbeModule : EolentModule
    {
        public override ModuleManifest LoadManifest(ManifestOptions options) => ManifestLoader.Load(
            """
            {
              "manifestVersion": "0.2",
              "name": "probe",
              "version": "0.1.0",
              "permissions": [ { "name": "Probe.Send", "scope": "tenant" } ],
              "jobs": [
                { "name": "Probe.Jobs.Every", "tenancy": "host", "schedule": { "cron": "* * * * *" } },
                { "name": "Probe.Jobs.Slow", "tenancy": "host", "timeout": "PT2M", "retry": { "backoff": "PT0S" } },
                { "name": "Probe.Jobs.Send", "tenancy": "perTenant", "queue": true, "runPermission": "Probe.Send" }
              ]
            }
            """,
            "probe",
            options);

        public override void ConfigureServices(IServiceCollection services)
        {
            services.AddEolentJob<EveryJob>(Every);
            services.AddEolentJob<SlowJob>(Slow);
            services.AddEolentJob<EveryJob>(Send);
        }
    }
}
