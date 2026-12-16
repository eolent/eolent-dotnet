# AGENTS.md: the ModuleName module

Guidance for AI coding agents (and humans) working on this module. Read the repository's root `AGENTS.md` first; this file only adds what is specific to the module.

## What the module is

A module of an application on Eolent (ADR 0004 layout): a folder `src/AppPrefix.ModuleName/` with five layer projects (Domain, Contracts, Application, Infrastructure, Api) and the package project that references them, plus `tests/AppPrefix.ModuleName.Tests/`. Its first entity is `EntityName` (tenant-scoped, audited, versioned), with its operations under `/api/v1/entityplural`, declared in `EntityNameEndpoints`; `module.json` is the manifest (permissions, entities, operations) and `ModuleNameModule` registers the module's services. A module created with `--external true` (what `eolent module add` does outside the eolent-dotnet repository) has the application's own prefix, `AppPrefix`, and lives outside the `Eolent.` namespace; one created without it belongs to the eolent-dotnet repository and has the prefix `Eolent`.

Say here, in two sentences, what the module is for and who uses it. Link its PRD (`docs/prd/` in the hub) and its ERD (`docs/erd/`). **The PRD and the ERD come first; the code follows them.**

## Layout

| Project | Holds | May use |
|---|---|---|
| `AppPrefix.ModuleName.Domain` | entities and their rules | the kernel |
| `AppPrefix.ModuleName.Contracts` | what other modules may use: lookups and events | nothing |
| `AppPrefix.ModuleName.Application` | use cases, validators, store interfaces | Domain, Contracts, the kernel |
| `AppPrefix.ModuleName.Infrastructure` | the EF Core model and stores | Application, Domain, Contracts |
| `AppPrefix.ModuleName.Api` | `module.json`, `ModuleNameModule`, endpoints | Application, Infrastructure, Contracts |
| `AppPrefix.ModuleName` | the package that references the layers | |

Architecture tests (`tests/Eolent.Architecture.Tests`) and the banned-API analyzer fail a build that breaks these rules. Another module is used through its `Contracts` project only, and only if `module.json` lists it under `dependencies` (ADR 0009).

## How to add things (do it in this order)

1. **A property of an entity**: Domain (the property), Infrastructure (`EntityNameModel`: type, length, index), Application (the validator and the DTOs), Api (the response record and the endpoint). Update the PRD requirement and the ERD first.
2. **A new entity**: run `eolent entity add <Entity> --module ModuleName --field name:string:required ...` (MCP tool `add_entity`; it writes the files of all layers, the registration, the endpoint mapping, the permissions and the manifest, and runs the tests; `--dry-run` shows the steps; `--json` for an agent), then `eolent migrations add <Name>` (MCP tool `add_migration`). Do it by hand only for what the command cannot do (rules, events). A field that takes one of a fixed list the code relies on (a status) is `--field 'status:string:values=Open|InProgress|Closed:default=Open'`: the server refuses another code and a create without it takes the default. Renaming or removing such a value is a change of the code **and** of the rows: the same change carries a migration that updates the rows that hold the old code (or the rule keeps accepting it until they are gone); the command never does it. A list a tenant manages (a category, a priority) is an entity of its own with a reference to it instead. Every entity also gets API tests (`<Entity>ApiTests`) over the module's test host (`tests/AppPrefix.ModuleName.Tests/ModuleNameApiHost.cs`: the module in a real pipeline with two tenants, an administrator in each and a user with no grants): tenant B can neither read, list nor change a row of tenant A, a person without the permission is refused, and a reference to a row of another tenant is refused. The host is written once and is yours: register there what your handlers need (another module, a service of the host). The entity name in `module.json` must match the class name; a tenant-scoped entity must implement `ITenantScoped`.
3. **An operation**: declare it once with `EolentOperation` in `EntityNameEndpoints`, add its permission to `module.json`, then run the module's tests with `EOLENT_UPDATE_MANIFESTS=1` (they rewrite `operations`), build, and run them again. The rewrite reads the endpoints without loading the module's manifest, so it also repairs a `module.json` whose operations name a permission you removed. The test registers the services your handlers ask for in `Services(...)` (a service it does not know is taken for the request body and the test fails with a binding error), and an application that maps `MapEolentAccess("modulekey")` in its host maps it in this test too.
4. **An event**: add it to `module.json` (`events`, direction `publishes`, with `entity`), and create it through `IOutbox.Publish` inside the use case so it is saved with the change.
5. **A permission or feature**: only in `module.json`, with the module's PascalCase prefix; check it with `RequirePermission` on the endpoint. Errors, messages, settings: `docs/agents/module-manifest.md` at the root.
6. **A background job**: run `eolent job add ModuleName <Name> [--cron "<fields>" --time-zone <zone> --calendar workingDays:CZ] [--tenancy host]` (MCP tool `add_job`): it writes the job's class in the Application layer, registers it and adds it and its run permission to `module.json`. Write the work in the class through the module's services and the unit of work, safe to run again for the same occurrence (an interrupted attempt runs again); a `perTenant` job gets its tenant from the scheduler and never loops over tenants. The host needs the jobs module (`AddEolentJobs()`, `MapEolentJobs()`).

## Rules that are easy to break

- Never use `Guid.NewGuid()` for an entity or an event; use `IIdGenerator`.
- Never write `TenantId` yourself, and never use `IgnoreQueryFilters()` outside tests (the Infrastructure layer bans it).
- Never set `Version` yourself; the data layer does. A change endpoint must call `CheckIfMatch` before it looks at the body.
- Do not reference another module's tables, entities or Infrastructure. Use its `Contracts` lookups, and keep only its ids in your tables.
- A document that must not change after it is issued takes a snapshot of what it needs from other modules (ADR 0009, rule 4).
- The module ships no migrations: the application owns them (`docs/data-layer.md`).

## What the platform does for you (so you do not write it again)

- **Idempotency**: `.Idempotent()` on an endpoint makes the platform read the `Idempotency-Key`, replay the stored response for a repeat, and refuse a reused key with another body. The claim is saved in the same transaction as the work, which is why a use case must save through `IUnitOfWork.CommitAsync`: an idempotent endpoint whose use case saves any other way is not protected (the platform logs a warning).
- **Concurrency**: `.RequiresIfMatch()` and `.EmitsETag()` declare the contract; the endpoint calls `CheckIfMatch` and `SetETag`, the data layer sets `Version`.
- **Tenant isolation, audit and the outbox** come from the data layer and the unit of work.

## Tests

`dotnet test tests/AppPrefix.ModuleName.Tests`. Write the rules as tests of the use cases with the store replaced by a list in memory (see `EntityNameServiceTests`); add a test on a real database for anything the database enforces (unique indexes, constraints) in the data tests of the repository. Name each test after the PRD requirement it checks.

The store tests of the template run on the in-memory provider: they do not check how a query is translated or how the database compares text and ids. Text search (`Contains`) follows the database collation: on SQL Server it is usually case-insensitive and on PostgreSQL case-sensitive, so decide the rule you want and normalise in the store. The repository's data tests check the patterns the template uses (paging by sort value and id) on a real PostgreSQL and SQL Server (`KeysetPagingContract`); add a test there for any other query shape you introduce.
