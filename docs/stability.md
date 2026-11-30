# Stability and upgrades

What you can rely on when you build on Eolent, and what a new version may do to your application. **Status: proposed.** [ADR 0004](https://github.com/eolent/eolent/blob/main/docs/adr/0004-naming-and-versioning-conventions.md) fixes the version numbers and the rule for removing a public extension point after 1.0; the rest of this page is a proposal for the maintainer to adjust, and every promise that is not in an ADR yet says **proposed**. Until a promise is accepted, read it as intent.

## 1. What a version number means

| Version | Promise |
|---|---|
| `0.x.y-alpha.N` (now) | Anything may change in any release. Every breaking change is **recorded** (the changelog, and upgrade notes for a change that needs work from you: [template](upgrade-notes-template.md)). No promise of notice. |
| `0.x.y-beta.N`, `-rc.N` (proposed) | The surface of section 2 that is marked *stable at 1.0* is frozen except for fixes; a change to it needs a reason in the release notes. |
| `0.x.y` (proposed) | As beta, for the surfaces marked *stable at 1.0*; the others may still change, with notes. |
| `1.0.0` and later (ADR 0004) | Semantic Versioning for the surfaces of section 2 marked *stable at 1.0*: a breaking change needs a new major version, and a public extension point is **removed only after it was deprecated for at least one minor release**, with a message that names the replacement. |

All `Eolent.*` packages share one version (ADR 0004, lockstep), and so do all `@eolent/*` packages; the two sets have versions of their own. A release of one repository does not force a release of the other: the web kit and the backend meet at the HTTP contract of section 2, whose version is the specification's, not the packages'. Each release states which specification version it conforms to (ADR 0004; *proposed*: in the release notes, in the package README and in `GET /openapi/v1.json` as `info.x-eolent-spec`).

## 2. The surfaces, and how far each is stable

*Stable at 1.0* means: from 1.0, SemVer and the deprecation rule apply. *Internal* means: no promise, ever; do not build on it. Before 1.0 every row may change, with a record. **Every cell of the "At 1.0" column is a proposal**, except where it rests on an ADR (ADR 0004 for the names, the deprecation rule and the versions; ADR 0007 for the manifest): a cell that says *stable at 1.0* is what the maintainer is asked to confirm, not what has been promised.

| Surface | What it is | Where it is defined | At 1.0 (*proposed*) | Before 1.0 |
|---|---|---|---|---|
| **The HTTP contract** | paths, the OpenAPI profile, the paging, `Idempotency-Key`, `ETag`/`If-Match`, the problem-details error format and its **error codes**, the headers | the hub's `spec/` (`api-conventions.md`, `error-format.md`, `tenancy.md`) | stable at 1.0; an error **code** is never reused for another meaning | spec `0.x` changes are recorded in `spec/README.md`'s changelog (an ADR when significant) |
| **The module manifest** | `module.json`, its schema, `manifestVersion` | `spec/module.schema.json`, ADR 0007 | stable at 1.0 (its version is `MAJOR.MINOR`, not SemVer) | `0.2` today; a new `0.x` is a recorded break |
| **Package, project, namespace and module names** | `Eolent.<Module>` and its layer packages `Eolent.<Module>.<Layer>`, `@eolent/<name>`, the module name in the manifest, the five layer projects of a module | ADR 0004 | stable at 1.0: a rename is a breaking change | recorded |
| **Permission, feature, setting and event names** | the names a module declares, as seen by roles, clients and subscribers | ADR 0004; each module's manifest | stable at 1.0: renaming one is a breaking change, because roles and subscribers hold the old name | recorded |
| **The event envelope** | the CloudEvents profile, delivery rules, the outbox contract | `spec/events.md` | stable at 1.0 | recorded |
| **The audit entry** | its schema and the rules for reading the log | `spec/audit.md`, `spec/audit-entry.schema.json` | stable at 1.0 | recorded |
| **Localization files** | the ICU message files, culture fallback, the `llms.txt` of a module | `spec/localization.md` | stable at 1.0 | recorded |
| **The kernel's public API** (C#) | the types a module author or an application uses: `Eolent.Kernel*`: `ITenantScoped`, `IVersioned`, `IModuleModel`, `IUnitOfWork`, `IOutbox`, `EolentOperation` and its attributes, `ISequenceAdmin` and `IRequiresNumber`, `IIdGenerator`, `IUnitOfWork.ExecuteSerializableAsync`, the permission and authorization API, `AuditIgnore`, the error types | the XML documentation of the packages | stable at 1.0 for a type or member that is public **and** documented; an undocumented public member is internal | recorded; there is **no automatic check** of the public API yet (*proposed*: an API compatibility check in CI from the first beta) |
| **Module contracts** | the `Eolent.<Module>.Contracts` projects: lookups (`I<Entity>Lookup`), published events, shared records | ADR 0009; the module's `AGENTS.md` | stable at 1.0: other modules (yours) depend on them | recorded |
| **The database schema of the platform modules** | the tables of Identity, Tenants, Audit and the outbox | the module models, **your** migrations | **not a surface** (see section 3): the schema may change in any release, and the release notes say whether you need a new migration | same |
| **The command line and its reports** | `eolent` commands, their options, the `--json` report fields, exit codes, the MCP server's tool names | `eolent --help`, `docs/plans/cli-entity-add.md` | stable at 1.0: an option is removed only after a deprecation; new fields may appear in a report | recorded |
| **The templates and what they generate** | `eolent-saas`, `eolent-module`, `eolent-web` and the code `eolent new`, `module add`, `entity add` write | the templates | **not a surface**: the generated code is *yours* (section 4); a release lists what changed in the output | recorded in the notes |
| **The web kit** (TypeScript) | the exports of `@eolent/core`, `shell`, `ui`, `api-client`, and of the platform screens `identity`, `tenants`, `audit` (`<name>Module()`, `<name>Messages`, the client provider) that are documented | the `eolent-react` repository | stable at 1.0 for documented exports; the typed client is generated from the host's OpenAPI description, so it follows the HTTP contract | recorded |
| **The deployment surface** | the service names and settings of `deploy/compose.yaml`, the keys of `.env`, the arguments of `backup.sh`, `restore.sh` and `restore-drill.sh`, the format of the backup archive, the `--migrate` switch of the host, the health endpoints and the readiness reasons | `DEPLOYMENT.md` of the template | stable at 1.0: an upgrade must not make a working `.env` or an existing backup unusable | recorded |
| **The conformance suite** | what a backend must pass | the hub's `conformance/` | stable at 1.0 per specification version: a suite for spec `1.0` does not get stricter inside `1.x` | the hub commit is pinned in each repository (`build/hub-ref.txt`); moving it is a deliberate change |
| **The reference identity provider** | `deploy/reference-idp` | its README | **not a surface**: local use only, it changes with ZITADEL | |

If something is not in this table, it is internal.

## 3. What an upgrade can ask of you

You own your application's migrations ([`data-layer.md`](data-layer.md)): the platform's tables are part of **your** model, so a release that changes one needs a migration that **you** create. Every release's notes (the [template](upgrade-notes-template.md) has a heading for it) say, in this order:

1. **Do I need a migration?** If yes, the command is `eolent migrations add UpgradeEolent010Alpha1 --provider postgresql` (or `--provider sqlserver` on SQL Server: the provider also decides the folder the migration is written to; the name is letters and digits only: the version without its dots and hyphens, as in `0.1.0-alpha.1`); review it before you apply it (a destructive operation is called out in the notes).
2. **Is the migration additive?** The deployment guide's rule for rollbacks applies (an additive migration can be left in place if you roll the host back; a destructive one cannot): the notes say which it is, and whether the release can run against the old schema while `migrate` is running.
3. **Do I need to change code or settings?** A renamed setting, a changed signature, a new required `.env` key.
4. **Do I need to change the web project?** The kit's package versions, a regenerated client (`eolent web sync`).
5. **What do I do with changes of the generated code?** Section 4.

What is true today: a migration is never applied outside Development unless you run `--migrate` (or your own tooling), and nothing in the packages writes into your repository except the commands you run. *Proposed* for every release: a migration that is not additive is called out in the notes; a release does not change your data in a way that only the old version can undo.

## 4. The code you generated is yours

`eolent new`, `module add` and `entity add` write ordinary source files into your repository; after that nothing links them to the template. A new version of the templates does not update them. For a change in the generated output that is worth having, the release notes name the files and the change, and (*proposed*) the way to see what the current generator would write is to run `eolent module add` and `eolent entity add` with the same definition in a scratch folder (not `--dry-run`, which only lists the steps) and diff the files against yours. The architecture tests and the manifest check (`--manifests=check`) in your repository keep telling you when the code and the packages disagree.

## 5. Deprecation (proposed, in force from 1.0, followed earlier where it costs nothing)

1. The change is announced in the release notes of the **first** release that deprecates, in the code (`[Obsolete("Use X.")]` in C#, `@deprecated Use X.` in TypeScript, `Deprecation` and `Sunset` response headers for an HTTP operation, a warning from the CLI), with the replacement named.
2. It stays for **at least one minor release** (ADR 0004).
3. It is removed in the release notes' *Breaking changes* of a major version (before 1.0: any release, recorded).
4. A security fix is not bound by 1–3: it may break in the patch release that fixes it, and says so.

## 6. Support (proposed)

Until 1.0 only the **latest** release is supported, and fixes go into it. From 1.0 the latest minor of the current major, and the previous minor for security fixes for 6 months. These numbers are a starting point; they are the maintainer's to set.

## 7. How a breaking change is made and told

1. The pull request has a line in `CHANGELOG.md` under *Breaking changes* (`CHANGELOG.md` exists from this page on, with an *Unreleased* section; a change of the specification also goes into the hub's `spec/README.md` changelog, with an ADR when significant, ADR 0004).
2. If it needs work from you, the pull request also has an upgrade note (the [template](upgrade-notes-template.md)), which becomes part of that release's notes.
3. The notes of a tag are the `CHANGELOG.md` section of that version plus the upgrade notes (*proposed*: a CI check that fails a pull request which changes a public surface without a `CHANGELOG.md` line; today a person reads the pull request).

## 8. Known limitations of the first alphas

As of 2026-11-30. These are known, not hidden; the release notes of each alpha say which are gone (a step of [releasing](releasing.md), "To release").

- **Conformance:** the hub's suite against a generated application: 40 pass, 0 fail, 9 skipped (the output that the conformance part of the [tutorial](tutorial-ticket-tracker.md) expects, which `build/check-tutorial.sh` checks in CI). Three skips are the fixed-tenant tests (the application has no fixed tenant, so it does not claim them); six need a host principal inside a tenant, a rule the specification has not settled.
- **Roles, grants and assignment together are administrator-equivalent, in the first alphas and until the rule below is implemented.** A user who may create roles, grant permissions to them and assign roles can make themselves an administrator. Whoever configures an application's roles (the application owner) should give those three permissions to administrators only. The rule that closes this (a grantor may give only what they hold) is proposed in [eolent/eolent#60](https://github.com/eolent/eolent/pull/60); it is not implemented yet, and the release notes of the alpha that implements it say so.
- **A tenant's existence can be observed without a token** on the operations that need none (a caller learns whether a tenant id or slug exists); the answer is the specification's, and a decision about it is open.
- **Background work:** the outbox is delivered by an in-process dispatcher and delivered rows are pruned, but there is no job scheduler yet.
- **Screens:** the platform has screens for identity, tenants and the audit log; there are none yet for settings, jobs and files. There is no documentation site yet: the documents are in the repositories.
- **Security review:** the first review was made by the maintainers' tooling, and its probes run in CI (`build/check-security-probes.sh`); an outside review has not happened.

## What this page does not decide

- The number of the first stable release, and what must be true before it (the gates are in the hub's release checklist).
- Long-term support, paid support, and what the commercial packages promise ([ADR 0003](https://github.com/eolent/eolent/blob/main/docs/adr/0003-free-and-commercial-boundary.md)).
- A promise about the web kit's browser support.

Each of these is the maintainer's. The sections marked *proposed* are meant to be edited, or struck out, in the pull request that accepts this page.
