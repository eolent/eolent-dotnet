# Plan: `eolent entity add` (C2)

Status: proposed 2026-11-25. Item C2 of the implementation plan ("CLI: `entity add` scaffolding (entity + permission + endpoint + manifest + tests), readable output"). C1 (`eolent new`, `module add`, `migrations add|apply`) is built and merged; this plan adds the command that grows an existing module by one more entity.

## Why

`eolent module add Billing --entity Invoice` gives a module with one entity. A real module has several (Parties has four), and each one today is written by copying the first by hand: seven files in four projects, a manifest block, a model class, a registration line and an endpoint mapping. An agent (or a person) does that slowly and gets details wrong (a missing permission in `module.json`, an `If-Match` forgotten on the PATCH, a missing tenant index). The command does it in one step, from the same conventions the template already proves in CI, and prints what it did.

## The command

```bash
eolent entity add Customer --module Billing [--plural Customers] \
    [--field name:string:required] [--field email:string:200] [--field limit:decimal:precision=18,2] [--field active:bool] [--field since:date] \
    [--host <Host.csproj>] [--json] [--dry-run]
```

- `<Entity>` is PascalCase and singular; `--plural` defaults to the entity plus `s` (as `module add`).
- `--module` names the module (the folder `src/<Prefix>.<Module>`; the prefix is read from the host project name as `module add` does). Inside a module folder it may be left out.
- `--field name:type[:option]...` repeats. The text is split on `:`; the first segment is the name, the second the type, and every further segment is one option, in any order and each at most once: `required`; a bare whole number, or `len=N`, which is the length of a `string` (default 100 when absent, so `string:required` and `string:200` are both valid); `precision=P,S` for a `decimal` (default `18,4`; the comma is inside one segment, so it does not collide with the separator). An option that does not fit the type (a length on an `int`) is refused. Types in the first version: `string`, `int`, `long`, `decimal`, `bool`, `date`, `datetime`, `guid`. A field is nullable unless `required`. The name is camelCase on the wire and PascalCase in code. An entity with no `--field` has `name` (string, 100, required), as the template's first entity does.
- Same conventions as C1: every command takes `--json` (one report on stdout) and `--dry-run` (changes nothing, lists the steps); exit codes 0 done, 1 a step failed, 2 the command line is wrong; a step that is already done is `skipped`, so running it twice is harmless.

## What it creates (per entity, in the module `src/<Prefix>.<Module>/`)

| Project | File | Content |
|---|---|---|
| Domain | `<Entity>.cs` | `ITenantScoped`, `IVersioned`, `Id`, `TenantId`, the fields, `CreatedAt`, `Version` and `UpdatedAt` with `[AuditIgnore]` (as the template). |
| Application | `<Entity>Rules.cs` | `Create<Entity>` record, `Update<Entity>` class (merge patch: absent leaves alone), the two FluentValidation validators with the lengths and required rules from the fields. |
| Application | `<Entity>Store.cs` | `I<Entity>Store`, the page and position records for keyset paging. |
| Application | `<Entity>Service.cs` | `Create`, `Update`, `GetRequired`, `List`, `Count`, the lookup implementation, audit and idempotency as the template does. |
| Contracts | `<Entity>Lookup.cs` | `I<Entity>Lookup` and its summary record, so other modules reach the entity only through Contracts (ADR 0009). |
| Infrastructure | `<Entity>Store.cs` | `<Entity>Model : IModuleModel` (table `<module>_<plural>`, key, max lengths, required, the `(TenantId, CreatedAt)` index) and `Ef<Entity>Store`. |
| Api | `<Entity>Endpoints.cs` | the response and list records, `Map<Entity>Operations` with list, create (`Idempotent`), get (`EmitsETag`), patch (`RequiresIfMatch`, merge patch body parsed per field) and the declarations of `EolentOperation`/`EolentList`. |
| Tests | `<Entity>ServiceTests.cs`, `<Entity>StoreTests.cs` | the template's tests, with a valid create body built from the fields. |

## What it edits (idempotent text edits, as `HostWiring` does for the host)

