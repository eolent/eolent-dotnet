# Plan: undo a delete (soft delete, restore, purge) in the .NET kernel

Status: proposed 2026-12-25. Step DL2 of the [undo delete plan](https://github.com/eolent/strategy/blob/main/UNDO-DELETE-PLAN.md). The contract is the hub's [ADR 0039](https://github.com/eolent/eolent/blob/main/docs/adr/0039-soft-delete-and-restore.md) and [spec/soft-delete.md](https://github.com/eolent/eolent/blob/main/spec/soft-delete.md); the conformance category is hub `conformance/tests/soft-delete.test.mjs` (eolent#225). This plan only says how the kernel meets it and in which pull requests.

## What exists (checked at 8a0edf30)

- `ISoftDeletable { IsDeleted }` in `Eolent.Kernel/Domain/SoftDeletable.cs`, and `AuditChangeRecorder` records a flip of `IsDeleted` as `delete` or `restore`. Nothing hides deleted rows, there is no restore, purge or purge job, and the generator and the sample hard-delete.
- `EfUnitOfWork.BeforeSaveAsync` runs the `IDeletionHandler`s for entries in state `Deleted` only (`FilesOfDeletedRecords` is the one handler), so a purge must produce real `Deleted` entries.
- The tenant and record-access filters are named EF filters set by model conventions (`TenantModelConvention`, `RecordAccessModelConvention`).
- The `AuditEntryFactory.CreateChange` already takes an `action`; the recorder does not pass one. `operation` is filled by the web layer (`AmbientAuditOperation`); the line in AGENTS.md that says it is not is stale and is corrected in S1.
- Secret columns live in the record's own row (`SecretColumn`), so a purge removes them with the row and a soft delete keeps them. No handler is needed (this answers the DL0b open question).
- `UniqueViolationException` is mapped by each caller (the sample's `CommitAsync` gives `409`, a generated service gives a validation error). Both stay legal for a duplicate (spec section 6); the plain unique index stays.

## Design

1. **Shape.** `ISoftDeletable` gets `DeletedAt` (`DateTimeOffset?`) and `DeletedBy` (`Guid?`, null for a deletion with no person: the system, as the contract says) next to `IsDeleted`. The manifest's `softDelete: true` is checked against the class like `tenantScoped` and `recordAccess` are.
2. **The filter.** A model convention `SoftDeleteModelConvention` adds a named filter `SoftDelete` (`e => !e.IsDeleted`) to every `ISoftDeletable` root entity, next to `Tenant` and `RecordAccess`. Code that must see deleted rows says so with `IgnoreQueryFilters(["SoftDelete"])` through two small helpers on the context (`Deleted<T>()` and `IncludingDeleted<T>()`), and only the restore, deleted-list, purge and job code uses them. The hub rule ADR-0039-R1 is checked by an architecture test: no `IgnoreQueryFilters` naming `SoftDelete` outside `Eolent.Kernel.Data`.
3. **Delete becomes the flag.** `EolentDbContext` converts an entry of an `ISoftDeletable` in state `Deleted` into `Modified` with `IsDeleted`, `DeletedAt` (the time provider) and `DeletedBy` (the caller, the system for none) in one method of the context (`ApplySoftDeletes()`, the only place that converts), which `SaveChanges` calls first and which `EfUnitOfWork` also calls before it runs the deletion handlers (it calls that method, it has no copy), so a module's ordinary `Remove` is a soft delete and no module has to remember. The version moves (the ETag changes), the audit recorder writes `delete`. A purge runs inside `context.Purging()`, an ambient scope that turns the conversion off, so the entry stays `Deleted`: the handlers run, the files' rows go, and the recorder writes `delete` with `action` `purge`.
4. **Restore and purge services** in `Eolent.Kernel.Data`: `ISoftDeleteOperations<T>`-style helpers `RestoreAsync(id)` and `PurgeAsync(id)` (404 for a record that is not deleted or not visible, the record-access filter still applies, `readAll`/`writeAll` as for a live record). Restore clears the three values and the recorder writes `restore`. A restore cannot hit a unique key: a deleted row keeps its key, so a new record with the same key was refused while it was deleted, and the plain unique index stays; the test for this is in S1 (create duplicate of a deleted key fails, restore succeeds). A concurrent create that wins a race maps to the caller's duplicate answer as any create does.
5. **Endpoints.** `Eolent.Kernel.AspNetCore` gets `MapSoftDeleteActions` that adds `POST .../actions/restore` and `.../actions/purge` for an entity (permissions `Module.Plural.Restore` and `.Purge`, operation ids `<module><Plural>Restore` and `Purge`) and a `filter[deleted]=true` parameter on the list that needs `Restore` or `Purge`, answering `deletedAt` and `deletedBy`. The generator (DL3) calls these; DL2 uses them by hand in the sample.
6. **Purge job and retention.** The Jobs module declares a `host` job `Jobs.SoftDelete.Purge` (daily, run permission `Jobs.HostSoftDelete.Purge`) and a global integer setting `Jobs.SoftDelete.RetentionDays` (default 30, `0` = at once, minimum 0). The job walks every `ISoftDeletable` entity type that the application registered with `AddEolentSoftDelete<TContext>()`, over every tenant (it sets the tenant context of each batch's tenant, as `EnforceTenancy` needs one), 500 rows a batch, through the same purge path, with the system as actor. With `0` the retention check of `ApplySoftDeletes()` (the unit of work reads the setting once per save through `ISettings`; a plain context with no settings uses 30) leaves the entries in state `Deleted`, which is the purge scope without the conversion: the delete is a purge at once and nothing is offered to restore.
8. **Dependents.** Rows that belong to a soft-deleted record (the files, child rows) are hidden by the record, not by a filter of their own: the files route finds the record through the entity's own get, and a child entity that must not outlive its parent in lists declares its own `softDelete` or a rule of its own (no cascade, ADR 0039 decision 5). A test in S1 pins this: the files of a deleted record are not found, and are back after a restore.
7. **Test-only operations.** The sample's retention test operations (`backdate`, `run-retention`) live in `ConformanceSoftDelete.cs` next to `MailConformance`, outside `/api/`, not mapped in Production.

## Pull requests

| PR | Content | Tests |
|---|---|---|
| **S1 kernel** | items 1 to 4: interface, convention, conversion, purge scope, audit `action`, restore/purge helpers, manifest check, architecture rule, AGENTS.md | unit and EF tests on InMemory, PostgreSQL and SQL Server: filter composes with tenant and record access, delete flips the flag and moves the version, purge runs handlers and removes files' rows, restore round trip, audit entries (also against the hub audit schema) |
| **S2 web and job** | items 5 and 6: endpoints, `filter[deleted]`, job, setting, `Jobs.HostSoftDelete.Purge` permission | endpoint tests (403/404 matrix), job tests (older than the period only, batches, other tenants, `0`), OpenAPI golden |
| **S3 sample and gate** | item 7 plus a soft-deletable entity in the sample (`notes` with `code`, files, and a hard `stamps`), the fixtures section, the extra principals, `HUB_REF` bump, `softDelete` in the claimed capabilities | the hub's soft delete category passes on PostgreSQL; SQL Server run of the same module through the data-layer tests |

Each PR is merged when green before the next starts. DL3 (generator) follows.

## Risks

- A converted delete bypasses code that expects the row gone in the same unit of work (a module that removes then re-adds a row with the same key). The unique index would now fail; the module must purge or reuse. Found by the tests of the modules in this repo; the identity `Principal` has `softDelete: false` and is untouched.
- Raw SQL and `ExecuteDelete` bypass the filter and the conversion; the existing rule (use tracked deletes) is repeated in AGENTS.md.
- The job crosses tenants: tested with two tenants and a tenant-less context.

## Not in this plan

Reference checks for a deleted target (spec section 3; the generator's reference validation, DL3), legal hold and per-entity retention (paid, with Approvals), the identity entities.
