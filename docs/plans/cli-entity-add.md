# Plan: `eolent entity add` (C2)

Status: proposed 2026-11-25. Item C2 of the implementation plan ("CLI: `entity add` scaffolding (entity + permission + endpoint + manifest + tests), readable output"). C1 (`eolent new`, `module add`, `migrations add|apply`) is built and merged; this plan adds the command that grows an existing module by one more entity.

## Why

`eolent module add Billing --entity Invoice` gives a module with one entity. A real module has several (Parties has four), and each one today is written by copying the first by hand: seven files in four projects, a manifest block, a model class, a registration line and an endpoint mapping. An agent (or a person) does that slowly and gets details wrong (a missing permission in `module.json`, an `If-Match` forgotten on the PATCH, a missing tenant index). The command does it in one step, from the same conventions the template already proves in CI, and prints what it did.

## The command

```bash
eolent entity add Customer --module Billing [--plural Customers] \
    [--field name:string:100:required] [--field email:string:200] [--field limit:decimal] [--field active:bool] [--field since:date] \
    [--host <Host.csproj>] [--json] [--dry-run]
```

- `<Entity>` is PascalCase and singular; `--plural` defaults to the entity plus `s` (as `module add`).
- `--module` names the module (the folder `src/<Prefix>.<Module>`; the prefix is read from the host project name as `module add` does). Inside a module folder it may be left out.
- `--field name:type[:length][:required]` repeats. Types in the first version: `string` (length required, default 100), `int`, `long`, `decimal`, `bool`, `date`, `datetime`, `guid`. A `string` or `guid` field with `:required` is not nullable; the others are nullable unless `:required`. The name is camelCase on the wire and PascalCase in code. An entity with no `--field` has `name` (string, 100, required), as the template's first entity does.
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
2. `<Module>Endpoints.cs` (`MapEolent<Module>`): one line `endpoints.Map<Entity>Operations();` before `return endpoints;`. The module's own endpoints file keeps no entity code after the first entity is moved out (see the template change below).
3. `module.json`: the entity block, four permissions (the group and Read, Create, Update, as the template), four operations. The CLI does not hand-write operations; it runs the module's test project with `EOLENT_UPDATE_MANIFESTS=1` (the mechanism the template already uses), so the manifest comes from the `EolentOperation` declarations and cannot disagree with them. A dry run lists this step without running it.
4. Nothing in the host: the module is already registered, and the model reaches the context through `IModuleModel`.

It does **not** create a migration. The report ends with the hint `eolent migrations add <Name>` (a migration belongs to the application and names a change, not an entity), and says so in `--json` as a `next` field.

## How the files are produced

The template engine of `dotnet new` cannot loop over a list of fields, so the CLI generates the files itself: text templates embedded in `Eolent.Cli` (`Templates/Entity/*.txt`) with `{{Name}}`-style placeholders and four small per-field fragments (property, validator rule, patch parsing, model configuration). The generator is plain C# with no new dependency.

To keep one source of truth, the first entity of `dotnet new eolent-module` stays a placeholder, and the CI job `template` gains a second step: it runs `eolent entity add Order --module Probe --field ...` in the generated probe module, then builds it, runs its tests (including the manifest and architecture tests) and the OpenAPI conformance check. If the template and the generator drift apart, that job fails. The template's own first entity is not rewritten to use the generator in this plan (see open question 1).

## Safety rules

- Refuses (exit 2) a name that is not PascalCase, a duplicate field name, a field name that clashes with `Id`, `TenantId`, `CreatedAt`, `UpdatedAt`, `Version`, an unknown type, a string field without a usable length.
- Never overwrites: if `<Entity>.cs` exists the whole command is `skipped` with "the entity already exists" (a changed definition is edited by hand, or by deleting the entity and adding it again); a half-done earlier run is completed because each file and each edit is checked on its own.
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
2. The generator with its approved-text tests and the command (`Eolent.Cli`), no CI change.
3. The CI `template` job step; the README of the CLI, the module author guide recipe ("add an entity") and `AGENTS.md` of the template point to the command.
4. A release note and the changeset of the CLI package.

## Open questions for David

1. Should `module add --entity` later use the same generator for the first entity, so the template holds only the module-level files? It removes the duplicated first-entity code in the template and one place to drift, at the cost of a bigger change to a template that is already in use. Recommendation: not now; revisit after C2 is merged and used once.
2. The first field types (`string`, `int`, `long`, `decimal`, `bool`, `date`, `datetime`, `guid`) and no references. Recommendation: as written; references wait for the first module that needs one in the same module.
3. Money: a `decimal` field is stored with the provider default precision unless given. Recommendation: `decimal` takes `:precision,scale` (for example `decimal:18,2`) and defaults to `18,4`; money-specific handling stays out of the scaffold.
