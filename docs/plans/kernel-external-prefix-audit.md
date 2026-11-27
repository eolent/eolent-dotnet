# Plan: audit recording and the manifest check for modules that do not use the `Eolent.` namespace

Status: proposed 2026-11-27. A change to the kernel (`Eolent.Kernel.Data`); nothing here is implemented yet.

## Problem

Two places in the data layer decide which manifest entity a CLR type belongs to by its **namespace**, and both hard-code the prefix `Eolent.`:

- `AuditChangeRecorder.Find` (`src/Eolent.Kernel.Data/AuditChangeRecorder.cs`): the prefix is `"Eolent." + PascalModule(manifest.Name) + "."`. A type outside that namespace is "an entity of no manifest" and is **not audited**.
- `ManifestTenancy.Check` (`src/Eolent.Kernel.Data/EolentDbContext.cs`): the same prefix. A type outside it is skipped, so the check that an entity's `ITenantScoped` agrees with its manifest `tenancy` does not run.

A module of an application of your own (`eolent-module --prefix Acme --external true`, the documented way to add a module outside this repository) has the namespaces `Acme.<Module>.Domain`, so for it **audit recording and the manifest/model check are silently off**. Nothing fails, nothing warns: the application builds, its tests pass, and its audit log is empty of changes. Tenant isolation itself is not affected: `TenantModelConvention` isolates every `ITenantScoped` entity regardless of namespace.

### Evidence

A scratch application was generated from the `eolent-saas` template (prefix `Conduit`), with a module added by `eolent module add Conduit --entity Account` and an entity added by `eolent entity add Member`, so the entity is `Conduit.Conduit.Domain.Member`. The manifest says `"auditing": true` (the default) and `AddEolentAudit()` is called. The host registers members through `IUnitOfWork.CommitAsync`.

| Step | Observation |
|---|---|
| 7 members created through the unit of work | `conduit_members` has 7 rows |
| Audit log after that | `eolent_audit_entries` has 4 rows, the two inspected being `kind: read, outcome: denied` entries (refused attempts of the same test run), and **none has `kind: create`** (the dump of the whole table was searched) |
| Test `Audit_records_the_creation_of_a_member_…` (asserts a `create` entry for `Conduit.Member` with `/passwordHash` redacted) | fails: `"kind":"create"` not found |
| The same code with the entity classes moved to the namespace `Eolent.Conduit.Domain` (nothing else changed) | the test passes; the entry is `{"kind":"create","resource":{"type":"Conduit.Member",…},"changes":[…,{"path":"/passwordHash","redacted":true},…]}` |

The sample in this repository (`Eolent.Widgets.*`) and every in-repository module use the `Eolent.` prefix, which is why no existing test shows it.

## Options

1. **Derive the namespace root from the module instead of assuming it.** `EolentModule` is a class in the module's `Api` project (`<Prefix>.<Module>.Api`, ADR 0004), so its namespace gives the module root `<Prefix>.<Module>.`; the catalog already holds the module instance behind each manifest. An entity belongs to the manifest whose module root is a prefix of the type's namespace. Pros: no new concept, no new declaration, works for every module made from the template, keeps today's behaviour for `Eolent.*`. Cons: it relies on the layer naming of ADR 0004; a module whose `Api` namespace does not follow it (hand-made) is not matched, which is why option 4 is added.
2. **An explicit marker on the entity** (an attribute naming the module, or a `Module` property on an interface). Pros: independent of naming. Cons: every entity, including generated ones, carries it; a forgotten marker is again a silent skip.
3. **A configured prefix** (`AddEolentData(o => o.ModuleNamespacePrefix = "Acme")`). Pros: one line. Cons: one more setting that the template must always write and that is forgotten silently; several prefixes in one application (own modules and Eolent modules) need a list.
4. **Make the skip loud** (an addition to any of 1 to 3, not an alternative). When the model contains a class whose **name** equals an entity of exactly one installed manifest, but the namespace rule did not match it, the model fails to build with a message that names the class and the manifest. A class that matches no manifest name is still ignored (an entity of the application itself).

## Recommendation

Option 1 plus option 4. The module root comes from the module class's namespace (strip the trailing layer segment `.Api`); both `AuditChangeRecorder.Find` and `ManifestTenancy.Check` use one shared function (`ModuleNamespaces`, in `Eolent.Kernel`), so the two cannot drift apart again. Option 4 turns every remaining mismatch into a startup error instead of a missing audit trail.

Behaviour change to state in the release notes: a module that was silently unaudited starts to be audited, and a model that disagrees with its manifest (`tenancy` vs `ITenantScoped`) starts to be refused at startup. Both are the documented behaviour; they were not applied.

## Tests that would prove it

- `AuditChangeRecorderTests`: an entity in a namespace `Acme.Billing.Domain` with a manifest `billing` produces a `create`, `update` and `delete` entry (today: none); an `Eolent.*` entity behaves as before; a class of the same name in an unrelated namespace is not audited and is not refused.
- `ManifestTenancyTests`: an `Acme.Billing.Domain` entity that is `tenantScoped` in the manifest and does not implement `ITenantScoped` is reported (today: skipped).
- Option 4: a class named like a manifest entity in a namespace that matches no installed module fails the model with the message that names both.
- The shared data contract (`tests/Shared/DataContract`) runs the audit case with an external-prefix entity on PostgreSQL and SQL Server.
- `build/check-templates-external.sh` (job `templates-external`) gains a step that creates a row of the generated module through the host's unit of work and finds its `create` entry in the audit store, so the template and the kernel cannot drift apart again.

## What it affects

`Eolent.Kernel.Data` (the two functions and one new shared helper), `Eolent.Kernel` (the helper), the AGENTS.md sentences that say "matched by class name inside `Eolent.<Module>.*`", the template check above. No change to the specification, the manifest schema, the templates or any public API.
