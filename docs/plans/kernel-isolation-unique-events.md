# Plan: serialisable use cases, typed unique violations, events built after numbering

Status: proposed 2026-11-25. Decided by David on 2026-11-25 (open questions 9, 12 and 18 of the maintainers' planning notes). The product requirements are in hub PR eolent/eolent#49 (Parties X3 and X4, Invoicing K2, `spec/events.md`, the module author guide); this plan is how the platform and the two modules meet them.

## Why

| # | Problem today | Consequence |
|---|---|---|
| 12 | The rules that span rows (Parties M2, M2a, P3 name, M4, M6) check in the application layer under READ COMMITTED. | Two requests can both pass the check. The PRD asks for a serialisable transaction. |
| 9 | A unique index that two requests race past surfaces as a `DbUpdateException`. | The client gets a 500 instead of the validation error the check would have given. |
| 18 | The `invoicing.invoice.confirmed` event carries the document number, which exists only after the save, so it is published in a second commit. | A crash between the commits loses the event. |

## Design

### 1. `IUnitOfWork.ExecuteSerializableAsync<T>(work, ct)` (question 12)

- The whole use case (reads, checks, commits) is the `work`. A transaction opened in the middle of a use case would not cover the reads that the checks made.
- The data layer runs `work` inside `Database.CreateExecutionStrategy().ExecuteAsync` with `BeginTransactionAsync(IsolationLevel.Serializable)`, because both providers retry on transient errors and the retrying strategies refuse a user transaction outside the strategy.
- A serialisation failure (PostgreSQL 40001, SQL Server 1205) is transient for both strategies, so `work` is repeated. This is not assumed: the shared data contract `SerializableContract.A_lost_serialisation_conflict_repeats_the_work_once_more` forces a real conflict between two transactions on each database (two writers that read each other's write set) and asserts that the loser's `work` ran twice and left one result; it runs in `data (postgresql)` and `data (sqlserver)`, so a provider or EF Core change that stops treating the error as transient fails CI. A repeated attempt starts with `ChangeTracker.Clear()` and a reset of the unit of work (`ResetAfterRollback`: the failed flag, the pending and the deferred events, and the post-numbering hooks), so `work` must load its entities inside. The hook list is also cleared in a `finally` of every save, successful or not, so a failed attempt can never leave a hook behind for the next one.
- Inside the transaction `CommitAsync` saves without committing; the numbered save already supports a caller's transaction. The commit happens when `work` returns.
- The in-memory provider (tests) and a store that has no transactions run `work` directly: the interface has a default implementation that does so.
- Used by Parties for the rules named in X3 (membership overlap, namesakes, primary promotion where it spans rows, recursion). Wrapping is done in the application services; the rule code does not change.

### 2. `UniqueViolationException` (question 9)

- `EolentDbContext.SaveChanges*` maps a unique violation to `Eolent.Kernel.Persistence.UniqueViolationException` with `ConstraintName` when the database names it. Detection walks the `InnerException` chain of the `DbUpdateException` (EF Core wraps the provider exception, and an execution strategy may wrap it again) and recognises it by type name and by `SqlState 23505` (PostgreSQL) or `Number` 2601 and 2627 (SQL Server), through reflection, so the kernel keeps no reference to a provider.
- The idempotency claim handling in `EfUnitOfWork` accepts the new type next to `DbUpdateException`, so a lost claim still answers from the winner.
- The platform does not choose an HTTP answer: the error grammar gives `409` to module codes only (`spec/error-format.md`). An uncaught violation stays an unexpected error with the cause in the log.
- Parties maps it where the check runs first: a duplicate registration number or tax number gives the same validation error that names the existing company; other unique rules (primary address marker, name) give the validation error of their check. Invoicing maps the legacy-id race in the migration side the same way (today it re-reads after any commit failure; the typed error makes that precise).

### 3. `IOutbox.PublishAfterNumbering<TData>(type, Func<TData>, subject)` (question 18)

- The event id is chosen when the event is recorded. `PublishAfterNumbering` has no tenant parameter (neither has `Publish`): the tenant, actor and trace come only from the ambient event context. To make that deterministic, the call **captures the current `EventContext` when the event is recorded** and the hook builds the envelope with that captured context (the `Create(..., id, context)` overload of the factory), so a change of the ambient context between recording and saving cannot change the tenant. The hook copies the tenant of the envelope into the outbox row, so row and envelope agree. K-a tests: the row's tenant equals the context at recording even when the ambient context was replaced before the save, and a context with no tenant gives a row with no tenant. The data function runs after the counters of the save are taken and before the rows are written, in the same `SaveChangesAsync`, so the invoice, its number and the event are one transaction.
- `EolentDbContext` gets an internal list of hooks that run after `AssignNumbers` (or, when nothing is numbered, just before the save). `EfUnitOfWork` adds the outbox row with a placeholder body and registers a hook that fills type, tenant and JSON from the envelope built by `EventEnvelopeFactory.CreateWithId`.
- A unit of work that cannot do this (the base class) refuses with `NotSupportedException`. The `IOutbox` members are default interface members, so existing fakes keep compiling.
- Invoicing confirms with one commit and publishes `confirmed` with `PublishAfterNumbering`; the second commit goes away.

### 4. Numbering formats (question 17, no platform change)

David's real formats look like `20261001` and `INV-2026-0001`. Formats are per series and free, and the first counter is part of the series: `{yyyy}{counter:0000}` with the first counter 1001 gives `20261001` as the first number of 2026 (with first counter 1 it gives `20260001`); `INV-{yyyy}-{counter:0000}` gives `INV-2026-0001`. Invoicing tests cover both, each with its own first counter, and the number after the first. No code change is expected beyond the tests.

## Pull requests (eolent-dotnet), in order

1. **K-a: kernel and data layer** (`Eolent.Kernel`, `Eolent.Kernel.Data`): the three features above, with kernel unit tests and shared data contracts that run on PostgreSQL and SQL Server:
   - serialisable: two writers race over a rule that spans rows, exactly one wins; a forced serialisation failure repeats the work and the second attempt sees a clean tracker; the in-memory provider just runs it;
   - unique violation: a raced insert raises the typed error with the constraint name on both databases; an idempotency claim lost the same way still answers from the winner;
   - after numbering: the event row has the number, it commits and rolls back with the change, a failed save leaves neither the number nor the event, and a retried attempt writes one event.
2. **K-b: Parties** uses `ExecuteSerializableAsync` for X3 and maps the unique violation for X4. Tests: the concurrent-writers contract tests named in the PRD's "Enforced by" table (tagged `X3`, `X4`), plus the HTTP answer of a raced duplicate number.
3. **K-c: Invoicing** confirms with `PublishAfterNumbering`; the confirmed-event contract test; the numbering format tests (question 17); the migration race uses the typed error.
4. Docs: `docs/data-layer.md` and the module AGENTS.md templates mention the three APIs; the author guide (hub #49) already does.

Each PR runs the whole CI (both databases). Open questions 9, 12, 17 and 18 are closed by the maintainers when the PRs merge.

## Risks and how they are covered

- **User transaction under a retrying strategy.** The data contract tests run on PostgreSQL and SQL Server in the CI jobs `data (postgresql)` and `data (sqlserver)` and are never skipped; the Parties X3 contract tests (two writers, a forced serialisation failure) are among them. The in-memory fallback only serves unit tests of other code and proves nothing about transactions, so no requirement is marked as tested by a unit test alone.
- **Serialisable transactions are slower and can fail more often.** Only the rules that need it use it; all of them are admin-style writes. The retry count of the providers bounds the repeats and an exhausted retry is the existing `503` with `Retry-After`.
- **The event hook runs once per attempt.** It is idempotent (it fills fields of the row it owns) and is cleared after every save.
- **Reflection on provider exceptions.** Covered by the two data contract tests; if a provider changes its exception, the test fails in CI.

## Not in this plan

Changing the READ COMMITTED default for other use cases; an HTTP mapping of the unique violation in the platform; migrating existing events.