1. `<Module>Module.cs`: `services.TryAddEnumerable(... IModuleModel, <Entity>Model)`, `TryAddScoped<I<Entity>Store, Ef<Entity>Store>()`, `TryAddScoped<<Entity>Service>()`, the lookup registration.
2. `<Module>Endpoints.cs` (`MapEolent<Module>`): one line `endpoints.Map<Entity>Operations();` before `return endpoints;`. This relies on the template change in step 2 of the order of work: the entity-level code of the template's first entity moves out of `<Module>Endpoints.cs` and `<Module>Store.cs` into `<Entity>Endpoints.cs` and `<Entity>Store.cs`, and `MapEolent<Module>` only calls `Map<Entity>Operations()`. This is a refactor of the files, the generated module behaves the same, and it is not the generator (open question 1).
3. `module.json`: the CLI edits the JSON itself for the entity block and the four permissions (the group and Read, Create, Update, as the template); `ManifestOperations.Update` rewrites only `operations`. The operations are not hand-written: after the edit the CLI (a) runs the module's test project with `EOLENT_UPDATE_MANIFESTS=1`, whose manifest test fails by design when it rewrote the file (its message asks for a build and a second run), so that failure is **not** read as an error; (b) runs `dotnet build` of the module; (c) runs the tests again without the variable, and only that second run decides: if it fails, the step fails and the report carries its output. A dry run lists the three steps without running them. The template's manifest test also changes (same step): its exact list of the first entity's four operation ids is removed, because a module with two entities declares eight; the check that the manifest equals the declarations (`ManifestOperations.Check`) stays, and the test asserts that the module declares at least one operation.
4. Nothing in the host: the module is already registered, and the model reaches the context through `IModuleModel`.

It does **not** create a migration. The report ends with the hint `eolent migrations add <Name>` (a migration belongs to the application and names a change, not an entity), and says so in `--json` as a `next` field.

## How the files are produced

The template engine of `dotnet new` cannot loop over a list of fields, so the CLI generates the files itself: text templates embedded in `Eolent.Cli` (`Templates/Entity/*.txt`) with `{{Name}}`-style placeholders and four small per-field fragments (property, validator rule, patch parsing, model configuration). The generator is plain C# with no new dependency.

To keep one source of truth, the first entity of `dotnet new eolent-module` stays a placeholder, and the CI job `template` gains a second step: it runs `eolent entity add Order --module Probe --field ...` in the generated probe module, then builds it, runs its tests (including the manifest and architecture tests) and the OpenAPI conformance check. If the template and the generator drift apart, that job fails. The template's own first entity is not rewritten to use the generator in this plan (see open question 1).

## Safety rules

- Refuses (exit 2) a name that is not PascalCase, a duplicate field name, a field name that clashes with `Id`, `TenantId`, `CreatedAt`, `UpdatedAt`, `Version`, an unknown type, a string field without a usable length.
- Never overwrites a file, and decides per file and per edit: a file that exists is `skipped` if its text equals what the current definition would generate; a file that exists and differs makes the command refuse (exit 1, nothing further written) with "the entity already exists with another definition" and the name of the file (a changed definition is edited by hand, or by deleting the entity and adding it again). Files that do not exist yet are created and edits not yet made are made, so a run that stopped half way is completed by running the same command again; the report then says `partial` for the entity until every file and edit is in place, and `done` after. Only when every file and edit is already present is the whole command `skipped` ("the entity already exists").
- Never touches files outside the module folder and the module's test project.
- `--dry-run` produces the full list of files and edits and writes nothing, so an agent can show the plan before it acts.

## Tests

- Unit tests of `Eolent.Cli.Tests` with the fake process runner (as C1): argument checking, field parsing, the generated text for a fixed definition (approved text files in the repository, so a change of the generator shows in the diff), the edits applied twice give the same text, `--dry-run` writes nothing, the JSON report shape.
- The CI job `template` (above) is the real test: generate, build, test.
- A generated entity with each field type creates and changes through the HTTP test helpers of `Eolent.Kernel.Testing` (create with `Idempotency-Key`, patch with `If-Match`, `412` on a stale version, a validation error for a missing required field), as the template's tests do for `name`.

