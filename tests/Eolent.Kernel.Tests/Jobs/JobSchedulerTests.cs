using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Events;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Eolent.Shared.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Kernel.Tests.Jobs;

// The scheduler of spec/jobs.md with the store contract in memory and a clock the test moves. The claim across real databases is tested by the jobs module's data contracts.
public sealed class JobSchedulerTests
{
    private static readonly Guid TenantA = Guid.Parse("6b1f0f7e-0000-4000-8000-00000000000a");
    private static readonly Guid TenantB = Guid.Parse("c2d4e6f8-0000-4000-8000-00000000000b");

    [Fact]
    public async Task A_job_counts_its_occurrences_from_the_moment_it_is_known_and_runs_each_once()
    {
        await using var harness = new Harness("""{ "name": "Sched.Host.Every", "tenancy": "host", "schedule": { "cron": "* * * * *" } }""");
        var scheduler = harness.Scheduler("one");

        await Harness.TickAsync(scheduler);
        Assert.Empty(harness.Store.Runs);
        Assert.Equal(harness.Time.GetUtcNow(), harness.Store.Schedule("Sched.Host.Every", JobTenantKey.Host)!.KnownSince);

        harness.Time.Advance(TimeSpan.FromMinutes(1));
        await Harness.TickAsync(scheduler);
        await Harness.TickAsync(scheduler);

        var run = Assert.Single(harness.Store.Runs);
        Assert.Equal(JobRunStatus.Succeeded, run.Status);
        Assert.Equal(At("2026-12-07T10:01:00Z"), run.ScheduledAt);
        Assert.Equal(JobTenantKey.Host, run.TenantKey);
        Assert.Equal(1, run.Attempt);
        Assert.Equal(JobTrigger.Schedule, run.Trigger);
        Assert.Matches("^00-[0-9a-f]{32}-[0-9a-f]{16}-[0-9a-f]{2}$", run.Traceparent);
        Assert.Single(harness.Journal.Calls);
    }

    [Fact]
    public async Task Two_instances_run_each_occurrence_once()
    {
        await using var harness = new Harness("""{ "name": "Sched.Host.Every", "tenancy": "host", "schedule": { "cron": "* * * * *" } }""");
        var one = harness.Scheduler("one");
        var two = harness.Scheduler("two");
        await Harness.TickAsync(one);

        for (var minute = 0; minute < 5; minute++)
        {
            harness.Time.Advance(TimeSpan.FromMinutes(1));
            await Task.WhenAll(Harness.TickAsync(one), Harness.TickAsync(two));
        }

        Assert.Equal(5, harness.Store.Runs.Count);
        Assert.All(harness.Store.Runs, static r => Assert.Equal(JobRunStatus.Succeeded, r.Status));
        Assert.Equal(5, harness.Journal.Calls.Count);
        Assert.Equal(5, harness.Journal.Calls.Select(static c => c.RunId).Distinct().Count());
    }

    [Fact]
    public async Task A_missed_occurrence_runs_once_with_run_once()
    {
        await using var harness = new Harness("""{ "name": "Sched.Host.Daily", "tenancy": "host", "schedule": { "cron": "0 9 * * *" } }""");
        var scheduler = harness.Scheduler("one");
        await Harness.TickAsync(scheduler);

        harness.Time.Advance(TimeSpan.FromDays(3));
        await Harness.TickAsync(scheduler);
        await Harness.TickAsync(scheduler);

        var run = Assert.Single(harness.Store.Runs);
        Assert.Equal(At("2026-12-10T09:00:00Z"), run.ScheduledAt);
    }

    [Fact]
    public async Task A_missed_occurrence_does_not_run_with_skip_and_the_next_one_does()
    {
        await using var harness = new Harness("""{ "name": "Sched.Host.Daily", "tenancy": "host", "schedule": { "cron": "0 9 * * *" }, "missedRuns": "skip" }""");
        var scheduler = harness.Scheduler("one");
        await Harness.TickAsync(scheduler);

        harness.Time.Advance(TimeSpan.FromDays(3));
        await Harness.TickAsync(scheduler);
        Assert.Empty(harness.Store.Runs);

        harness.Time.Advance(TimeSpan.FromHours(23));
        await Harness.TickAsync(scheduler);
        Assert.Equal(At("2026-12-11T09:00:00Z"), Assert.Single(harness.Store.Runs).ScheduledAt);
    }

