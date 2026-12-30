# AGENTS.md

Guidance for AI coding agents (and humans) working in this solution. It is an application built on [Eolent](https://github.com/eolent/eolent), the open-source modular framework for multi-tenant business applications. The specification, the architecture decisions (ADRs), and the product and data designs (PRDs and ERDs) of Eolent live in that repository; **when this code and the specification disagree, the specification wins.**

## Layout

```
AppPrefix.slnx                    the solution
Directory.Build.props             shared settings (warnings are errors: the layer rules are enforced through them)
Directory.Packages.props          every package version, only here; the Eolent packages share one version
src/AppPrefix.Host/               the host: wiring of modules, tenancy, authorization, data, audit, localization
src/AppPrefix.<Module>/           one folder per module, five layer projects each (added with the eolent-module template)
tests/AppPrefix.Architecture.Tests/   the architecture rules applied to this solution
```

## The `eolent` command line and its MCP server

`eolent module add`, `eolent entity add` and `eolent migrations add` (all with `--dry-run` and `--json`) do the scaffolding; do not copy files by hand. `.mcp.json` registers `eolent mcp`, the development-time MCP server, for agent clients that read it: tools to list the modules and manifests, search the documents, and run those commands. It starts the server with `dnx Eolent.Cli@<the Eolent version of this application> --yes mcp`, so no global tool is needed (the .NET SDK runs it) and the server matches the packages the application builds against; its `env` turns on NuGet's package signature check (`DOTNET_NUGET_SIGNATURE_VERIFICATION=true`), which is otherwise skipped on some platforms, for the download of the tool by `dnx`; the server does not pass the variable on to the programs it starts (restores, builds, tests), which run as they would from your shell. When you raise `EolentVersion` in `Directory.Packages.props`, raise the version in `.mcp.json` and `eolentVersion` in `eolent.json` with it (`eolent.json` at the root marks the stack, `dotnet`, and the Eolent version of this application for tools such as the Claude plugin). When the packages come from a local feed and that version is not on nuget.org, run `eolent mcp` from an installed tool instead. The tool beside each command:

| Command | MCP tool |
|---|---|
| `eolent new <Name> [--tenancy single\|multi] [--auth oidc\|own] [--here] [--web]` | `new_application` (`tenancy`, `auth`; `here`: make the application in the folder the server was started in, which may hold hidden files such as `.git` and the files of a repository (`README`, `LICENSE` and the like, not changed; an existing `README.md` is kept) and nothing else, instead of a subfolder named `<Name>`) |
| `eolent module add <Name> --entity <Entity> [--field ...] [--ui]` | `add_module` (`fields` for the first entity's fields) |
| `eolent entity add <Entity> --module <Module> [--field ...] [--ui]` | `add_entity` |
| `eolent import add --entity <Entity> --module <Module>` (import of rows; a new entity with `--ui` has it, or `--import`; not with `--no-import`) | `add_import` (`import` of `add_entity`, `add_module`) |
| `eolent attachments add <Module> <Entity>` (files on its records; `--attachments` for a new entity) | `add_attachments` (`attachments` of `add_entity`) |
| `eolent migrations add <Name>` | `add_migration` |
| `eolent migrations apply` | `apply_migrations`, **only** when the server is started with `eolent mcp --allow-database` (off by default: without it the tool is not in the list; ask the person to run the command) |
| `eolent web add` | `add_web_project` |
| `eolent web sync` | `sync_web_client` |

A guide that names a command means the tool beside it, with the same options (`dryRun` is `--dry-run`).

**The kernel's types** (`IGrantStore`, `MapEolentAccess`, `ConflictRetry`, `TenancyOptions.BuiltInTenantId`, `EolentPreconditions.RetriesOnConflict` ...) are documented too: `search_docs` with the type or member name finds the section of the API reference that the tool ships (`read_doc` returns it), from the version that is installed. The same text is the XML documentation beside each package's assembly (`~/.nuget/packages/eolent.<name>/<version>/lib/<framework>/*.xml`). The reference covers the kernel packages only (`Eolent.Kernel*` and `Eolent.Architecture`), not the module packages or the tool: a type that is not in the results may still exist outside them or need a shorter query, so try the bare type name once before concluding that it is absent, and never write a replacement for a kernel type before that.

**The web kit** (`AuthSession`, `createClientFor`, `parseError`, `useChange`, `useAsk` ... of the `@eolent/*` packages) is documented the same way once the web project's packages are installed (`npm install` in `web/`): `search_docs` with the name finds the section of that package's `README.md` (`read_doc` returns it; the paths are `eolent-docs/kit/<package>.md`). Without the packages installed there is nothing to search, so install them first; the `.d.ts` files in `node_modules/@eolent/*` are the exact signatures.

## Add a module

```bash
dotnet new install Eolent.Templates
dotnet new eolent-module -n Billing --entity Invoice --plural Invoices --prefix AppPrefix --external true
dotnet restore
```

(`eolent module add Billing --entity Invoice --field name:string:required --field total:decimal` does all of this, wires the host and gives the first entity its fields; the MCP tool is `add_module`. `--external true` means a module with the application's own prefix, outside the `Eolent.` namespace: its projects are `AppPrefix.Billing.*` and use the Eolent packages. Without it the module is one of the eolent-dotnet repository itself, with the prefix `Eolent`.)

It creates `src/AppPrefix.Billing/` and `tests/AppPrefix.Billing.Tests/` and adds them to the solution. Then: reference `AppPrefix.Billing` from `src/AppPrefix.Host`, add `using AppPrefix.Billing.Api;`, `modules.AddModule(new BillingModule());` and `app.MapEolentBilling();` to `Program.cs` where it says so, and read the module's own `AGENTS.md`. Commit the `packages.lock.json` files that the restore creates.

Keep a module's own text in its `AGENTS.md` (outside the block the tool writes, at most 2 KiB) within 8 KiB and this file within 22 KiB: some agents (OpenAI Codex) read at most 32 KiB of `AGENTS.md` files together and silently drop the rest. **The file as generated is at most 18 KiB, so at least 4 KiB of the 22 are for your own rules** (the template's CI fails a version that leaves less); put them where an agent reads them first, and a longer reference part into `docs/agents/` beside this guide, named from it and listed in its `llms.txt`.

Write the PRD and the ERD of a module before its code (the hub's `docs/prd/` and `docs/erd/` show how) and name tests after the PRD requirement they check.

## Data from the application this one replaces

`eolent db import` describes the old database; `eolent load add` makes `src/<App>.Load` and `load/mapping.json`, and lists what it could not fill in; `eolent load plan` shows what a run would do and writes nothing. Do not write a script that inserts rows: the load goes through the modules' creates and checks the result. Never commit `load/load-key.env`, `users.csv`, `merge.csv` or `report/`; pass `--confirm` or `--confirm-changes` only with the consent of the owner of the data. See `docs/load.md` of eolent-dotnet.

## Health, logs and telemetry

`/health/live` (the process answers) and `/health/ready` (the database answers and no migration is pending) need no token and show only a status and reason codes. In Production the console logs JSON (`appsettings.Production.json`) and every line written during a request carries its `TraceId`, the one the problem details quote. Telemetry is off until `OTEL_EXPORTER_OTLP_ENDPOINT` is set (then traces and metrics of requests, outgoing HTTP calls and the database are exported over OTLP; `OTEL_SERVICE_NAME` renames the service).

## Database, migrations and the image

The application owns its migrations. `eolent migrations add Initial` (MCP tool `add_migration`, name `Initial`) writes the first one (it needs the `dotnet-ef` tool; `Microsoft.EntityFrameworkCore.Design` is a design-time reference of the host and the files it writes are generated code to the analyzers); commit them and the `packages.lock.json` files. `eolent migrations apply` (MCP tool `apply_migrations`, only with `eolent mcp --allow-database`) or `dotnet run --project src/AppPrefix.Host -- --migrate` applies them and exits (0 when the schema is current, 1 with the reason). In Development the host applies the migrations itself as soon as there is one and builds the tables from the model while there is none: **a database that the model made cannot be migrated**, drop it once after adding the first migration. The `Dockerfile` builds the image (`docker build -t eolent-app-slug-host .`; unprivileged user, port 8080, Production). `deploy/compose.yaml` runs the application on one machine (`postgres`, `migrate`, `host` and `caddy`, the only public service), and `deploy/` has the backup, restore and restore-drill scripts. The step by step guide is [DEPLOYMENT.md](DEPLOYMENT.md); the services, `deploy/.env`, `COMPOSE_PROFILES`, the web service and the backup and restore commands are in [docs/agents/deployment.md](docs/agents/deployment.md).

<!--#if (AuthOwn)-->
## How people sign in: the host's own tokens

This application was generated with `--auth own`: the host issues and checks its own tokens, there is **no identity provider and no identity module**. What is in place, and what is yours:

<!--#if (Single)-->
1. **Authentication** (`Program.cs`): `builder.AddEolentOwnTokens(options => options.Issuer = "AppPrefix")` checks bearer tokens (HS256 only; the claim `sub` is the account's id; the issuer is also the audience unless `options.Audience` says otherwise). **Issuing is yours:** your login use case verifies an account's password (the accounts, the hash and the login endpoint are your application's own) and returns `IOwnTokenIssuer.Issue(accountId, null)`: a token without a tenant is a user of the built-in tenant.
<!--#else-->
1. **Authentication** (`Program.cs`): `builder.AddEolentOwnTokens(options => options.Issuer = "AppPrefix")` checks bearer tokens (HS256 only; the claims are `sub`, the principal's id, and `tenant_id`; the issuer is also the audience unless `options.Audience` says otherwise). **Issuing is yours:** your login use case verifies an account's password (the accounts, the hash and the login endpoint are your application's own) and returns `IOwnTokenIssuer.Issue(accountId, tenantId)` (a principal of the host has no tenant: `null`).
<!--#endif-->
2. **Grants** (`OwnGrantStore`): the accounts of `Accounts:Administrators` hold every permission (Development lists `11111111-1111-4111-8111-111111111111`, so `--mint-token sub=11111111-1111-4111-8111-111111111111` can set settings, `PUT /api/v1/settings/{name}`; Production lists nobody); anyone else gets 403 until it reads your own tables. A module of yours serves `GET /api/v1/me/access` with `app.MapEolentAccess("<module>")` (map it in the module's manifest test too).
3. **The signing key**: `Tokens:SigningKey` (environment `Tokens__SigningKey`), at least 32 bytes, random, a secret of the deployment and in no file you commit. `appsettings.Development.json` carries a key that starts with `development-only-`; a host outside Development does not start with a missing, short or development key (the message names the setting and never prints the key). Note that `dotnet run` without a launch profile is Production: run `--manifests=check` and `--openapi=` with `ASPNETCORE_ENVIRONMENT=Development`.
<!--#if (Single)-->
4. **The tenant** is built in (`Eolent:Tenancy`, see "The deployment mode"): nothing to create at the first start.
5. **A development token** for tests, the conformance suite and a terminal: `ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host -- --mint-token sub=<uuid> tenant=none` prints a token for that user of the built-in tenant. It refuses outside Development and there is no endpoint for it.
6. **The conformance suite** runs in its single mode against this host (the fixtures say `"tenancy": "single"` and name the built-in tenant): there is no second tenant and no host principal to set up.

The deployment kit (`deploy/`) asks for `TOKENS_SIGNINGKEY`, nothing of an identity provider, and has Caddy proxy `/api` and `/openapi` to the host (`COMPOSE_PROFILES=api`; with a web project, `web` serves it too). A web project for this host (`--web`, `eolent web add`) signs in with a password form on the kit's `createPasswordSession` over **your login endpoint**: see "The web project" below.
<!--#else-->
4. **The first tenant**: `Tenants:Bootstrap` creates it at the first start (`Enabled`, `Slug`, `Name`, and `Id` when you choose the id; `RequireAdministrator` is `false`, so nobody is invited).
5. **A development token** for tests, the conformance suite and a terminal: `ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host -- --mint-token sub=<uuid> tenant=<uuid>|none` prints a token for that principal. It refuses outside Development and there is no endpoint for it.
6. **A second tenant for the conformance suite.** The suite's fixtures name tenant B with a principal of its own. Do not insert rows with SQL: `TenantProvisioner.EnsureAsync(id, slug, name, administratorEmail: null, ct)` of the tenants module creates the tenant (it is idempotent), from a development-only command of the host in the style of `--mint-token`; the principals of the fixtures are accounts of yours with the ids the fixtures name, and their tokens come from `--mint-token`.

The deployment kit (`deploy/`) asks for `TOKENS_SIGNINGKEY` and the first tenant, nothing of an identity provider, and has Caddy proxy `/api` and `/openapi` to the host (`COMPOSE_PROFILES=api`; with a web project, `web` serves it too). A web project for this host (`--web`, `eolent web add`) signs in with a password form on the kit's `createPasswordSession` over **your login endpoint**: see "The web project" below.
<!--#endif-->
<!--#else-->
## A host that issues its own tokens

A new application whose accounts are its own (a table of accounts, a password, a token the host signs itself) starts with `eolent new <Name> --auth own`. To change **this** application to its own tokens, follow [docs/agents/own-tokens.md](docs/agents/own-tokens.md) (six steps: authentication, no identity module, the signing key, the first tenant, a development token, the conformance suite).
<!--#endif-->

## The deployment mode
<!--#if (Single)-->

This application is a **single deployment** (hub ADR 0017; `eolent new --tenancy single`, the default): one organisation runs it, and all of its data belongs to one **built-in tenant** whose id is `Eolent:Tenancy:BuiltInTenantId` in `appsettings.json`, generated when the application was made. **Keep that id**: the rows of every tenant-scoped table carry it, so a changed id hides the data written so far (and moving to a multi deployment later keeps it as the first tenant's id). There is no tenants module, no tenant resolution (`X-Eolent-Tenant` and the host name are ignored) and no host principal: every signed-in person is a user of the built-in tenant, and a token needs no `tenant_id` claim (one that names another tenant is refused). Operations meant for host operators answer 404 and are not in the API description. Modules are written as for any Eolent application, tenant-scoped (`ITenantScoped`), so the same code runs in a multi deployment. The application can become one later and keep its data ("From one organisation to many tenants" in [DEPLOYMENT.md](DEPLOYMENT.md)); the other direction is not supported.
<!--#else-->

This application is a **multi deployment** (hub ADR 0017; `eolent new --tenancy multi`): a platform for many tenants, with the tenants module (`/api/v1/tenants`), tenant resolution (the token's `tenant_id`, the `X-Eolent-Tenant` header for a host operator who may switch, the host name with a base domain) and host principals who manage tenants. An application that one organisation runs is simpler as a single deployment (`eolent new <Name>` without `--tenancy`).
<!--#endif-->

## Packages, lock files and the licence list

The `Eolent.*` packages come from nuget.org and the `@eolent/*` web kit from npm, all at this application's Eolent version. **Commit the `packages.lock.json` files** that `dotnet restore` writes (the image restores in locked mode). Packages you build yourself, a restore that fails with `NU1403` and the licence list of what you ship: [docs/agents/packages.md](docs/agents/packages.md).

## Rules (the architecture tests fail a pull request that breaks them)

- A module has five projects: Domain, Contracts, Application, Infrastructure, Api. Layers depend inward only (Domain and Contracts on nothing, Application on Domain and Contracts, Infrastructure on those, Api on Application, Infrastructure and Contracts).
- A module uses another module through its **Contracts** project only, and lists it under `dependencies` in its `module.json` (ADR 0009). Never read another module's tables, never put a foreign key across modules.
- Each layer bans namespaces (Domain: no EF Core, no ASP.NET Core, no HTTP; Application: no EF Core, no ASP.NET Core, no `Eolent.Kernel.Http`; and so on): see the `BannedSymbols.txt` files of the `Eolent.Architecture` package. The compiler reports a banned namespace used in an expression as `RS0030`; the architecture tests also check the compiled types.
- A module's data is tenant-scoped (`ITenantScoped`) unless its manifest says otherwise; never write `TenantId` yourself and never bypass the tenant filter.
- Entities that are changed need a version (`IVersioned`) and endpoints that change them check `If-Match`; creating endpoints that may be repeated are idempotent. The module template shows all of it.

## Configure before the host runs

<!--#if (AuthOwn)-->
- **Authentication**: `Tokens:SigningKey` (appsettings or environment `Tokens__SigningKey`) is the key the host signs and checks its tokens with; see "How people sign in: the host's own tokens" above. Nothing else is needed to validate a token.
<!--#else-->
<!--#if (Single)-->
- **Authentication**: set `Authentication:Authority` and `Authentication:Audience` (appsettings or environment) to your identity provider. The host validates its bearer tokens and fails at startup without them. The provider's `sub` can be any string: the identity module maps `(iss, sub)` to the person's principal in the built-in tenant, and the kernel sees the principal's id as `sub`. **The provider needs no tenant claim**: a token with no `tenant_id` is a user of the built-in tenant; one whose `tenant_id` names another tenant, and an agent token, get no access. The claim names are `Identity:Claims` (defaults `iss`, `sub`, `tenant_id`, `email`, `email_verified`, `name`).
<!--#else-->
- **Authentication**: set `Authentication:Authority` and `Authentication:Audience` (appsettings or environment) to your identity provider. The host validates its bearer tokens and fails at startup without them. The provider's `sub` can be any string: the identity module maps `(iss, sub)` to the person's principal in the tenant that the token's `tenant_id` claim names (a UUID), and the kernel sees the principal's id as `sub`. A token with no `tenant_id` is a host operator's; one with a `tenant_id` that is not a UUID, and an agent token, get no access. The claim names are `Identity:Claims` (defaults `iss`, `sub`, `tenant_id`, `email`, `email_verified`, `name`); a provider that does not put the tenant into its tokens needs a claim mapping (an action or a token enrichment at the provider).
<!--#endif-->
<!--#endif-->
<!--#if (Single)-->
- **The tenant** is built in: `Eolent:Tenancy` in `appsettings.json` (`Mode` `Single`, `BuiltInTenantId`, `BuiltInTenantName`, the name the web project's header shows). See "The deployment mode" above.
<!--#else-->
- **Tenants**: they live in the database, managed by the tenants module (`/api/v1/tenants`, host operators only). The first one of a new installation comes from `Tenants:Bootstrap` (`Enabled`, `Slug`, `Name`, `AdministratorEmail`, optionally `Id`; `RequireAdministrator: false` for an application without the identity module that signs people in itself, which then needs no address): it is created at startup when the tenants table is empty, after the migrations, and a bad value stops the host with the setting named. The directory caches tenants for `Tenants:DirectoryCacheDuration` (10 s by default), so a suspension reaches another instance within that time.
<!--#endif-->
<!--#if (AuthOwn)-->
<!--#if (Single)-->
- **Accounts, roles and grants** are the application's own (see `OwnGrantStore`); there is no identity module, so there are no `/api/v1/users` or `/api/v1/roles` endpoints. Every account is a user of the built-in tenant.
<!--#else-->
- **Accounts, roles and grants** are the application's own (see `OwnGrantStore`); there is no identity module, so there are no `/api/v1/users`, `/api/v1/roles` or host operators endpoints. A principal of the host (a token with no tenant) holds what your store says it holds at host level.
<!--#endif-->
<!--#else-->
<!--#if (Single)-->
- **Users and roles**: the identity module keeps them in the database (`/api/v1/users`, `/api/v1/roles`); there are no host operators (`/api/v1/host/...` answers 404). The first administrators come from `Identity:Bootstrap:TenantAdministrators` (a list of e-mail addresses; `ADMINISTRATOR_EMAIL` in the deployment kit): at startup each is **invited** with the administrator role unless a person with that address exists already, so a restart never gives the role back to someone who lost it. The person signs in at the identity provider with that address, **verified**, and is bound to the invitation (an unverified address never binds); later users are invited by an administrator (`POST /api/v1/users`). `Identity:Bootstrap:HostOperators` is refused here. `Identity:AutoProvision` (off in `appsettings.json`, on in `appsettings.Development.json`: it is safe there only because the host accepts the one provider named in `Authentication:Authority`, and in a single deployment **anybody who can sign in at that provider** gets a user, so do not point a development host at a provider that other people can register at) lets a person with a valid token and no invitation in as a user with no role, at most `Identity:AutoProvisionLimitPerMinute` (60) per minute per instance; leave it off in production. **`Identity:Seed` and `Identity:Issuers` are for tests and samples and the host refuses to start with them in Production.** Feature overrides are in memory; settings are kept in the database by the settings module (`/api/v1/settings`, `/api/v1/host-settings`), and a secret setting (`valueType` `secret`) is encrypted with the key ring of `Eolent:DataProtection` and never returned by the API.
<!--#else-->
- **Users, roles and host operators**: the identity module keeps them in the database (`/api/v1/users`, `/api/v1/roles`, `/api/v1/host/operators`, `/api/v1/host/roles`). A new tenant gets its administrator role and, when `Tenants:Bootstrap:AdministratorEmail` (or the administrator of `POST /api/v1/tenants`) names one, an **invitation**: the person signs in at the identity provider with that address, **verified**, and is bound to the invitation (an unverified address never binds). The first host operator of a new installation comes from `Identity:Bootstrap:HostOperators` (a list of `Issuer`, `Subject`, `DisplayName`; the `iss` and `sub` of the operator's token): they are created at startup while no operator exists, with the host administrator role (every host permission); it is allowed in Production, and later operators are invited through the API. `Identity:AutoProvision` (off in `appsettings.json`, on in `appsettings.Development.json`: it is safe there only because the host accepts the one provider named in `Authentication:Authority`, and anybody who can sign in at that provider with a tenant claim gets a user, so do not point a development host at a provider that other people can register at) lets a person with a valid token of a tenant and no invitation in as a user with no role, at most `Identity:AutoProvisionLimitPerMinute` (60) per tenant per minute per instance; leave it off in production. The host accepts only identity providers whose address verification you trust (one provider per deployment). **`Identity:Seed` and `Identity:Issuers` are for tests and samples and the host refuses to start with them in Production.** Feature overrides are in memory; settings are kept in the database by the settings module (`/api/v1/settings`, `/api/v1/host-settings`), and a secret setting (`valueType` `secret`) is encrypted with the key ring of `Eolent:DataProtection` and never returned by the API.
<!--#endif-->
<!--#endif-->
- **Database**: `APP_CONNECTION` is the PostgreSQL connection string (unset: `localhost:DB_PORT`, 5432 by default; if the port is taken, set another `DB_PORT` for `docker run` and the host). Use only the database this application started, never another one, and never change rows by hand. The host creates the tables from the model for development; an application owns migrations (`docs/data-layer.md` in the eolent-dotnet repository).

<!--#if (AuthOwn)-->
## The web project and running it locally

`eolent new <Name> --auth own --web` (tool `new_application` with `auth` and `web`) or `eolent web add` (tool `add_web_project`) creates `web/`: a Vite and React application on the Eolent kit (`@eolent/*`) with **a password sign-in form** over your login, no identity provider settings. **The host must have, and it is yours to write:** a login at `POST /api/v1/login` that takes `{ "email", "password" }` and answers `{ "token": "<IOwnTokenIssuer.Issue(accountId, tenantId)>" }`, and the access endpoint of your first module (`app.MapEolentAccess("<module>")`). Run `eolent web sync` (tool `sync_web_client`) after changing an endpoint. How the session works, what is deployed with `COMPOSE_PROFILES=web` and how to run the host locally with a development token: [docs/agents/web-project.md](docs/agents/web-project.md) and [docs/agents/run-locally.md](docs/agents/run-locally.md).
<!--#else-->
## The web project

`eolent new <Name> --web` (tool `new_application` with `web`; or `eolent web add`, tool `add_web_project`, in an existing application) creates `web/` with `@eolent/web` (run through npx; Node.js 22.18 or later): a Vite and React application on the Eolent kit (`@eolent/*`) that signs the person in at your identity provider (authorization code with PKCE) and shows the modules registered in `web/src/modules/index.ts`. Its typed client comes from the host's OpenAPI description: run `eolent web sync` (tool `sync_web_client`) after changing an endpoint and commit `web/openapi/v1.json`. Screens for an entity: `eolent entity add <Entity> --module <Module> --field name:type ... --ui` (also `module add ... --ui`), then `eolent web sync`, `npm run typecheck` and `npm test` in `web/`. **The platform screens (users, roles, the audit log, tenants) are in it from the start**: do not write your own. The settings, the generated screens and forms, the header and the platform client are in [docs/agents/web-project.md](docs/agents/web-project.md).

**Sign in in production** (the settings of the web project, the public client at your provider, scopes, refresh tokens and their rotation, where the tokens live) and the **known gotchas with identity providers** (JWT access tokens, the audience, `tenant_id`, `email_verified`, invitations): [docs/agents/sign-in.md](docs/agents/sign-in.md). Read it before you connect a provider other than the reference one, or when a sign-in answers 401.

## Run it locally

You need a PostgreSQL database and an identity provider; the quickest is the **reference identity provider** (a local ZITADEL, for local use only). The host runs with `ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host` (listens on http://localhost:5000). The commands, the first sign-in and how to use your own provider: [docs/agents/run-locally.md](docs/agents/run-locally.md).
<!--#endif-->

**E-mail** (a module that sends it, such as Approvals or the CRM, needs the mail module, and a relay): in development set `Mail__DevRelay__Host` and `Mail__DevRelay__Port` to a local mail catcher and nothing else; how to add the module, the catcher and the production settings: [docs/agents/mail.md](docs/agents/mail.md).

## Checks

Import tests (`<Entity>ImportTests`) need Docker: without it they are **skipped** with the reason, so a green run has not tested an import; in CI (`CI` set) they fail instead.

```bash
dotnet format --verify-no-changes   # the layout, usings and naming of .editorconfig (the build fails on layout and naming); `dotnet format` fixes what it reports
dotnet build
dotnet test
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host -- --manifests=check   # manifest operations match the endpoints; needs no database; Development because a Production host refuses the empty signing key
```
