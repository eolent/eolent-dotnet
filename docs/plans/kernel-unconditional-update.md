# Plan: updating a versioned entity without a precondition

Status: implemented 2026-11-27 (option 2, as recommended). A change to the kernel (`Eolent.Kernel`, `Eolent.Kernel.Data`, `Eolent.Kernel.AspNetCore`): `ConcurrencyConflictException` (Kernel), `ConflictRetry` and `ConflictRetryOptions` (Kernel.Data), `.RetriesOnConflict()` (Kernel.AspNetCore, declares the 503), the message of the failed-commit exception, AGENTS.md "Optimistic concurrency". Two deviations from the tests listed below are named there: the audit entry of a lost attempt is covered through the outbox (an audit entry is an outbox row written by the same save; the contract host has no audit module), and the golden OpenAPI copies did not change because no sample has an unconditional update yet.

## Problem

An entity that implements `IVersioned` carries a concurrency token, and every change is a conditional write: the UPDATE names the version that was read. `EfUnitOfWork` turns a lost race into `412 Eolent.PreconditionFailed`. For the native API that is the intended contract (`If-Match`, spec/api-conventions.md section 7).

An API whose contract has **no precondition** on update (the RealWorld "Conduit" API is the example: `PUT /api/articles/{slug}` carries no version and defines no 412) calls the same use case without `CheckIfMatch`. The generated service already supports that (`ArticleService.UpdateAsync(entity, change)` takes no expected version; the precondition is checked at the HTTP edge). So an unconditional update is possible, but it is **not last-write-wins**: the token still decides, and a request that interleaves with another write of the same row fails with a 412 that the API's own error vocabulary cannot express. And the natural recovery does not work, because the unit of work cannot be reused after a failed commit.

### Evidence

A scratch application (generated from the `eolent-saas` template, PostgreSQL) maps `PUT /api/articles/{slug}`: load by slug, `ArticleService.UpdateAsync`, no `If-Match`. The test sends 12 concurrent PUTs with different bodies to one article.

| Variant | Result of 12 concurrent PUTs |
|---|---|
| As above | 2 or 3 answer 200, **9 or 10 answer 412** (repeated runs) |
| Catch the 412 and repeat load, change and commit **in the same DI scope** | the first success, then **11 answer 500**: `InvalidOperationException: A previous commit of this unit of work failed; discard it and start a new one.` There is no way to discard it |
| Repeat in a **new DI scope** per attempt, at most 5 retries | 6 answer 200, 6 answer 412 (retries used up) |
| Repeat in a new DI scope per attempt, at most 40 retries | 12 answer 200 |

Sequential updates (no overlap) are last-write-wins as expected, and the slug does not change when the title does.

So an application that wants last-write-wins must (1) know that a retry needs a fresh scope, which the error message does not say, (2) write the loop itself, and (3) tell a lost race from a client's own stale `If-Match`: both are `Eolent.PreconditionFailed` today, so a helper that catches the code cannot distinguish them.

## Options

1. **Document the pattern, change nothing.** Pros: no kernel surface. Cons: every application writes the loop; the first attempt (same scope) fails with a 500; the retry count and back-off are guesses.
2. **A typed exception and a retry helper.** `EfUnitOfWork` throws `ConcurrencyConflictException : EolentException` (same code and status 412) for **every** loss against a concurrency token, a lost update and a concurrent delete alike (both are the 412 of AGENTS.md "Optimistic concurrency"), while `CheckIfMatch` keeps throwing the plain exception, so the native operations' wire contract is unchanged. A helper in `Eolent.Kernel.Data`, `ConflictRetry.RunAsync(IServiceScopeFactory scopes, Func<IServiceProvider, CancellationToken, Task<T>> work, ConflictRetryOptions? options, ct)`, runs `work` in a **new scope per attempt**, retries only `ConcurrencyConflictException`, waits a jittered, growing delay, and when the attempts are used up throws `EolentUnavailableException` (below) with the last conflict as its cause. The ambient tenant, caller and event context flow into the new scope (they are `AsyncLocal`; the spike showed the tenant filter applied in the retry scope). Pros: small, no change to the write path, an unconditional update is one call. Cons: it repeats the whole use case, so it must be repeatable (the same rule as the execution strategy, and see "What a repeat repeats" below); contention above the attempts still fails.

   **What an unconditional operation answers when the attempts run out: `503 Eolent.Unavailable` with `Retry-After`**, not 412. The operation has no precondition, so a 412 would be a response its contract cannot express; the contention is transient and the client is right to try again, which is exactly the meaning of the existing 503 (spec/error-format.md section 2; `EolentUnavailableException` already exists for the exhausted database retry, and the problem-details middleware already adds `Retry-After: 2`). The operation declares the 503 in its description. A native operation never goes through the helper, so its 412 stays.

   **How many attempts.** Every failed attempt means another writer of the row committed in between, and each writer commits once, so a row with at most N overlapping writers needs at most N attempts for every one of them to succeed: that bound is what the contract test uses (`MaxAttempts = N`). **The bound assumes every overlapping writer commits at most once**: the writers of the row go through the helper, or through another path that commits once (a native `If-Match` writer does). A writer that commits several times in the window (a client or job that keeps updating the row) breaks the bound, and its losers can run out of attempts and get the 503. The default (8) is a statement of how much overlap on one row is expected to be absorbed (up to 8 writers); more than that is contention the caller should see as 503, not hide. It is a default, set per call (`ConflictRetryOptions.MaxAttempts`), not a guarantee. The spike's figures agree: 12 writers needed up to 12 attempts (6 of 12 succeeded with 5 retries, all with 40).

   **A concurrent delete.** The delete is typed and retried like an update. The next attempt reloads the row, finds none and `work` answers 404 (`EolentException.NotFound()`), which is the truthful answer to an update of a row that no longer exists.

   **What a repeat repeats.** `CommitAsync` dispatches domain events to their handlers before the save, and AGENTS.md says their in-process side effects are not rolled back when the commit fails with 412. With the helper each lost race runs every handler that fired in the failed attempt again, so a handler that sends a message, calls a service or counts is run once per attempt. This is the existing rule ("keep handlers free of side effects that cannot be repeated, or make them idempotent"), made more likely by the helper, and it is stated in the helper's documentation. The helper does not try to detect side effects.