    [Fact]
    public async Task An_occurrence_claimed_on_time_runs_with_skip()
    {
        await using var harness = new Harness("""{ "name": "Sched.Host.Every", "tenancy": "host", "schedule": { "cron": "* * * * *" }, "missedRuns": "skip" }""");
        var scheduler = harness.Scheduler("one");
        await Harness.TickAsync(scheduler);

        harness.Time.Advance(TimeSpan.FromSeconds(75));
        await Harness.TickAsync(scheduler);

        Assert.Single(harness.Store.Runs);
    }

    [Fact]
    public async Task A_paused_schedule_starts_no_run()
    {
        await using var harness = new Harness("""{ "name": "Sched.Host.Every", "tenancy": "host", "schedule": { "cron": "* * * * *" } }""");
        var scheduler = harness.Scheduler("one");
        harness.Store.SetSchedule(new JobScheduleState("Sched.Host.Every", JobTenantKey.Host, harness.Time.GetUtcNow(), null, Paused: true));

        harness.Time.Advance(TimeSpan.FromMinutes(5));
        await Harness.TickAsync(scheduler);

        Assert.Empty(harness.Store.Runs);
    }

    [Fact]
    public async Task An_occurrence_that_falls_while_a_run_is_in_progress_is_skipped()
    {
        await using var harness = new Harness("""{ "name": "Sched.Host.Slow", "tenancy": "host", "schedule": { "cron": "* * * * *" } }""");
        var scheduler = harness.Scheduler("one");
        await Harness.TickAsync(scheduler);

        harness.Time.Advance(TimeSpan.FromMinutes(1));
        await scheduler.TickAsync(CancellationToken.None);
        await harness.Journal.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        harness.Time.Advance(TimeSpan.FromMinutes(1));
        await scheduler.TickAsync(CancellationToken.None);
        harness.Journal.Release.SetResult();
        await scheduler.WhenIdleAsync();

        Assert.Equal([JobRunStatus.Succeeded, JobRunStatus.Skipped], harness.Store.Runs.Select(static r => r.Status));
        harness.Time.Advance(TimeSpan.FromMinutes(1));
        await Harness.TickAsync(scheduler);
        Assert.Equal(JobRunStatus.Succeeded, harness.Store.Runs[^1].Status);
    }

    [Fact]
    public async Task A_per_tenant_job_runs_once_per_active_tenant_in_its_context_with_the_system_actor()
    {
        await using var harness = new Harness(
            """{ "name": "Sched.Tenant.Every", "tenancy": "perTenant", "schedule": { "cron": "* * * * *" } }""",
            services => services.AddSingleton<IActiveTenantList>(new StubTenants(TenantA, TenantB)));
        var scheduler = harness.Scheduler("one");
        await Harness.TickAsync(scheduler);

        harness.Time.Advance(TimeSpan.FromMinutes(1));
        await Harness.TickAsync(scheduler);

        Assert.Equal(new[] { TenantA, TenantB }.Order(), harness.Store.Runs.Select(static r => r.TenantKey).Order());
        Assert.All(harness.Journal.Calls, static call =>
        {
            Assert.Equal(call.Context.TenantId, call.AmbientTenant);
            Assert.Equal(ActorType.System, call.Actor.ActorType);
            Assert.Equal(call.Context.TenantId, call.Actor.TenantId);
            Assert.Equal("Sched.Tenant.Every", call.Actor.ActorExtensions!["x-component"]);
            Assert.Equal(call.RunId.ToString(), call.Actor.ActorExtensions["x-jobRun"]);
        });
    }

    [Fact]
    public async Task A_tenant_that_is_not_active_gets_no_scheduled_run_and_a_new_one_starts_at_the_next_occurrence()
    {
        var tenants = new MutableTenants(TenantA);
        await using var harness = new Harness(
            """{ "name": "Sched.Tenant.Every", "tenancy": "perTenant", "schedule": { "cron": "* * * * *" } }""",
            services => services.AddSingleton<IActiveTenantList>(tenants));
        var scheduler = harness.Scheduler("one");
        await Harness.TickAsync(scheduler);
        harness.Time.Advance(TimeSpan.FromMinutes(1));
        await Harness.TickAsync(scheduler);

        tenants.Ids = [TenantB];
        harness.Time.Advance(TimeSpan.FromMinutes(1));
        await Harness.TickAsync(scheduler);
        Assert.DoesNotContain(harness.Store.Runs, r => r.TenantKey == TenantB);
        Assert.Single(harness.Store.Runs);

        harness.Time.Advance(TimeSpan.FromMinutes(1));
        await Harness.TickAsync(scheduler);
        Assert.Single(harness.Store.Runs, r => r.TenantKey == TenantB);
        Assert.Single(harness.Store.Runs, r => r.TenantKey == TenantA);
    }

