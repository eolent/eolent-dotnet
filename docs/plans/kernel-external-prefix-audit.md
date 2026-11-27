# Plan: audit recording and the manifest check for modules that do not use the `Eolent.` namespace

Status: implemented 2026-11-27 (this plan's recommendation: options 1 and 4). A change to the kernel (`Eolent.Kernel`, `Eolent.Kernel.Data`).

## Problem

Two places in the data layer decide which manifest entity a CLR type belongs to by its **namespace**, and both hard-code the prefix `Eolent.`:

- `AuditChangeRecorder.Find` (`src/Eolent.Kernel.Data/AuditChangeRecorder.cs`): the prefix is `"Eolent." + PascalModule(manifest.Name) + "."`. A type outside that namespace is "an entity of no manifest" and is **not audited**.
- `ManifestTenancy.Check` (`src/Eolent.Kernel.Data/EolentDbContext.cs`): the same prefix. A type outside it is skipped, so the check that an entity's `ITenantScoped` agrees with its manifest `tenancy` does not run.

A module of an application of your own (`eolent-module --prefix Acme --external true`, the documented way to add a module outside this repository) has the namespaces `Acme.<Module>.Domain`, so for it **audit recording and the manifest/model check are silently off**. Nothing fails, nothing warns: the application builds, its tests pass, and its audit log is empty of changes. Tenant isolation itself is not affected: `TenantModelConvention` (`src/Eolent.Kernel.Data/EolentDbContext.cs:383`) selects its entities by `typeof(ITenantScoped).IsAssignableFrom(e.ClrType)` (line 387) and sets the query filter on them (line 399), with no reference to a namespace or a manifest.

### Evidence

A scratch application was generated from the `eolent-saas` template (prefix `Conduit`), with a module added by `eolent module add Conduit --entity Account` and an entity added by `eolent entity add Member`, so the entity is `Conduit.Conduit.Domain.Member`. The manifest says `"auditing": true` (the default) and `AddEolentAudit()` is called. The host registers members through `IUnitOfWork.CommitAsync`.

| Step | Observation |
|---|---|
| 7 members created through the unit of work | `conduit_members` has 7 rows |
| Audit log after that | `eolent_audit_entries` has 4 rows, the two inspected being `kind: read, outcome: denied` entries (refused attempts of the same test run), and **none has `kind: create`** (the dump of the whole table was searched) |
| Test `Audit_records_the_creation_of_a_member_…` (asserts a `create` entry for `Conduit.Member` with `/passwordHash` redacted) | fails: `"kind":"create"` not found |
| The same code with the entity classes moved to the namespace `Eolent.Conduit.Domain` (nothing else changed) | the test passes; the entry is `{"kind":"create","resource":{"type":"Conduit.Member",…},"changes":[…,{"path":"/passwordHash","redacted":true},…]}` |

The sample in this repository (`Eolent.Widgets.*`) and every in-repository module use the `Eolent.` prefix, which is why no existing test shows it.

## Definition: the module root

The **module root** of an installed module is the namespace of its `EolentModule` class with the last segment removed, plus a trailing dot, **but only when that last segment is one of the five layer names** `Domain`, `Application`, `Contracts`, `Infrastructure`, `Api` (in practice `Api`, where the module class lives) **and at least two segments remain** (`<Prefix>.<Module>`; `Acme.Api` would give the root `Acme.`, a prefix of the whole application, so it gives none): for `Acme.Billing.Api.BillingModule` it is `Acme.Billing.`, for `Eolent.Parties.Api.PartiesModule` it is `Eolent.Parties.`. A module class in any other namespace shape has **no derived root** (nothing is guessed), and only the legacy root applies to it. The premise is the layout of the projects of a module, `<Prefix>.<Module>.<Layer>`: ADR 0004 fixes it for the `Eolent` prefix (`Eolent.<Module>.Api`), and the `eolent-module` template and the `Eolent.Architecture` package apply the same pattern with another `--prefix`, which is what makes it hold for an application's own modules. The **legacy root** is today's `"Eolent." + PascalModule(name) + "."` (AGENTS.md, section "Data layer (D6)": "matched by class name inside `Eolent.<Module>.*`"). A type **belongs to the module** whose root (derived or legacy) is a prefix of its namespace; when several roots are prefixes (a prefix that itself contains a dot, such as `Acme.Billing` for a module `invoices` next to a module `billing`), the longest wins. Everything below uses this definition.

## Options

1. **Derive the module root instead of assuming `Eolent.`** (the definition above). The module instances are known when the catalog is built (`ModuleCatalog.Build` receives them) but `IModuleCatalog` exposes only `Manifests` and `Find`, so the catalog records each module's root at build time and exposes it through one new member, `IModuleCatalog.RootOf(string moduleName)`, a default interface member that returns the legacy root so other implementations keep compiling. Pros: no new concept or declaration in the module, works for every module made from the template. Cons: it relies on the layer naming of ADR 0004; a module that does not follow it has no derived root, which is why option 4 is added.
2. **An explicit marker on the entity** (an attribute naming the module, or a `Module` property on an interface). Pros: independent of naming. Cons: every entity, including generated ones, carries it; a forgotten marker is again a silent skip.
3. **A configured prefix** (`AddEolentData(o => o.ModuleNamespacePrefix = "Acme")`). Pros: one line. Cons: one more setting that the template must always write and that is forgotten silently; several prefixes in one application (own modules and Eolent modules) need a list.
4. **Make the skip loud** (an addition to any of 1 to 3, not an alternative), **limited to the module's own assemblies**. When a class in an assembly of an installed module (an assembly whose name starts with the module root without its trailing dot, for example `Acme.Billing.Domain`) has the **name** of an entity of that module's manifest but does not belong to the module (the definition above), the model fails to build with a message that names the class and the manifest. A class that belongs to an installed module by the definition (including a class of a nested module such as `Acme.Billing.Invoices.Domain.X`, whose assembly name also starts with the root of `billing`) is never refused: only a class that belongs to **no** installed module is a candidate. A class of the application's own (`MyShop.Domain.Account`, in an assembly that is not one of the module's) is never looked at, even if a module has an entity of that name: the module root decides, the class name alone never does. Two manifests can both have an entity called `Account`; the match is by module root, so each class belongs to the module whose root matches it by the definition above, and a class under no root belongs to none. Pros: a module class in a wrong namespace can no longer be skipped silently, and no unrelated class can be refused. Cons: a hand-made module whose assemblies do not follow ADR 0004 naming is not covered by the loud check (it is still not audited; its authors read the AGENTS.md sentence).

