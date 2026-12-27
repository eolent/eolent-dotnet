# Plan: soft delete in the generator and the command line (.NET)

Status: proposed 2026-12-26. Step DL3 of the [undo delete plan](https://github.com/eolent/strategy/blob/main/UNDO-DELETE-PLAN.md) (decisions UD1 to UD9 accepted), after DL2 ([soft-delete.md](soft-delete.md), merged: kernel, endpoints, purge job, sample, conformance). The contract is the hub's [ADR 0039](https://github.com/eolent/eolent/blob/main/docs/adr/0039-soft-delete-and-restore.md) and `spec/soft-delete.md`.

## What exists (checked at 082ea4c7)

- `entity add --delete` writes a hard delete: `DELETE` with `If-Match`, the `Delete` permission, the service's `DeleteAsync`, the store's `Remove` (snippets `DeleteStore`, `DeleteInfra`, `DeleteService`, `DeleteMap`, `DeleteHandler`, tests) and, with `--ui`, a Remove button. Without `--delete` an entity has no delete at all.
- The kernel has everything a soft entity needs: `ISoftDeletable`, the filter, `MapSoftDeleteActions`, `SoftDeleteEndpoints.RequestsDeletedAsync`, `SoftDeleteOperations<TContext>`, the purge job. The sample's `notes` module is the hand-written reference.
- A generated store reads through `EolentDbContext`, so `context.Deleted<T>()` is available to it. `SoftDeleteOperations<TContext>` is registered only for the application's own context type, and a module does not know that type.
- A `ref=` field is checked through the target's `I<Target>Lookup` (the target's service, which reads through the filter): a deleted target is "not found" with no new code, which is the rule of spec section 3 (a new reference to a deleted record is refused). Nothing pins it yet.

## Decisions (to be confirmed by the review of this plan)

1. **Soft is what `--delete` writes.** An entity that has a delete operation is soft-deletable unless `--hard-delete` is given (UD4). `--hard-delete` without `--delete` is refused (it would mean nothing). An entity with no delete operation keeps none and none of the machinery. It gets a delete only by a hand-written one (the generator has no command that adds a delete to an existing entity), and `entity soft-delete` then converts that delete (decision 4): the command never adds a delete operation itself.
2. **No second implementation of restore and purge.** The generated endpoints call `SoftDeleteOperations<EolentDbContext>`; `AddEolentData` registers it for the base type next to the application's own (`TryAddScoped<SoftDeleteOperations<EolentDbContext>>()` beside the existing line for `TContext`, the same scoped context), so the module needs no knowledge of the application's context.
3. **Permissions** `<Module>.<Plural>.Restore` and `.Purge` are generated beside the delete permission (a `--delete-permission` name changes the Delete one only), declared in the manifest, and the administrator holds them like the others.
4. **`entity soft-delete <Module> <Entity>`** converts the delete of an entity that exists, the generated one or a hand-written one that has the same pieces (`DELETE`, the service's `DeleteAsync`, the store's `Remove`). It refuses an entity without a delete operation (it says: write the delete first, then run this), one that is already soft, and a hand-written change it cannot find (it names the line to change). It prints first the sentence of the plan: "from now on a delete keeps the row", then makes the edits idempotent like the other commands (`skipped` when done). It adds the migration step to the report (`eolent migrations add SoftDelete<Entity>`: three columns, default false).

## A breaking change, and its path

`entity add --delete` has written a hard delete until now. After G1 it writes a soft one: the entity gets the `ISoftDeletable` columns, the `Restore` and `Purge` permissions and operations, and a migration with three new columns. A script, a template or a test that expects `DELETE` to remove the row, or that lists the generated permissions, sees different output. The path for such a caller is `--hard-delete` (the old output, byte for byte, which a test pins), and the release notes of the version that ships G1 say so. The tool is alpha, so no deprecation period is planned.

## What is generated for a soft entity