    [Fact]
    public async Task A_failing_job_is_retried_with_backoff_and_fails_after_its_last_attempt()
    {
        await using var harness = new Harness("""{ "name": "Sched.Host.Fail", "tenancy": "host", "retry": { "maxAttempts": 3, "backoff": "PT1M" } }""");
        var scheduler = harness.Scheduler("one");
        var id = harness.Queue("Sched.Host.Fail");

        await Harness.TickAsync(scheduler);
        var first = harness.Store.Run(id);
        Assert.Equal(JobRunStatus.RetryWaiting, first.Status);
        Assert.Equal(1, first.Attempt);
        Assert.Equal(harness.Time.GetUtcNow() + TimeSpan.FromMinutes(1), first.NextAttemptAt);
        Assert.Equal("InvalidOperationException: The job failed on purpose.", first.Error);

        harness.Time.Advance(TimeSpan.FromSeconds(59));
        await Harness.TickAsync(scheduler);
        Assert.Equal(1, harness.Store.Run(id).Attempt);

        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await Harness.TickAsync(scheduler);
        Assert.Equal(2, harness.Store.Run(id).Attempt);
        Assert.Equal(harness.Time.GetUtcNow() + TimeSpan.FromMinutes(2), harness.Store.Run(id).NextAttemptAt);

        harness.Time.Advance(TimeSpan.FromMinutes(2));
        await Harness.TickAsync(scheduler);
        var last = harness.Store.Run(id);
        Assert.Equal(JobRunStatus.Failed, last.Status);
        Assert.Equal(3, last.Attempt);
        Assert.NotNull(last.FinishedAt);
        Assert.Single(harness.Store.Failed);
    }

    [Fact]
    public async Task An_attempt_whose_instance_stopped_is_taken_over_after_the_timeout_and_run_again()
    {
        await using var harness = new Harness("""{ "name": "Sched.Host.Every", "tenancy": "host", "timeout": "PT5M" }""");
        var scheduler = harness.Scheduler("two");
        var id = Guid.CreateVersion7();
        harness.Store.Put(
            new JobRun
            {
                Id = id,
                Job = "Sched.Host.Every",
                TenantKey = JobTenantKey.Host,
                ScheduledAt = harness.Time.GetUtcNow(),
                Trigger = JobTrigger.Schedule,
                Status = JobRunStatus.Running,
                Attempt = 1,
                MaxAttempts = 3,
                HeartbeatAt = harness.Time.GetUtcNow(),
                Owner = "one",
            },
            locked: true);

        harness.Time.Advance(TimeSpan.FromMinutes(5));
        await Harness.TickAsync(scheduler);
        Assert.Equal(JobRunStatus.Running, harness.Store.Run(id).Status);

        // The stalled attempt counts as failed and the run waits for the job's backoff (PT1M by default), like any retry.
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await Harness.TickAsync(scheduler);
        var waiting = harness.Store.Run(id);
        Assert.Equal((JobRunStatus.RetryWaiting, 1), (waiting.Status, waiting.Attempt));
        Assert.Equal(harness.Time.GetUtcNow() + TimeSpan.FromMinutes(1), waiting.NextAttemptAt);
        Assert.Equal("The instance running the attempt stopped.", waiting.Error);

        harness.Time.Advance(TimeSpan.FromMinutes(1));
        await Harness.TickAsync(scheduler);
        var run = harness.Store.Run(id);
        Assert.Equal(JobRunStatus.Succeeded, run.Status);
        Assert.Equal(2, run.Attempt);
        Assert.Equal(2, Assert.Single(harness.Journal.Calls).Context.Attempt);
    }

    [Fact]
    public async Task An_attempt_interrupted_by_a_stop_gives_its_attempt_back_and_runs_again()
    {
        await using var harness = new Harness("""{ "name": "Sched.Host.Hang", "tenancy": "host", "timeout": "PT10M", "retry": { "maxAttempts": 1 } }""");
        var scheduler = harness.Scheduler("one");
        var id = harness.Queue("Sched.Host.Hang");
        await scheduler.TickAsync(CancellationToken.None);
        await harness.Journal.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The application stops (a deployment) while the attempt runs.
        await scheduler.DisposeAsync();

        var stopped = harness.Store.Run(id);
        Assert.Equal((JobRunStatus.RetryWaiting, 0), (stopped.Status, stopped.Attempt));
        Assert.Equal(harness.Time.GetUtcNow(), stopped.NextAttemptAt);

        // Another instance (or this one after its restart) runs it again as attempt 1 of 1.
        var other = harness.Scheduler("two");
        await other.TickAsync(CancellationToken.None);
        Assert.Equal((JobRunStatus.Running, 1), (harness.Store.Run(id).Status, harness.Store.Run(id).Attempt));
    }

