# Plan: background jobs (I2)

Status: proposed 2026-12-07. Step I2 of the integrations plan: the .NET implementation of the jobs contract of the hub (`spec/jobs.md`, ADR 0019). Secret settings, the HTTP convention and webhooks are the next step (I3) and not part of this plan.

## Why

Applications need work that no request starts: loading exchange rates every working day, re-checking registrations, pruning old rows. The hub now specifies how a module declares such a job in its manifest, how each occurrence runs exactly once however many instances the application has, what the jobs module exposes, and how jobs meet tenancy, audit and events. Nothing of it exists in this repository: the kernel has no job interface, the manifest model has no `jobs`, and there is no jobs module.

## What the contract asks for (summary)

- A module declares jobs in its manifest (`jobs`: name, schedule with cron, time zone and calendar, tenancy `host`, `perTenant` or `boundTenant`, timeout, retry, missed runs, run permission). The checks of section 2 of the specification apply at startup.
- Each instance computes the latest due occurrence of each job and target and **claims it by inserting its run row under a unique key** (job, tenant key, scheduled time). A host job's tenant key is the nil UUID, never NULL. Retries and the takeover of an attempt whose instance stopped are conditional updates of the same row (status and attempt must still be what the instance read).
- No overlap per job and tenant; suspended tenants get no scheduled run; missed runs `runOnce` or `skip`; a calendar skips days that are not working days; the daylight-saving rule of section 3.
- The jobs module: runs (tenant and host), pause and resume, run now with `Idempotency-Key`, holiday overrides, the events `jobs.run.failed` and `jobs.host-run.failed`, audit with the `system` actor naming the job and the run, and the host job `Jobs.Runs.Prune`.
- Calendars `workingDays`, `workingDays:CZ` and `workingDays:US`, checked against the pinned holiday lists of the conformance data (`conformance/data/holidays.json` in the hub).

## Libraries (ADR 0005)

| Library | Version | Licence | Use |
|---|---|---|---|
| Cronos | 0.13.0 | MIT (NuGet metadata licence expression; no dependencies on net6.0 and later) | Parsing cron expressions and computing occurrences in a time zone, in `Eolent.Kernel` |
| PublicHoliday | 4.0.2 | MIT (NuGet metadata licence expression; no dependencies on net10.0) | The public holidays of Czechia (`CzechRepublicPublicHoliday`) and the United States (`USAPublicHoliday`, federal holidays on their observed days), in `Eolent.Kernel` |
| Nager.Date | 2.45.9 | MIT in the metadata, but the package depends on `Nager.LicenseSystem` and its README requires a licence key (`HolidaySystem.LicenseKey`) | Rejected: use is bound to a key |

Both adopted libraries are used in one class each, behind Eolent's own types, so no Cronos or PublicHoliday type appears in a public contract (rule 3). A hub pull request adds the rows to the ADR 0005 table before the code that uses them is merged.

Checked before writing this plan: PublicHoliday 4.0.2 gives exactly the dates of the pinned lists for `CZ` and `US`, 2026 and 2027, including the observed New Year's Day 2028 on 31 December 2027. Cronos 0.13.0 moves an occurrence in the spring gap to the first instant after it, as the specification asks, but runs an interval expression (`*/30 * * * *`) twice in the repeated hour of the autumn change; Eolent filters the second instance out (`JobSchedule`, under "Kernel" below).

## Design

### Kernel (`Eolent.Kernel`, namespace `Eolent.Kernel.Jobs`)