## Out of scope (own plans later)

- References between entities (`--ref Customer` that makes a foreign key and a lookup call): needs the ADR 0009 rules for same-module references and for cross-module references; decided after the first real use. Until then a `guid` field holds the id.
- Computed fields, enums, child collections (lines), state machines: written by hand after the scaffold, as Invoicing's lines were.
- Removing or renaming an entity or a field.
- The MCP server (C4) wraps this command; it needs no change here because the report is JSON.

## Order of work

1. This plan merged (MD PR, ReviewBot sorted).
2. The template refactor (entity-level code of the first entity moves to `<Entity>Endpoints.cs` and `<Entity>Store.cs`; the manifest test no longer lists operation ids), checked by the existing `template` and `templates-external` jobs; then the generator with its approved-text tests and the command (`Eolent.Cli`).
3. The CI `template` job step; the README of the CLI, the module author guide recipe ("add an entity") and `AGENTS.md` of the template point to the command.
4. A release note and the changeset of the CLI package.

## Open questions for David

1. Should `module add --entity` later use the same generator for the first entity, so the template holds only the module-level files? It removes the duplicated first-entity code in the template and one place to drift, at the cost of a bigger change to a template that is already in use. Recommendation: not now; revisit after C2 is merged and used once. (Update 2026-11-27: `module add --field ...` writes the generator's files over the template's first entity when fields are given, so the first entity can have its fields in one step; without `--field` the template's own first entity stays.)
2. The first field types (`string`, `int`, `long`, `decimal`, `bool`, `date`, `datetime`, `guid`) and no references. Recommendation: as written; references wait for the first module that needs one in the same module.
3. Money: a `decimal` field is stored with the provider default precision unless given. Recommendation: `decimal` takes the option `precision=P,S` (for example `decimal:precision=18,2`) and defaults to `18,4`; money-specific handling stays out of the scaffold.

## Addendum 2026-11-28: `--delete`, and what the RealWorld build found (issue #112)

The RealWorld build (finding F4) wrote the delete operation of both its entities by hand: the endpoint, the `Delete` permission, the manifest rows and the use case. `eolent entity add <Entity> --module <Module> --delete` (tool `add_entity`, field `delete`) now writes them:

- `DELETE /api/v1/<plural>/{id}` (`<Module>.<Plural>.Delete`, `RequiresIfMatch`, 204), declared with `EolentOperation` like the others, so the manifest operations come from it;
- the permission `<Module>.<Plural>.Delete` under the entity's group, in `module.json`;
- `Remove` on the store (interface and EF implementation), `DeleteAsync` on the service, and one test of each (the fake store of the service tests has `Remove`; the store test removes a row and counts).

**The delete is a hard delete.** The generated entity is not `ISoftDeletable`, so `Remove` deletes the row at the commit. The kernel's audit recorder sees the deleted entry as it sees an added or a changed one and records a `delete` entry when the entity is audited by its manifest; the generator adds no audit or outbox step of its own, as it adds none for create and update. The generator has no soft-delete option; an application that must keep deleted rows writes that by hand, and the audit recorder already understands `ISoftDeletable` (a change of `IsDeleted` is recorded as a delete or a restore).

Without the flag the files are byte for byte what they were. The option is for `entity add`; the first entity of `module add` does not take it (add it with `entity add` on a module that has one, or in a later pull request).

Not done here, and why:

- **"Owned by the caller"** (the author field set from the caller and an ownership check on change and delete): the check says who may touch a row, which is a rule of the application (RealWorld: the author, or a moderator) and not a mechanical part. The plan keeps it as an open question: the generator could write the field and the check against a named permission (`--owner author:Moderate`), but the right shape is not clear from one application.
- **F1** (`eolent new` in the current folder) and **F5** (screens for an existing entity without repeating its fields) are separate changes of the CLI and stay open in the issue.
- **F2 and F3**: the length of a string is 1 to 4000, and the message now says so and says that there is no unbounded text type yet; a `text` type (no maximum in the validators and the model, an unbounded column) is not built.