    [Fact]
    public async Task The_owner_of_an_attempt_that_was_taken_over_does_not_record_its_end()
    {
        await using var harness = new Harness("""{ "name": "Sched.Host.Slow", "tenancy": "host", "timeout": "PT3M", "retry": { "backoff": "PT0S" } }""");
        var one = harness.Scheduler("one");
        var two = harness.Scheduler("two");
        var id = harness.Queue("Sched.Host.Slow");
        await one.TickAsync(CancellationToken.None);
        await harness.Journal.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The owner's heartbeats cannot reach the store (a network split): the other instance takes over once the last heartbeat is older than the timeout.
        harness.Store.Put(harness.Store.Run(id) with { HeartbeatAt = harness.Time.GetUtcNow() - TimeSpan.FromMinutes(4) }, locked: false);
        await two.TickAsync(CancellationToken.None);
        Assert.Equal(JobRunStatus.Running, harness.Store.Run(id).Status);
        Assert.Equal("two", harness.Store.Run(id).Owner);

        harness.Time.Advance(TimeSpan.FromMinutes(1));
        harness.Journal.Release.TrySetResult();
        await one.WhenIdleAsync();
        await two.WhenIdleAsync();

        var run = harness.Store.Run(id);
        Assert.Equal(JobRunStatus.Succeeded, run.Status);
        Assert.Equal(2, run.Attempt);
    }

    [Fact]
    public async Task Due_runs_of_a_job_no_module_declares_do_not_take_the_places_of_other_runs()
    {
        await using var harness = new Harness("""{ "name": "Sched.Host.Every", "tenancy": "host" }""");
        var scheduler = harness.Scheduler("one");
        for (var i = 0; i < 10; i++)
        {
            harness.Store.Put(
                new JobRun
                {
                    Id = Guid.CreateVersion7(),
                    Job = "Removed.Module.Job",
                    TenantKey = Guid.CreateVersion7(),
                    ScheduledAt = harness.Time.GetUtcNow().AddMinutes(-10),
                    Trigger = JobTrigger.Manual,
                    Status = JobRunStatus.Queued,
                    MaxAttempts = 1,
                    NextAttemptAt = harness.Time.GetUtcNow().AddMinutes(-10),
                },
                locked: false);
        }

        var id = harness.Queue("Sched.Host.Every");
        await Harness.TickAsync(scheduler);

        Assert.Equal(JobRunStatus.Succeeded, harness.Store.Run(id).Status);
    }

    [Fact]
    public async Task A_stop_waits_only_as_long_as_the_host_allows_for_an_attempt_that_ignores_its_cancellation()
    {
        await using var harness = new Harness("""{ "name": "Sched.Host.Slow", "tenancy": "host" }""");
        var scheduler = harness.Scheduler("one");
        var id = harness.Queue("Sched.Host.Slow");
        await scheduler.TickAsync(CancellationToken.None);
        await harness.Journal.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using var shutdown = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await scheduler.StopAsync(shutdown.Token).WaitAsync(TimeSpan.FromSeconds(10));

        // Left running for a takeover after its timeout.
        Assert.Equal(JobRunStatus.Running, harness.Store.Run(id).Status);
    }

    [Fact]
    public async Task A_takeover_loses_to_a_heartbeat_sent_after_it_read_the_run()
    {
        var store = new InMemoryJobRunStore();
        var start = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var run = new JobRun
        {
            Id = Guid.CreateVersion7(),
            Job = "Sched.Host.Every",
            TenantKey = JobTenantKey.Host,
            ScheduledAt = start,
            Trigger = JobTrigger.Schedule,
            Status = JobRunStatus.Running,
            Attempt = 1,
            MaxAttempts = 3,
            HeartbeatAt = start,
            Owner = "one",
        };
        store.Put(run, locked: true);

        // The owner is alive after all: its heartbeat lands between the takeover's read and its write.
        Assert.True(await store.HeartbeatAsync(run.Id, 1, "one", start.AddMinutes(11), CancellationToken.None));
        Assert.False(await store.FinishAttemptAsync(run, new JobAttemptOutcome(JobRunStatus.RetryWaiting, start.AddMinutes(11), start.AddMinutes(12), "stopped", TakesOver: true), CancellationToken.None));
        Assert.Equal(JobRunStatus.Running, store.Run(run.Id).Status);
    }