3. **An overwrite mode of the commit** (`CommitAsync(CommitMode.Overwrite)`): the data layer reads the current version inside the transaction and writes against it, so the token never fails. Pros: true last-write-wins in one attempt. Cons: it needs a locking read to be correct (otherwise it only narrows the window), it silently drops the protection the entity declared for the whole unit of work (all entities in it, not only the one meant), and the audit entry's old values are only as good as the read. A larger change with a sharper edge.
4. **A recoverable unit of work** (`IUnitOfWork.Discard()`, which clears the tracker and the pending outbox rows). It makes an in-scope retry possible, but the caller still has to reload and reapply; it does not remove the loop. Worth adding only together with option 2, and only if scope-per-attempt proves awkward.

## Recommendation

Option 2, and word the poisoned-unit-of-work message so that it names the helper ("start a new scope, or use `ConflictRetry`"). Not options 3 and 4: option 3 weakens a guarantee the entity asked for, option 4 does not remove the work.

The helper is for operations whose contract has no precondition. It is not used by the native operations (their 412 is the contract) and it is not a reason to omit `If-Match` where a precondition exists. When its attempts run out the operation answers 503, which it declares.

## Tests that would prove it

- Unit: `EfUnitOfWork` throws `ConcurrencyConflictException` for a lost race and the plain `EolentException` (code `Eolent.PreconditionFailed`) from `CheckIfMatch`; both answer 412 with the same body; the helper retries the first and not the second.
- Contract on PostgreSQL and SQL Server (`tests/Shared`, next to `VersioningContract`): N (8) concurrent unconditional updates of one row through the helper with `MaxAttempts = N` all succeed (the bound above guarantees it, so the test cannot be flaky), the row holds one of the written values, the version changed N times; with `MaxAttempts = 1` all but one end in the 503 described above.
- The helper's work sees the ambient tenant and caller in every attempt; a failed attempt leaves **no audit entry and no outbox row** (to be shown by the test; not yet observed in the spike); a successful attempt leaves exactly one audit entry.
- The exhausted case throws `EolentUnavailableException` with the last conflict as its cause, and the problem-details middleware answers `503 Eolent.Unavailable` with `Retry-After` (the cause is in the log, not in the response); the native 412 of a stale `If-Match` and of a concurrent delete is unchanged.
- A concurrent delete: the helper retries, `work` finds no row and the answer is 404.
- Domain event handlers: a counting handler is invoked once per attempt (so the cost is shown, not hidden), and the audit and outbox rows of the committed attempt exist exactly once.
- The sample's concurrency conformance test (the hub's `concurrency` capability) is unchanged.

## What it affects

`Eolent.Kernel` (the exception type), `Eolent.Kernel.Data` (`EfUnitOfWork`, the helper), the AGENTS.md section "Optimistic concurrency" (one paragraph: when to use the helper), and the message of the failed-commit exception. No change to the specification or to the wire format of any existing operation. **Generated artefacts do change:** an unconditional operation that uses the helper declares the 503 in its description, so the OpenAPI description of a host that has one changes, and the checked-in golden copies (`samples/*/openapi.v1.json`, and the frontend kit's copy generated from them) are regenerated in the implementing change.

## Addendum 2026-11-28: what the RealWorld build found (issue #114)

The RealWorld build (`eolent/eolent-realworld`, findings F7 and F8) used `ConflictRetry` on an article update that rewrites the article's tag rows, and met three gaps:

1. **A row without a version.** Only `DbUpdateConcurrencyException` for an `IVersioned` entity became `ConcurrencyConflictException`. Every tenant-scoped row carries the tenant as a concurrency token, so changing a join row that a concurrent change deleted fails the same way, but it stayed a plain `DbUpdateConcurrencyException` (a 500, never retried). Now every `DbUpdateConcurrencyException` of the unit of work's save is the typed conflict (contract test: `A_row_without_a_version_that_a_concurrent_change_deleted_is_a_lost_race_too`, on all providers).
2. **A serialization failure.** `ExecuteSerializableAsync` repeats a transaction that the database rejected with `40001` (PostgreSQL) through the provider's retrying strategy; when the strategy is off or its attempts are used up the error reached the caller as a 500. Now it is the typed conflict with the database error as its cause (PostgreSQL `40001` and SQL Server `3960`; a deadlock is not one: the strategies repeat it and a caller that sees it has another problem), so `ConflictRetry` repeats the use case. Test: `PostgreSqlSerializationFailureTests` (write skew with the strategy off).
3. **`RetriesOnConflict()` together with `RequiresIfMatch()`.** They contradict each other (with a precondition the 412 is the contract; without one the update is last-write-wins), and that stays refused. What changes is where: the conventions check the combination when the route table is built, in either order, with an exception that names the route and both calls, and not only as the problem list of the first request of `/openapi/v1.json`, which the application saw as a 500. The OpenAPI check stays as the second line.
