# AGENTS.md: the jobs module

Guidance for AI coding agents (and humans) working on this module. Read the repository's root `AGENTS.md` first (section "Background jobs"); this file only adds what is specific to the module.

## What the module is

The platform module `jobs` of `spec/jobs.md` (ADR 0019; plan `docs/plans/background-jobs.md`). The scheduler (claims, attempts, retries, takeover, calendars) is in the kernel, `Eolent.Kernel.Jobs`; this module supplies its store over the application's database (`EfJobRunStore : IJobRunStore`), the operations of section 5, the holiday overrides of section 6, the failure events of section 7 and the host job `Jobs.Runs.Prune`. A host adds it with `AddModule(new JobsModule())`, `AddEolentJobs()`, the data layer, audit and the outbox, gives its context the module's model (`JobsModel`) and maps `MapEolentJobs()`.

## Layout

| Project | Holds |
|---|---|
| `Eolent.Jobs.Domain` | `Holiday` (tenant-scoped, audited) |
| `Eolent.Jobs.Application` | `JobService` (list, start, pause, resume; also `IJobStarter` for code), `HolidayService`, `PruneJob`, the store interfaces |
| `Eolent.Jobs.Infrastructure` | `JobsModel` (four tables), `EfJobRunStore`, `JobRunQueries`, `EfJobRunWriter`, `EfJobRunPruner`, the holiday stores |
| `Eolent.Jobs.Api` | `module.json`, `JobsModule`, `JobsEndpoints`, `i18n/en.json` |

There is no Contracts project: other modules start a job through the kernel's `IJobStarter`.

## Rules that are easy to break

- **The run table is not filtered by the data layer.** `eolent_job_runs`, `eolent_job_active` and `eolent_job_schedules` hold the rows of every tenant and of the host (tenant key = the nil UUID), because the claim key must be the same for both and the scheduler reads across tenants. Their row classes are `internal`; the API reads them only through `JobRunQueries`, whose every query starts with the tenant key it was given. Never add another read of these tables for the API.
- **Every change of an attempt is conditional** on the status and attempt that were read: `StartAttemptAsync` and `HeartbeatAsync` by `ExecuteUpdate` with the condition, `FinishAttemptAsync` through the unit of work with `Status` and `Attempt` as concurrency tokens, so the end, the release of the lock and the failure event are one transaction. Keep it that way: an unconditional update lets two instances run the same attempt.
- **The claim** inserts the run and its lock in one save. After a unique violation it reads the occurrence back: if it exists another instance has it; otherwise the lock refused it and a scheduled occurrence is saved again as `skipped`. Do not tell the two apart by index names, which differ per database.
- Starting a tenant job is `.Idempotent()` (the platform's store, tenant-scoped). A host job's run keeps its `Idempotency-Key` on the run instead (`FindStartedAsync`), because the platform's store needs a tenant.
- The operations show `perTenant` jobs, `boundTenant` jobs in their bound tenant only, and on the host paths `host` jobs only; anything else is `404`, also a job a caller's operations do not show.
- Audit: runs are not audited (`JobRun` and `HostJobRun` have `auditing: false`; a run records itself). Starting by hand, pausing and resuming are action entries `run`, `pause` and `resume` on `JobSchedule` (`HostJobSchedule` for host jobs) with the job's name as the id. A job's own changes of data are audited, with the `system` actor that the scheduler sets.
- `module.json` follows the hub's `spec/examples/jobs.module.json` (except the lockstep version); change the hub first. Its `operations` are generated: run the tests with `EOLENT_UPDATE_MANIFESTS=1` after changing an endpoint, build, and run them again.

## Tests

`tests/Eolent.Jobs.Tests` (the manifest operations). What the database enforces, and the scheduler with two instances and a stopped one, are `tests/Shared/JobsContract/JobsDataContract.cs`, run on PostgreSQL and SQL Server by the data test projects (Docker). The scheduler's logic is tested in the kernel with an in-memory store and a clock the test moves. The HTTP operations are checked end to end by the hub's conformance suite against the minimal sample.

## Queued jobs

`JobEntries : IJobEntries` (Application) adds an entry without a lock row (`IJobRunWriter.AddEntry`; a load adds none). `EfJobRunStore.GetDueEntryTenantsAsync` and `GetDueEntriesAsync` are what the scheduler reads; `GetDueAsync` never returns an entry. A retry by a person is a change through the unit of work (`Status` and `Attempt` are concurrency tokens, so two retries of one entry give one success and one `409`).

## Soft delete purge

`Jobs.SoftDelete.Purge` (host, daily 04:00 UTC, run permission `Jobs.HostSoftDelete.Purge`) removes soft-deleted records older than the setting `Jobs.SoftDelete.RetentionDays` (global, default 30; see hub ADR 0039). `SoftDeletePurgeJob` calls `ISoftDeletePurger` (Application); `EfSoftDeletePurger` (Infrastructure) walks the model's `ISoftDeletable` entities per tenant, 500 rows a batch, as the system, with a purge scope so the deletion handlers run. `SettingsSoftDeleteRetention` is the `ISoftDeleteRetention` of the kernel's unit of work: a period of `0` makes a delete a purge at once.