    [Fact]
    public async Task An_attempt_that_exceeds_its_timeout_is_cancelled_and_counts_as_failed()
    {
        await using var harness = new Harness("""{ "name": "Sched.Host.Hang", "tenancy": "host", "timeout": "PT1M", "retry": { "maxAttempts": 1 } }""");
        var scheduler = harness.Scheduler("one");
        var id = harness.Queue("Sched.Host.Hang");
        await scheduler.TickAsync(CancellationToken.None);
        await harness.Journal.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        harness.Time.Advance(TimeSpan.FromMinutes(1));
        await scheduler.WhenIdleAsync();

        var run = harness.Store.Run(id);
        Assert.Equal(JobRunStatus.Failed, run.Status);
        Assert.Equal("The attempt exceeded its timeout of PT1M.", run.Error);
    }

    [Fact]
    public async Task A_day_that_is_not_a_working_day_has_no_run_and_a_tenant_override_changes_that_only_for_its_tenant()
    {
        var overrides = new StubOverrides();
        overrides.Days[(TenantA, new DateOnly(2026, 12, 24))] = true;
        await using var harness = new Harness(
            """{ "name": "Sched.Tenant.Working", "tenancy": "perTenant", "schedule": { "cron": "0 9 * * *", "timeZone": "Europe/Prague", "calendar": "workingDays:CZ" } }""",
            services => services.AddSingleton<IActiveTenantList>(new StubTenants(TenantA, TenantB)).AddSingleton<IHolidayOverrides>(overrides),
            start: At("2026-12-23T12:00:00Z"));
        var scheduler = harness.Scheduler("one");
        await Harness.TickAsync(scheduler);

        harness.Time.Advance(TimeSpan.FromDays(1));
        await Harness.TickAsync(scheduler);

        var run = Assert.Single(harness.Store.Runs);
        Assert.Equal(TenantA, run.TenantKey);
        Assert.Equal(At("2026-12-24T08:00:00Z"), run.ScheduledAt);
        Assert.Equal(At("2026-12-24T08:00:00Z"), harness.Store.Schedule("Sched.Tenant.Working", TenantB)!.Cursor);
    }

