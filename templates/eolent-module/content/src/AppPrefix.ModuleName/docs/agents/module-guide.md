# The ModuleName module: the reference

The reference part of the module's [AGENTS.md](../../AGENTS.md), kept apart so that the guide stays short and leaves its room to the module's own rules. It is written by the `eolent-module` template and is the same for every module; `search_docs` finds it through the module's `llms.txt`.

## Layout

A module of an application on Eolent (ADR 0004 layout): five layer projects and the package project that references them, plus `tests/AppPrefix.ModuleName.Tests/`. A module created with `--external true` (what `eolent module add` does outside the eolent-dotnet repository) has the application's own prefix and lives outside the `Eolent.` namespace.

| Project | Holds | May use |
|---|---|---|
| `AppPrefix.ModuleName.Domain` | entities and their rules | the kernel |
| `AppPrefix.ModuleName.Contracts` | what other modules may use: lookups and events | nothing |
| `AppPrefix.ModuleName.Application` | use cases, validators, store interfaces | Domain, Contracts, the kernel |
| `AppPrefix.ModuleName.Infrastructure` | the EF Core model and stores | Application, Domain, Contracts |
| `AppPrefix.ModuleName.Api` | `module.json`, `ModuleNameModule`, endpoints | Application, Infrastructure, Contracts |
| `AppPrefix.ModuleName` | the package that references the layers | |

The architecture tests and the banned-API analyzer fail a build that breaks these rules. Another module is used through its `Contracts` project only, and only if `module.json` lists it under `dependencies` (ADR 0009).

## How to add things (in this order)