- **Manifest model**: `ModuleManifest.Jobs` with `ManifestJob`, `ManifestJobSchedule`, `ManifestJobRetry`, `JobTenancy` (`Host`, `PerTenant`, `BoundTenant`) and `MissedRuns`. The kernel's copy of the schema gets the `job` and `duration` definitions of the hub schema. The other differences of the hub schema (`valueType: secret`, entity tenancy `boundTenant`) are not copied here: they come with their own implementation steps (I3, and the tenancy-mode work of ADR 0017), and the kernel would otherwise accept manifests it cannot run.
- **Manifest checks** (`ManifestChecks`): a job name starts with the module prefix, names are unique within a module, `runPermission` is declared by the module with the scope that matches the tenancy, the cron expression parses and uses no extension (`L`, `W`, `#`, `?`, seconds), the time zone is a known IANA name, durations parse, and a calendar that starts with `workingDays` is a built-in one. An application calendar that no code registers fails at startup (in `AddEolentJobs`, below, because calendars are registered in code).
- **Job code**: `IJob` with `Task RunAsync(JobContext context, CancellationToken cancellationToken)`. `JobContext` carries the job name, the run id, the tenant (null for a host job), the scheduled time, the trigger and the attempt. A module registers its jobs in `ConfigureServices` with `services.AddEolentJob<TJob>("Rates.Cnb.Load")` (scoped, one instance per attempt). `AddEolent` already loads the manifests; the scheduler checks at startup that every manifest job has a registered class and every registered class a manifest entry.
- **Schedule**: `JobSchedule` wraps Cronos (the one class that uses it): occurrences in a time zone, the daylight-saving filter, and the calendar filter.
- **Calendars**: `IWorkingDayCalendar` (`bool IsWorkingDay(DateOnly date)`), the built-ins `workingDays`, `workingDays:CZ` and `workingDays:US` (PublicHoliday, the one class that uses it; a date's holidays are looked up in its year and the next one, because an observed day can fall in the year before, as on 31 December 2027), and `services.AddEolentCalendar("company:prague", calendar)` for an application's own. Tenant holiday overrides reach the scheduler through `IHolidayOverrides`, which the jobs module implements; they apply to `perTenant` and `boundTenant` runs only, and `host` jobs use the calendars without overrides (spec/jobs.md section 6).
- **Scheduler** (`JobScheduler`, a pure class over `TimeProvider` and a store interface, and `JobSchedulerService`, the background service that runs it): every poll interval (default 15 seconds) it
  1. computes for each scheduled job and target (host: one; `perTenant`: each active tenant; `boundTenant`: the module's bound tenant) the latest occurrence since the target's cursor, honouring the calendar (with the tenant's overrides), pause and missed runs;

     **Which occurrences get a run row** (one rule, for both values of `missedRuns`): only the occurrence an instance decides on gets a row: the latest due one since the cursor, claimed as a run (`queued`), or recorded `skipped` when the job's lock is held. Earlier occurrences in a gap (the application was stopped, or a poll came late) get no row, under `runOnce` (the latest one runs once) and under `skip` (none runs, and the latest one older than `OnTime` only moves the cursor). Occurrences on a day that is not a working day, and those that fall while the schedule is paused, get no row either. So "one run per occurrence" means: an occurrence has at most one row, and the occurrences a scheduler decides to run have exactly one.

  2. claims it by inserting the run (and the overlap lock, below) in one transaction; a unique-key violation means another instance has it, and the instance moves on;
  3. takes due runs (`queued`, `retryWaiting` whose time has come) by a conditional update (`status` and `attempt` as read), runs them with the attempt's timeout, a heartbeat, the tenant context, the event context (`system` actor with `x-component` = job name and `x-jobRun` = run id) and a trace;
  4. takes over attempts whose heartbeat is older than the job's timeout: the stalled attempt counts as failed (`The instance running the attempt stopped.`), and the run goes to `retryWaiting` or `failed` by the same conditional update.

     **Heartbeat and timeout.** While an attempt runs, a background loop of the owning instance records a heartbeat every third of the job's timeout, at most every 30 seconds (`JobsOptions.MaxHeartbeatInterval`), independent of what the job does; so a healthy attempt's heartbeat is never older than a third of the timeout, while takeover needs it to be older than the whole timeout. At the timeout the attempt is cancelled and its heartbeats stop, so a job that ignores its cancellation is taken over one timeout later. A heartbeat that the store refuses (the attempt was taken over) cancels the attempt.
  The store interface (`IJobRunStore`) is in the kernel; its implementation over EF is in the jobs module (below), so the scheduler logic is tested in the kernel with an in-memory store and a fake clock.
- **Tenants**: the kernel's `ITenantDirectory` finds tenants but cannot list them. A new interface `IActiveTenantList` (`ListActiveAsync`) gives the active tenants; the tenants module implements it. A host that has `TenancyOptions.FixedTenantId` and no list gets that tenant. A `perTenant` job without either fails at startup. `boundTenant` jobs run in the tenant that `IBoundTenantProvider` names for the module: until the tenancy modes of ADR 0017 are built, the default provider gives the fixed tenant, and a `boundTenant` job without one fails at startup.

### Runs, the claim and overlap (jobs module, `Eolent.Jobs.Infrastructure`)

Tables (the application's migrations create them from the combined model, like the audit tables):

| Table | Key | What |
|---|---|---|
| `eolent_job_runs` | `Id`; **unique (`Job`, `TenantKey`, `ScheduledAt`)** | One row per run of every job, host runs with `TenantKey` = nil UUID. `ScheduledAt` is the occurrence for a scheduled run and the time of the request for a run started by a person or code (spec/jobs.md section 4), so those have keys of their own; two starts of the same job in the same tenant at the same instant are refused by the lock anyway. `Status` and `Attempt` are concurrency tokens, so every update of a run is conditional on them. Columns: trigger, started by, attempt, max attempts, times, next attempt, heartbeat, owner instance, error (at most 1000 characters), traceparent |
| `eolent_job_active` | **(`Job`, `TenantKey`)** | The overlap lock: a row exists while a run of the job in that tenant is `queued`, `running` or `retryWaiting`. Inserted in the same transaction as the run, deleted in the same transaction as its end. A unique violation on it means a run is in progress: a scheduled occurrence is then inserted again, alone, as a run with status `skipped` (so the occurrence keeps its row and its key, and no other instance claims it later), and a run started by a person is `409 Jobs.Runs.AlreadyRunning` |
| `eolent_job_schedules` | (`Job`, `TenantKey`) | The cursor (the last occurrence claimed), the time the job became known to that target (missed runs only count after it), and the paused state. Moved forward by conditional updates |
| `eolent_job_holidays` | `Id` | The tenant-scoped `Holiday` entity: `Date`, `Calendar`, `Kind` (`add`, `remove`), audited |

The run table holds host and tenant runs, because the claim key must be the same for both and the scheduler reads across tenants (takeover, due retries). Its row class is therefore not `ITenantScoped`, and the module's API reads filter by the current tenant explicitly (`TenantKey == RequireTenantId()`), in one place (`JobRunQueries`), with tests that a tenant never reads another tenant's or a host run. The scheduler's own scans read across tenants on purpose (due attempts, stopped attempts, schedule states); the isolation risk there is running an attempt in the wrong tenant, so the tests check that every attempt runs with its run's tenant as the tenant context and the event context, and that a lock or schedule state of one tenant key never affects another. The row class is `internal` to `Eolent.Jobs.Infrastructure`, so no other module can query the table; inside the module only the store, the writer, the pruner and `JobRunQueries` use it, and the API reads only through `JobRunQueries`. The manifest's `JobRun` and `HostJobRun` are the API's views of the two kinds. This is the one place in the platform where isolation is not the automatic filter; the alternative, two tables with the tenant filter, would make the claim key differ between host and tenant runs and force the scheduler to switch tenant context for every scan.

The claim tells the two unique violations apart by reading the occurrence back after the violation, in a statement of its own after the failed save's transaction was rolled back (EF saves the run and the lock in one transaction of `SaveChanges`, which rolls it back when the insert fails; on PostgreSQL a statement inside an aborted transaction would fail, so the read never shares it): when its key exists another instance has it and the instance moves on; otherwise the lock refused it (above). Reading back this way works the same on every database, where index names in the errors differ. The data contract checks both cases on both databases.

Pick-up is one conditional `ExecuteUpdate` (`UPDATE ... WHERE Id = @id AND Status = @status AND Attempt = @attempt`); the end of an attempt and a takeover load the run and save it through the unit of work with `Status` and `Attempt` as EF concurrency tokens (the same condition in the `UPDATE`), so the release of the lock and the failure event are in the same transaction. Both behave the same on PostgreSQL and SQL Server; a lost race changes no row, and the instance leaves the run to the winner. The heartbeat is an `ExecuteUpdate` with the same condition plus the owner; when it changes no row the attempt was taken over and its cancellation token is cancelled.

### The jobs module (`Eolent.Jobs`)

The five layers of ADR 0004 and the package `Eolent.Jobs`. Its manifest is the hub's `spec/examples/jobs.module.json` with the lockstep version, and its `operations` are generated from the endpoints (MF1).

- **Operations** exactly as section 5 of the specification: `GET /api/v1/jobs`, `GET /api/v1/job-runs` (filters `job`, `status`, `scheduledAt`; keyset paging with `ListQueryParser`), `GET /api/v1/job-runs/{jobRunId}`, `POST /api/v1/jobs/{jobName}/actions/run|pause|resume`, the host equivalents under `/api/v1/host-jobs` and `/api/v1/host-job-runs` (tenancy `none`, host permissions), and `GET|POST /api/v1/holidays`, `DELETE /api/v1/holidays/{holidayId}`.
- **Run now**: `.Idempotent()`, `202` with the run; the job's `runPermission` is checked in addition to the declared permission (`403 Eolent.Forbidden` without it, or when the job has none); the insert of the run and of the lock is saved by the unit of work, so the idempotency claim travels with it; a lock violation is `409 Jobs.Runs.AlreadyRunning` with the argument `job`. In a suspended tenant the operation is refused by tenancy as any tenant-scoped operation is.
- **Pause and resume**: audited action entries (`IAuditTrail.RecordAction`) with the caller as actor. Resume moves the cursor to the time of resuming, so occurrences that fell while paused are not missed runs: the specification says so (section 5, "Occurrences that fall while paused are not missed runs"), and `missedRuns` applies only to occurrences that fell while no instance ran.
- **Events**: `jobs.run.failed` (in the run's tenant) and `jobs.host-run.failed`, published through the outbox in the same transaction as the run's final status; `data` has `jobRunId`, `job`, `scheduledAt`, `attempt` and `error`.
- **Pruning**: `Jobs.Runs.Prune` (host, daily) deletes ended runs older than `JobsOptions.RunRetention` (default 30 days) in batches.
- **Errors in runs**: the summary is the exception type and message cut to 1000 characters, never a stack trace. A job that needs to say more logs it with the run's trace.

### Wiring

```csharp
services.AddEolent(modules => modules.AddModule(new TenantsModule()).AddModule(new IdentityModule()).AddModule(new JobsModule()).AddModule(new RatesModule()));
services.AddEolentData<AppDbContext>(...);
services.AddEolentAudit();
services.AddEolentOutbox();
services.AddEolentJobs();          // the scheduler; needs the jobs module and the data layer
...
app.MapEolentJobs();
```

`AddEolentJobs(o => o.Enabled = false)` keeps the API and stops the scheduler on an instance (for example a web-only instance).

### Tests

- Kernel: manifest model and checks; cron, time zones and the daylight-saving rule (Europe/Prague and America/New_York, both changes, fixed-time and interval expressions); calendars against a copy of the hub's `conformance/data/holidays.json` (the test fails when the library changes a day); the scheduler with an in-memory store and a fake clock: missed runs, pause, overlap, suspended tenants, retries and backoff, timeout, takeover.
- Data contracts on PostgreSQL and SQL Server (`tests/Shared`, `[Trait("Category", "Database")]`): the claim (two schedulers race for the same occurrences: every occurrence has exactly one run row), the lock, the conditional pick-up and takeover, and **two scheduler instances with a job that counts its attempts, one of them stopped in the middle of an attempt**. What the test proves is what the contract promises: **one run, and one successful outcome, per occurrence**; an attempt runs at least once, and an attempt that was interrupted runs again, so its side effects can happen twice. The test therefore counts runs and successful outcomes per occurrence (each exactly one) and attempts started: one per occurrence when no instance stops, and two for the run whose first attempt was on the stopped instance (the interrupted attempt and the one that took it over). This is why a job must be idempotent (ADR 0019, R3), which the jobs guide in `AGENTS.md` and the `IJob` documentation say. If the claim does not give one run per occurrence on either database, the work stops and the decision IQ1 of the integrations plan is reopened.
- The module: operations, isolation of runs between tenants and from host runs, run now with the same key, `409`, `403`, pause and resume, holidays, the failed event and the audit entry of a job's change.
- The sample host gets conformance jobs and claims the capability `jobs`, so the hub's job tests run in CI (job `conformance (sample)`) once the hub's I1 tests are merged and `HUB_REF` is moved to them.

## Pull requests

1. **This plan.**
2. **Hub**: the ADR 0005 rows for Cronos, PublicHoliday and the rejected Nager.Date.
3. **Kernel: manifest jobs, schedules and calendars.** The model, the schema copy, the checks, `JobSchedule` with the daylight-saving filter, the calendars and the pinned holiday test.
4. **Kernel: the scheduler.** `IJob`, `JobContext`, registration, `IJobRunStore`, `JobScheduler` and its background service, `IActiveTenantList` (implemented by the tenants module in the same pull request), tests with the in-memory store and the fake clock.
5. **The jobs module.** The tables, the EF store, the operations, holidays, events, audit, pruning, and the data contracts with the two-instance test on PostgreSQL and SQL Server.
6. **Sample, template and conformance.** The minimal sample's conformance jobs and fixtures, the `eolent-saas` template wiring, and `HUB_REF` moved to the hub's I1 tests.
7. **`eolent job add <module> <name>`** and the MCP tool `eolent_job_add`, with the tool added to the hub's `spec/tooling/tools.v1.json` in a hub pull request first.

Queued jobs (spec/jobs.md section 9, hub ADR 0048) came after this plan: entries are rows of the run table, so the claim, the attempts, the takeover and the operations on runs are the ones of this plan.

## Not in this plan

- Single mode and bound tenants beyond the fixed tenant (ADR 0017): the scheduler is written against `IActiveTenantList` and `IBoundTenantProvider`, so the tenancy-mode work plugs in there.
- A history of attempts as a child of the run: the run keeps the last attempt's error only.
- Screens (I5, eolent-react).