    [Fact]
    public void The_catalog_refuses_a_job_without_a_class_and_a_calendar_no_code_registers()
    {
        var manifest = Harness.Manifest(
            """{ "name": "Sched.Host.Every", "tenancy": "host" }""",
            """{ "name": "Sched.Host.Daily", "tenancy": "host", "schedule": { "cron": "0 9 * * *", "calendar": "company" } }""");

        var exception = Assert.Throws<ManifestException>(() => new JobCatalog(
            new StubCatalog(manifest),
            [new JobRegistration("Sched.Host.Daily", typeof(CountJob)), new JobRegistration("Sched.Other", typeof(CountJob))],
            [new CalendarRegistration("workingDays:DE", WorkingDayCalendars.BuiltIn("workingDays")!)]));

        Assert.Contains("job \"Sched.Host.Every\" of module \"sched\" has no class; register one with services.AddEolentJob<TJob>(\"Sched.Host.Every\")", exception.Problems);
        Assert.Contains(exception.Problems, p => p.StartsWith("job class Eolent.Kernel.Tests.Jobs.CountJob is registered as \"Sched.Other\"", StringComparison.Ordinal));
        Assert.Contains(exception.Problems, p => p.StartsWith("job \"Sched.Host.Daily\" names calendar \"company\", which no code registers", StringComparison.Ordinal));
        Assert.Contains(exception.Problems, p => p.StartsWith("calendar \"workingDays:DE\" cannot be registered", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_registered_calendar_is_used()
    {
        await using var harness = new Harness(
            """{ "name": "Sched.Host.Daily", "tenancy": "host", "schedule": { "cron": "0 9 * * *", "calendar": "company" } }""",
            services => services.AddEolentCalendar("company", new NoDays()));
        var scheduler = harness.Scheduler("one");
        await Harness.TickAsync(scheduler);

        harness.Time.Advance(TimeSpan.FromDays(3));
        await Harness.TickAsync(scheduler);

        Assert.Empty(harness.Store.Runs);
    }

    [Fact]
    public async Task A_per_tenant_job_needs_the_active_tenants_or_a_single_deployment()
    {
        await using var harness = new Harness("""{ "name": "Sched.Tenant.Every", "tenancy": "perTenant", "schedule": { "cron": "* * * * *" } }""");
        var provider = harness.Provider("one");

        var exception = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<JobScheduler>().CheckHost(provider));

        Assert.Contains("perTenant jobs need the active tenants", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_scoped_tenant_list_satisfies_the_check_from_the_root_provider()
    {
        await using var harness = new Harness(
            """{ "name": "Sched.Tenant.Every", "tenancy": "perTenant", "schedule": { "cron": "* * * * *" } }""",
            services => services.AddScoped<IActiveTenantList>(static _ => new StubTenants(TenantA)));
        var provider = harness.Provider("one", validateScopes: true);

        provider.GetRequiredService<JobScheduler>().CheckHost(provider);
    }

    [Fact]
    public async Task A_bound_tenant_job_runs_in_the_built_in_tenant_of_a_single_deployment()
    {
        await using var harness = new Harness(
            """{ "name": "Sched.Tenant.Every", "tenancy": "boundTenant", "schedule": { "cron": "* * * * *" } }""",
            Single(TenantA));
        var scheduler = harness.Scheduler("one");
        await Harness.TickAsync(scheduler);

        harness.Time.Advance(TimeSpan.FromMinutes(1));
        await Harness.TickAsync(scheduler);

        Assert.Equal(TenantA, Assert.Single(harness.Store.Runs).TenantKey);
        Assert.Equal(TenantA, Assert.Single(harness.Journal.Calls).AmbientTenant);
    }

    [Fact]
    public async Task A_per_tenant_job_runs_once_in_the_built_in_tenant_of_a_single_deployment()
    {
        // The tenants module may be installed; a single deployment still has one tenant (spec/jobs.md section 4).
        await using var harness = new Harness(
            """{ "name": "Sched.Tenant.Every", "tenancy": "perTenant", "schedule": { "cron": "* * * * *" } }""",
            services =>
            {
                Single(TenantA)(services);
                services.AddSingleton<IActiveTenantList>(new StubTenants(TenantA, TenantB));
            });
        var provider = harness.Provider("check", validateScopes: true);
        provider.GetRequiredService<JobScheduler>().CheckHost(provider);
        var scheduler = harness.Scheduler("one");
        await Harness.TickAsync(scheduler);

        harness.Time.Advance(TimeSpan.FromMinutes(1));
        await Harness.TickAsync(scheduler);

        Assert.Equal(TenantA, Assert.Single(harness.Store.Runs).TenantKey);
    }

    private const string Send = """{ "name": "Sched.Tenant.Send", "tenancy": "perTenant", "queue": true, "runPermission": "Sched.Run" }""";

    [Fact]
    public async Task Entries_of_a_queued_job_run_each_once_in_their_tenant_with_their_key_and_no_lock_between_them()
    {
        await using var harness = new Harness(Send, services => services.AddSingleton<IActiveTenantList>(new StubTenants(TenantA, TenantB)));
        var one = harness.Scheduler("one");
        var two = harness.Scheduler("two");
        var ids = new[] { harness.Entry("Sched.Tenant.Send", TenantA, "a1"), harness.Entry("Sched.Tenant.Send", TenantA, "a1"), harness.Entry("Sched.Tenant.Send", TenantB, "b1") };

        await Task.WhenAll(one.TickAsync(CancellationToken.None), two.TickAsync(CancellationToken.None));
        await one.WhenIdleAsync();
        await two.WhenIdleAsync();

        Assert.All(ids, id => Assert.Equal((JobRunStatus.Succeeded, 1), (harness.Store.Run(id).Status, harness.Store.Run(id).Attempt)));
        Assert.Equal(ids.Order(), harness.Journal.Calls.Select(static c => c.RunId).Order());
    }

    [Fact]
    public async Task The_tenants_take_turns_and_waiting_entries_leave_the_share_of_other_runs_alone()
    {
        await using var harness = new Harness(Send, services => services.AddSingleton<IActiveTenantList>(new StubTenants(TenantA, TenantB))) { Entries = 1 };
        var scheduler = harness.Scheduler("one");
        var a = Enumerable.Range(0, 5).Select(i => harness.Entry("Sched.Tenant.Send", TenantA, "a" + i)).ToList();
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        var b = harness.Entry("Sched.Tenant.Send", TenantB, "b");

        await Harness.TickAsync(scheduler);
        await Harness.TickAsync(scheduler);

        Assert.Equal(JobRunStatus.Succeeded, harness.Store.Run(b).Status);
        Assert.Equal(1, a.Count(id => harness.Store.Run(id).Status == JobRunStatus.Succeeded));
    }

    [Fact]
    public async Task Entries_wait_while_their_job_is_paused_or_their_tenant_is_not_active()
    {
        await using var harness = new Harness(Send, services => services.AddSingleton<IActiveTenantList>(new StubTenants(TenantA)));
        var scheduler = harness.Scheduler("one");
        harness.Store.SetSchedule(new JobScheduleState("Sched.Tenant.Send", TenantA, harness.Time.GetUtcNow(), null, true));
        var paused = harness.Entry("Sched.Tenant.Send", TenantA, "a");
        var suspended = harness.Entry("Sched.Tenant.Send", TenantB, "b");

        await Harness.TickAsync(scheduler);
        Assert.All([paused, suspended], id => Assert.Equal(JobRunStatus.Queued, harness.Store.Run(id).Status));

        harness.Store.SetSchedule(new JobScheduleState("Sched.Tenant.Send", TenantA, harness.Time.GetUtcNow(), null, false));
        await Harness.TickAsync(scheduler);
        Assert.Equal(JobRunStatus.Succeeded, harness.Store.Run(paused).Status);
        Assert.Equal(JobRunStatus.Queued, harness.Store.Run(suspended).Status);
    }

    [Fact]
    public async Task An_entry_fails_after_its_last_attempt_and_the_others_go_on()
    {
        await using var harness = new Harness(
            """{ "name": "Sched.Tenant.Refused", "tenancy": "perTenant", "queue": true, "retry": { "maxAttempts": 2, "backoff": "PT1S" }, "runPermission": "Sched.Run" }""",
            services => services.AddSingleton<IActiveTenantList>(new StubTenants(TenantA)));
        var scheduler = harness.Scheduler("one");
        var id = harness.Entry("Sched.Tenant.Refused", TenantA, "a");

        await Harness.TickAsync(scheduler);
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await Harness.TickAsync(scheduler);

        Assert.Equal((JobRunStatus.Failed, 2), (harness.Store.Run(id).Status, harness.Store.Run(id).Attempt));
        Assert.Equal("a", Assert.Single(harness.Store.Failed).Key);
    }

    private static Action<IServiceCollection> Single(Guid builtIn) => services =>
    {
        var options = new TenancyOptions { Mode = TenancyMode.SingleTenant, BuiltInTenantId = builtIn };
        services.AddSingleton(options);
        services.AddSingleton<ITenancyMode>(options);
    };

    [Fact]
    public void The_error_summary_is_one_line_and_cut()
    {
        var summary = JobScheduler.Summary(new InvalidOperationException("first line\nsecond line " + new string('x', 2000)));

        Assert.StartsWith("InvalidOperationException: first line second line", summary, StringComparison.Ordinal);
        Assert.Equal(1000, summary.Length);
        Assert.DoesNotContain('\n', summary);
    }

    private static DateTimeOffset At(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private sealed class MutableTenants(params Guid[] ids) : IActiveTenantList
    {
        public Guid[] Ids { get; set; } = ids;

        public Task<IReadOnlyList<Guid>> ListActiveAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>(Ids);
    }

    private sealed class NoDays : IWorkingDayCalendar
    {
        public bool IsWorkingDay(DateOnly day) => false;
    }
}

internal sealed record JobCall(JobContext Context, Guid RunId, Guid? AmbientTenant, EventContext Actor);

internal sealed class Journal
{
    public ConcurrentQueue<JobCall> Queue { get; } = new();

    public IReadOnlyList<JobCall> Calls => [.. Queue];

    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Record(JobContext context) => Queue.Enqueue(new JobCall(context, context.RunId, new AmbientTenantContext().CurrentTenantId, new AmbientEventContext().Current));
}

internal sealed class CountJob(Journal journal) : IJob
{
    public Task RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        journal.Record(context);
        return Task.CompletedTask;
    }
}

internal sealed class FailJob(Journal journal) : IJob
{
    public Task RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        journal.Record(context);
        throw new InvalidOperationException("The job failed on purpose.");
    }
}

internal sealed class SlowJob(Journal journal) : IJob
{
    public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        journal.Record(context);
        journal.Started.TrySetResult();
        await journal.Release.Task.ConfigureAwait(false);
    }
}

internal sealed class HangJob(Journal journal) : IJob
{
    public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        journal.Record(context);
        journal.Started.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
    }
}

internal sealed class Harness : IAsyncDisposable
{
    private static readonly Dictionary<string, Type> Types = new()
    {
        ["Every"] = typeof(CountJob),
        ["Daily"] = typeof(CountJob),
        ["Working"] = typeof(CountJob),
        ["Fail"] = typeof(FailJob),
        ["Slow"] = typeof(SlowJob),
        ["Hang"] = typeof(HangJob),
        ["Send"] = typeof(CountJob),
        ["Refused"] = typeof(FailJob),
    };