## Recommendation

Option 1 plus option 4. The module root is the one defined above, **and the legacy `Eolent.<Module>.` root still counts**, so no module that is matched today stops being matched (the longest-root rule only chooses between roots; it never removes one). Both `AuditChangeRecorder.Find` and `ManifestTenancy.Check` use one shared function (`ModuleNamespaces`, in `Eolent.Kernel`), so the two cannot drift apart again. Option 4 turns a module's own class in a wrong namespace into a startup error instead of a missing audit trail, and leaves the application's own classes alone.

The first start after the upgrade logs one line per module whose entities are now audited and checked (module name, root), so the change is visible in the application's own log. Behaviour change to state in the release notes: a module that was silently unaudited starts to be audited, and a model that disagrees with its manifest (`tenancy` vs `ITenantScoped`) starts to be refused at startup. Both are the documented behaviour; they were not applied.

**Upgrading an application that has such a module.** Audit entries start with the first save after the upgrade; there is no backfill, and changes made before it are not in the log. A model that disagrees with its manifest fails at the first start, naming the class and the manifest, so the application finds out in its own start-up (a staging start or the test run that builds the model), not in production traffic; the fix is in the class: the application's own (`ITenantScoped` or the manifest `tenancy`), or, for a module the application does not own (a published package), in that module, so the report goes to its publisher. A package made from the template follows the layout and is matched; one that does not is not covered by the loud check and, as today, not audited. There is no switch for the application to silence a refusal, because a module whose model contradicts its own manifest is not safe to run. Nothing else changes for it; there is no switch to turn the new behaviour off, because the old behaviour was the defect.

## Tests that would prove it

- `AuditChangeRecorderTests`: an entity in a namespace `Acme.Billing.Domain` with a manifest `billing` produces a `create`, `update` and `delete` entry (today: none); an `Eolent.*` entity behaves as before; a class of the same name in an **unrelated assembly and namespace** (the application's own `MyShop.Domain.Account`) is not audited and is not refused.
- Nested roots: modules `billing` (root `Acme.Billing.`) and `invoices` (installed with a prefix that makes its root `Acme.Billing.Invoices.`): an entity in `Acme.Billing.Invoices.Domain` resolves to `invoices`, one in `Acme.Billing.Domain` to `billing`; an `Eolent.Parties.Domain` entity still resolves through the legacy root when the module class's own namespace is not derivable (the fallback).
- `ManifestTenancyTests`: an `Acme.Billing.Domain` entity that is `tenantScoped` in the manifest and does not implement `ITenantScoped` is reported (today: skipped).
- Option 4: a class in the module's own assembly, named like a manifest entity of that module but outside the module root, fails the model with the message that names both; the same class name in the application's assembly does not; two modules with an entity of the same name each get their own class by root, and a namespace under two roots goes to the longer one.
- The shared data contract (`tests/Shared/DataContract`) runs the audit case with an external-prefix entity on PostgreSQL and SQL Server.
- `build/check-templates-external.sh` (job `templates-external`) gains a step that creates a row of the generated module through the host's unit of work and finds its `create` entry in the audit store, so the template and the kernel cannot drift apart again.

## What it affects

`Eolent.Kernel.Data` (the two functions and one new shared helper), `Eolent.Kernel` (the helper), the AGENTS.md sentences that say "matched by class name inside `Eolent.<Module>.*`", the template check above. No change to the specification, the manifest schema, the templates or any public API.