1. **A property of an entity**: Domain (the property), Infrastructure (`<Entity>Model`: type, length, index), Application (the validator and the requests), Api (the response record and the endpoint). Update the PRD and the ERD first.
2. **An entity**: `eolent entity add <Entity> --module ModuleName --field name:string:required ...` (MCP tool `add_entity`; `--dry-run` shows the steps, `--json` is for an agent), then `eolent migrations add <Name>` (`add_migration`). It writes every layer, the registration, the endpoints, the permissions, the manifest, the tests (`<Entity>ServiceTests` over the shared `Memory<Entity>Store`, `<Entity>StoreTests`, `<Entity>ApiTests` over the module's test host `ModuleNameApiHost`, which is written once and is yours) and runs them.
   - A field of a fixed list the code relies on (a status): `--field 'status:string:values=Open|InProgress|Closed:default=Open'`. Renaming or removing a value is a change of the code **and** of the rows (a migration that updates them).
   - A field that only the module writes (a status the module sets, a supplier's reference, the last error): the option `server` (`--field 'status:string:server:values=Pending|Confirmed:default=Pending'`, or `--server status`). It is in the answer and in no request, validator, sample body or form.
   - A number people call the record by (an order, a request): `--number Number`. The module gives every new record the next number of a gap-free series of the tenant (`000001`), no request holds it, it is unique per tenant and names the record in lists and pickers. A prefix or a year is yours to add in `AssignNumber` of the entity, before the first record; a series per year is a key of its own (`NumberSeries`).
   - A natural key, the key the other side names a row by: `--key supplierId`, and `--key-within productId` for a child whose key is unique only within its parent. The table gets a unique index on (tenant, [parent,] key) and the store `FindByKeyAsync` and `RemoveAsync`. With `--no-create --no-update` the entity is a **mirror**: a sync (a job or an action) writes it through the store, in one unit of work.
   - A list a tenant manages (a priority) is a lookup (`--lookup --row Low --row High`) that the entity refers to with `ref=<Lookup>`.
   - Files on every record (a signed contract, a photo): `--attachments`, or `eolent attachments add ModuleName <Entity>` (`add_attachments`) for an entity that exists. Who may read the record lists and downloads its files, who may update it adds and removes them. They go when the record is deleted through the unit of work; code of yours opens one with `IRecordFiles`, which checks the tenant and the record but no permission.
3. **An action on an entity**: `eolent action add ModuleName <Entity> <verb> [--request note:string,count:int] [--response entity|<Record>]` (`add_action`) writes `POST /api/v1/<plural>/{id}/actions/<verb>`, its request and answer, the permission `ModuleName.<Plural>.<Verb>`, the use case `<Entity><Verb>Action` to fill in, and a test with and without the permission. On the whole collection instead (`POST /api/v1/<plural>/actions/<verb>`, for example a sync): add `--collection` and `--response <Record>` (`collection: true`); the use case takes no row and answers the record.
4. **An operation by hand**: declare it once with `EolentOperation` on its endpoint, add its permission to `module.json`, run the module's tests with `EOLENT_UPDATE_MANIFESTS=1` (they rewrite `operations`), build, and run them again. The test registers what your handlers ask for in `Services(...)` (a service it does not know is taken for the request body).
5. **An event**: add it to `module.json` (`events`, direction `publishes`, with `entity`), and create it through `IOutbox.Publish` in the use case so it is saved with the change.
6. **A permission or feature**: only in `module.json`, with the module's PascalCase prefix; check it with `RequirePermission` on the endpoint. Errors, messages, settings: `docs/agents/module-manifest.md` at the application's root.
7. **A background job**: `eolent job add ModuleName <Name> [--cron "<fields>" --time-zone <zone> --calendar workingDays:CZ] [--tenancy host]` (`add_job`) writes the job (a loop over items that keeps going past a failure and fails the run at the end), its test, its registration, the manifest entry and its run permission, and the first time wires the jobs module into the host. The work is safe to run again for the same occurrence; a `perTenant` job never loops over tenants. With `--queue` it is a queued job instead, for work that follows a change (send this record, convert this file): the service adds an entry with `IJobEntries.Add(job, key)` before it saves, each entry is one run with that key, and a failed one is run again with the run permission.
8. **A client of an outside service**: `eolent client add ModuleName <Service>` (`add_client`, docs/integrations.md of Eolent). The client in Infrastructure lets a failed call's `OutgoingCallException` through; the use case in Application catches it (`using Eolent.Kernel.Outgoing;`, no reference to `Eolent.Kernel.Http`) and switches on `Kind`: `NoAnswer`, the other side may have done the work, so mark the record to check later; `Refused`, it did not.

## Rules that are easy to break

- Never use `Guid.NewGuid()` for an entity or an event; use `IIdGenerator`.
- Never write `TenantId` or `Version` yourself, and never use `IgnoreQueryFilters()` outside tests. A change endpoint calls `CheckIfMatch` before it looks at the body.
- Do not reference another module's tables, entities or Infrastructure; use its `Contracts` lookups and keep only its ids. A document that must not change after it is issued keeps a snapshot of what it needs (ADR 0009, rule 4).
- The module ships no migrations: the application owns them.
- The entity name in `module.json` matches the class name; a tenant-scoped entity implements `ITenantScoped`.

## What the platform does for you

- **Idempotency**: `.Idempotent()` on an endpoint reads the `Idempotency-Key`, replays the stored answer for a repeat and refuses a reused key with another body. The claim is saved with the work, so a use case saves through `IUnitOfWork.CommitAsync`.
- **Concurrency**: `.RequiresIfMatch()` and `.EmitsETag()` declare the contract; the endpoint calls `CheckIfMatch` and `SetETag`, the data layer sets `Version`.
- **Tenant isolation, audit and the outbox** come from the data layer and the unit of work.

## Tests

`dotnet test tests/AppPrefix.ModuleName.Tests`. Write the rules as tests of the use cases over the store in memory (`Memory<Entity>Store`: a query added to the store interface goes there once, or into a partial class beside it); a rule the database enforces (a unique index, a constraint) needs a test on a real database. The store tests run on the in-memory provider: they do not check how a query is translated, and text search follows the database's collation (case-sensitive on PostgreSQL), so normalise in the store.