    private readonly ModuleManifest _manifest;
    private readonly Action<IServiceCollection>? _configure;
    private readonly List<ServiceProvider> _providers = [];
    private readonly List<JobScheduler> _schedulers = [];

    public Harness(string job, Action<IServiceCollection>? configure = null, DateTimeOffset? start = null)
    {
        _manifest = Manifest(job);
        _configure = configure;
        Time = new ManualClock(start ?? new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
    }

    public ManualClock Time { get; }

    public int Entries { get; init; } = 4;

    public InMemoryJobRunStore Store { get; } = new();

    public Journal Journal { get; } = new();

    public static ModuleManifest Manifest(params string[] jobs)
    {
        var json = new JsonObject
        {
            ["manifestVersion"] = "0.2",
            ["name"] = "sched",
            ["version"] = "0.1.0",
            ["jobs"] = new JsonArray([.. jobs.Select(static j => JsonNode.Parse(j))]),
        };
        if (jobs.Any(static j => j.Contains("Sched.Run", StringComparison.Ordinal)))
        {
            json["permissions"] = new JsonArray(new JsonObject { ["name"] = "Sched.Run", ["scope"] = "tenant" });
        }

        return ManifestLoader.Load(json.ToJsonString(), "sched");
    }

    public ServiceProvider Provider(string instance, bool validateScopes = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IModuleCatalog>(new StubCatalog(_manifest));
        services.AddSingleton<TimeProvider>(Time);
        services.AddSingleton<IIdGenerator>(new GuidV7IdGenerator(Time));
        services.AddSingleton<IJobRunStore>(Store);
        services.AddSingleton(Journal);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        foreach (var job in _manifest.Jobs)
        {
            var type = Types[job.Name.Split('.')[^1]];
            typeof(JobsServiceCollectionExtensions).GetMethod(nameof(JobsServiceCollectionExtensions.AddEolentJob))!.MakeGenericMethod(type).Invoke(null, [services, job.Name]);
        }

        _configure?.Invoke(services);
        services.AddEolentJobs(o =>
        {
            o.InstanceName = instance;
            o.MaxConcurrentEntries = Entries;
        });
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validateScopes });
        _providers.Add(provider);
        return provider;
    }

