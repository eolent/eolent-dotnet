# Plan: updating a versioned entity without a precondition

Status: proposed 2026-11-27. A change to the kernel (`Eolent.Kernel`, `Eolent.Kernel.Data`); nothing here is implemented yet.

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
2. **A typed exception and a retry helper.** `EfUnitOfWork` throws `ConcurrencyConflictException : EolentException` (same code and status 412, so the wire contract is unchanged) for a race on a token, while `CheckIfMatch` keeps throwing the plain exception. A helper in `Eolent.Kernel.Data`, `ConflictRetry.RunAsync(IServiceScopeFactory scopes, Func<IServiceProvider, CancellationToken, Task<T>> work, ConflictRetryOptions? options, ct)`, runs `work` in a **new scope per attempt**, retries only `ConcurrencyConflictException`, waits a jittered, growing delay, and throws the last conflict when the attempts (default 8) are used up. The ambient tenant, caller and event context flow into the new scope (they are `AsyncLocal`; the spike showed the tenant filter applied in the retry scope). Pros: small, no change to the write path, an unconditional update is one call. Cons: it repeats the whole use case, so it must be repeatable (the same rule as the execution strategy); contention above the attempts still fails.
3. **An overwrite mode of the commit** (`CommitAsync(CommitMode.Overwrite)`): the data layer reads the current version inside the transaction and writes against it, so the token never fails. Pros: true last-write-wins in one attempt. Cons: it needs a locking read to be correct (otherwise it only narrows the window), it silently drops the protection the entity declared for the whole unit of work (all entities in it, not only the one meant), and the audit entry's old values are only as good as the read. A larger change with a sharper edge.
4. **A recoverable unit of work** (`IUnitOfWork.Discard()`, which clears the tracker and the pending outbox rows). It makes an in-scope retry possible, but the caller still has to reload and reapply; it does not remove the loop. Worth adding only together with option 2, and only if scope-per-attempt proves awkward.

## Recommendation

Option 2, and word the poisoned-unit-of-work message so that it names the helper ("start a new scope, or use `ConflictRetry`"). Not options 3 and 4: option 3 weakens a guarantee the entity asked for, option 4 does not remove the work.

The helper is for operations whose contract has no precondition. It is not used by the native operations (their 412 is the contract) and it is not a reason to omit `If-Match` where a precondition exists.

## Tests that would prove it

- Unit: `EfUnitOfWork` throws `ConcurrencyConflictException` for a lost race and the plain `EolentException` (code `Eolent.PreconditionFailed`) from `CheckIfMatch`; both answer 412 with the same body; the helper retries the first and not the second.
- Contract on PostgreSQL and SQL Server (`tests/Shared`, next to `VersioningContract`): 8 concurrent unconditional updates of one row through the helper all succeed, the row holds one of the written values, the version changed 8 times; with `MaxAttempts = 1` all but one fail with the conflict.
- The helper's work sees the ambient tenant and caller in every attempt; a failed attempt leaves **no audit entry and no outbox row** (to be shown by the test; not yet observed in the spike); a successful attempt leaves exactly one audit entry.
- The exhausted case throws the last conflict, and the problem-details middleware answers 412 as before.
- The sample's concurrency conformance test (the hub's `concurrency` capability) is unchanged.

## What it affects

`Eolent.Kernel` (the exception type), `Eolent.Kernel.Data` (`EfUnitOfWork`, the helper), the AGENTS.md section "Optimistic concurrency" (one paragraph: when to use the helper), and the message of the failed-commit exception. No change to the specification or to the wire format.