- **Domain**: the class implements `ISoftDeletable` (`IsDeleted`, `DeletedAt`, `DeletedBy`).
- **Infrastructure**: the model config (an index on tenant and `IsDeleted`; the plain unique indexes stay, a deleted record keeps its key), the store's `ListDeletedAsync` and `GetDeletedAsync` through `context.Deleted<T>()`, and `Remove` unchanged (the data layer turns it into the flag).
- **Application**: the service's deleted list (`ListDeletedAsync`, `CountDeletedAsync`). Restore and purge are not service methods: the endpoints call `SoftDeleteOperations<EolentDbContext>` directly, as decision 2 says (404 for a record that is not deleted), and the Application layer needs no Kernel.Data reference. (Built so in G1; the plan first listed them on the service.)
- **Api**: `MapSoftDeleteActions` (`<module><Plural>Restore` and `Purge`), `filter[deleted]` through `SoftDeleteEndpoints.DeletedFilter` and `RequestsDeletedAsync`, `deletedAt` and `deletedBy` in the response of a deleted record. The `DELETE` handler is unchanged.
- **Manifest**: `softDelete: true`, the two permissions, the two operations (generated by the existing `--manifests=update` step).
- **Web definition** (`entities/<Entity>.json`): `softDelete: true`, so DL5 can add the screens; `--ui` itself changes in DL5, not here. Until DL5 a generated Remove button soft-deletes (the row is kept, nothing is lost) and the restore and purge exist in the API only. DL3 and DL5 are released together (UD2 and the benefits plan treat undo as one benefit), so no release has the new default without the screens' wording.
- **Tests**: the use-case tests (restore, purge, a restore of a live record is 404), the store tests (a deleted row is not listed or found, is listed as deleted, restore brings it back, purge removes it) and the API tests (delete, 404, deleted list 403 without Restore or Purge, restore, purge), one for a `ref=` to a deleted target (422), and one that resolves `SoftDeleteOperations<EolentDbContext>` from a host with a real application context and restores through it (so the base-type registration is tested, not found at request time).
- **Files**: `--attachments` and `attachments add` need nothing: the files of a deleted record are hidden by the record (DL2 item 8). A test of the generated application pins it.

## The command line and MCP

`entity add` gets `--hard-delete`; `entity soft-delete` is new (`CliApp` usage text, `Args` checks, `--json` and `--dry-run` like the others); the MCP tools `add_entity` (a `hardDelete` parameter; the tool list is the hub's contract `spec/tooling/tools.v1.json`, so that change goes into the hub first and its own small pull request here follows, not G1) and a new `soft_delete_entity`, with their descriptions; the doc index and `llms.txt` of the template mention restore, purge and `filter[deleted]`. `module add` makes its first entity without a delete, as today, so it has no flag.

## Pull requests

| PR | Content | Tests |
|---|---|---|
| **G1 generator** | decisions 1 to 3: the entity definition (`SoftDelete`), the generated files and snippets above, the registration of `SoftDeleteOperations<EolentDbContext>` in `AddEolentData`, `--hard-delete`, web definition flag, the MCP parameter | `GeneratorOutputTests` for a soft and a hard entity (formatting, the manifest check), the generated tests run on a generated module in CI (`template` job), the check script generates an application with a soft entity and runs its tests |
| **G2 existing entity** | decision 4: `entity soft-delete` and its MCP tool, the sentence, the report, AGENTS.md and the doc index | the command on a generated hard entity then the same tests as G1 pass; refusals; a second run changes nothing |

Each is merged when green before the next starts. A generated application with a soft entity is built and its tests run on PostgreSQL by the existing generator checks; the proof that the whole thing works from a person's point of view is DL6.

## Risks

- A generated module's tests build the store on the in-memory provider. The `SoftDelete` filter comes from a model convention of `EolentDbContext`, which the in-memory provider applies too, but G1 checks that first (a test of the store that finds a deleted row would be wrong) before the generated tests are written.
- `entity soft-delete` edits files the builder may have changed by hand. It checks each anchor and stops with the line to change, never guesses.
- A module that removes a row and adds another with the same key in one save now fails on the unique index (DL2 risk); the generator does not write such code.

## Not in this plan

The Undo message, the Deleted filter and the Restore and Purge buttons of the screens (DL5, `eolent-react` and the web definition's consumers), the Kotlin generator (DL4), the plugin's question "should deletes be undoable?" (DL6).