    public JobScheduler Scheduler(string instance)
    {
        var scheduler = Provider(instance).GetRequiredService<JobScheduler>();
        _schedulers.Add(scheduler);
        return scheduler;
    }

    public static async Task TickAsync(JobScheduler scheduler)
    {
        await scheduler.TickAsync(CancellationToken.None);
        await scheduler.WhenIdleAsync();
    }

    public Guid Queue(string job)
    {
        var id = Guid.CreateVersion7();
        Store.Put(
            new JobRun
            {
                Id = id,
                Job = job,
                TenantKey = JobTenantKey.Host,
                ScheduledAt = Time.GetUtcNow(),
                Trigger = JobTrigger.Manual,
                Status = JobRunStatus.Queued,
                MaxAttempts = _manifest.Jobs.Single(j => j.Name == job).Retry.MaxAttempts,
                NextAttemptAt = Time.GetUtcNow(),
            },
            locked: true);
        return id;
    }

    public Guid Entry(string job, Guid tenant, string key)
    {
        var id = Guid.CreateVersion7();
        Store.Put(
            new JobRun
            {
                Id = id,
                Job = job,
                TenantKey = tenant,
                Key = key,
                ScheduledAt = Time.GetUtcNow(),
                Trigger = JobTrigger.Queue,
                Status = JobRunStatus.Queued,
                MaxAttempts = _manifest.Jobs.Single(j => j.Name == job).Retry.MaxAttempts,
                NextAttemptAt = Time.GetUtcNow(),
            },
            locked: false);
        return id;
    }

    public async ValueTask DisposeAsync()
    {
        Journal.Release.TrySetResult();
        foreach (var provider in _providers)
        {
            await provider.DisposeAsync();
        }
    }
}
