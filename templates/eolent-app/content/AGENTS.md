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
| `eolent new <Name> [--tenancy single\|multi] [--auth oidc\|own] [--here] [--web]` | `new_application` (`tenancy`, `auth`; `here`: make the application in the folder the server was started in, which must be empty apart from hidden files such as `.git`, instead of a subfolder named `<Name>`) |
| `eolent module add <Name> --entity <Entity> [--field ...] [--ui]` | `add_module` (`fields` for the first entity's fields) |
| `eolent entity add <Entity> --module <Module> [--field ...] [--ui]` | `add_entity` |
| `eolent migrations add <Name>` | `add_migration` |
| `eolent migrations apply` | `apply_migrations`, **only** when the server is started with `eolent mcp --allow-database` (off by default: without it the tool is not in the list; ask the person to run the command) |
| `eolent web add` | `add_web_project` |
| `eolent web sync` | `sync_web_client` |

A guide that names a command means the tool beside it, with the same options (`dryRun` is `--dry-run`).

**The kernel's types** (`IGrantStore`, `MapEolentAccess`, `ConflictRetry`, `TenancyOptions.FixedTenantId`, `EolentPreconditions.RetriesOnConflict` ...) are documented too: `search_docs` with the type or member name finds the section of the API reference that the tool ships (`read_doc` returns it), from the version that is installed. The same text is the XML documentation beside each package's assembly (`~/.nuget/packages/eolent.<name>/<version>/lib/<framework>/*.xml`). The reference covers the kernel packages only (`Eolent.Kernel*` and `Eolent.Architecture`), not the module packages or the tool: a type that is not in the results may still exist outside them or need a shorter query, so try the bare type name once before concluding that it is absent, and never write a replacement for a kernel type before that.

**The web kit** (`AuthSession`, `createClientFor`, `parseError`, `useChange`, `useAsk` ... of the `@eolent/*` packages) is documented the same way once the web project's packages are installed (`npm install` in `web/`): `search_docs` with the name finds the section of that package's `README.md` (`read_doc` returns it; the paths are `eolent-docs/kit/<package>.md`). Without the packages installed there is nothing to search, so install them first; the `.d.ts` files in `node_modules/@eolent/*` are the exact signatures.

## Add a module

```bash
dotnet new install Eolent.Templates
dotnet new eolent-module -n Billing --entity Invoice --plural Invoices --prefix AppPrefix --external true
dotnet restore
```

(`eolent module add Billing --entity Invoice --field name:string:required --field total:decimal` does all of this, wires the host and gives the first entity its fields; the MCP tool is `add_module`. `--external true` means a module with the application's own prefix, outside the `Eolent.` namespace: its projects are `AppPrefix.Billing.*` and use the Eolent packages. Without it the module is one of the eolent-dotnet repository itself, with the prefix `Eolent`.)

It creates `src/AppPrefix.Billing/` and `tests/AppPrefix.Billing.Tests/` and adds them to the solution. Then: reference `AppPrefix.Billing` from `src/AppPrefix.Host`, add `using AppPrefix.Billing.Api;`, `modules.AddModule(new BillingModule());` and `app.MapEolentBilling();` to `Program.cs` where it says so, and read the module's own `AGENTS.md`. Commit the `packages.lock.json` files that the restore creates.

Write the PRD and the ERD of a module before its code (the hub's `docs/prd/` and `docs/erd/` show how) and name tests after the PRD requirement they check.

## Health, logs and telemetry

`/health/live` (the process answers) and `/health/ready` (the database answers and no migration is pending) need no token and show only a status and reason codes. In Production the console logs JSON (`appsettings.Production.json`) and every line written during a request carries its `TraceId`, the one the problem details quote. Telemetry is off until `OTEL_EXPORTER_OTLP_ENDPOINT` is set (then traces and metrics of requests, outgoing HTTP calls and the database are exported over OTLP; `OTEL_SERVICE_NAME` renames the service).

## Database, migrations and the image

The application owns its migrations. `eolent migrations add Initial` (MCP tool `add_migration`, name `Initial`) writes the first one (it needs the `dotnet-ef` tool; `Microsoft.EntityFrameworkCore.Design` is a design-time reference of the host and the files it writes are generated code to the analyzers); commit them and the `packages.lock.json` files. `eolent migrations apply` (MCP tool `apply_migrations`, only with `eolent mcp --allow-database`) or `dotnet run --project src/AppPrefix.Host -- --migrate` applies them and exits (0 when the schema is current, 1 with the reason). In Development the host applies the migrations itself as soon as there is one and builds the tables from the model while there is none: **a database that the model made cannot be migrated**, drop it once after adding the first migration. The `Dockerfile` builds the image (`docker build -t eolent-app-slug-host .`; it runs as an unprivileged user on port 8080 with `ASPNETCORE_ENVIRONMENT=Production`, and `docker run ... eolent-app-slug-host --migrate` migrates). `deploy/compose.yaml` runs the application on one machine: `postgres` (not published), `migrate` (the image with `--migrate`, which must finish before the host starts), `host` (not published) and `caddy`, the only public service, built from `web/Dockerfile` (the web project as static files, TLS for `SITE_ADDRESS`, the proxy of `/api` and `/openapi` to the host; `/health` is not routed). Copy `deploy/.env.example` to `deploy/.env`, fill it in (it holds secrets and is not committed) and run `docker compose up -d --build` in `deploy/`; the first tenant and its administrator come from the `TENANT_*` variables (a multi deployment; a single one invites `ADMINISTRATOR_EMAIL` and has no tenant to create). `eolent web add` (MCP tool `add_web_project`) creates `web/` if the application has none; without a `web/` folder remove `COMPOSE_PROFILES=web` from `deploy/.env` and `up` starts the database, the migrations and the host only. **Backup and restore** (run from `deploy/` on the machine, with `bash` because the files may not be executable after generation): `bash backup.sh [--to <folder>] [--keep <days>]` writes a `pg_dump` (custom format) with a manifest and a checksum, from one snapshot, while the application runs; `bash restore-drill.sh [<dump>]` restores the newest dump into a scratch database and says PASS or FAIL (run it on a schedule: a backup that was never restored is a hope); `bash restore.sh <dump>` is the recovery: it stops the host, drops and recreates the database after you type its name (`--yes` for a script), restores, migrates and starts the host. Copies off the machine, point-in-time recovery and encryption are yours to add. The step by step guide (prerequisites, the first migration, `.env`, the first tenant, upgrades, backups on a schedule, a checklist, what to do when something is wrong) is [DEPLOYMENT.md](DEPLOYMENT.md); the design is in `docs/plans/deployment-kit.md` of eolent-dotnet.

<!--#if (AuthOwn)-->
## How people sign in: the host's own tokens

This application was generated with `--auth own`: the host issues and checks its own tokens, there is **no identity provider and no identity module**. What is in place, and what is yours:

<!--#if (Single)-->
1. **Authentication** (`Program.cs`): `builder.AddEolentOwnTokens(options => options.Issuer = "AppPrefix")` checks bearer tokens (HS256 only; the claim `sub` is the account's id; the issuer is also the audience unless `options.Audience` says otherwise). **Issuing is yours:** your login use case verifies an account's password (the accounts, the hash and the login endpoint are your application's own) and returns `IOwnTokenIssuer.Issue(accountId, null)`: a token without a tenant is a user of the built-in tenant.
<!--#else-->
1. **Authentication** (`Program.cs`): `builder.AddEolentOwnTokens(options => options.Issuer = "AppPrefix")` checks bearer tokens (HS256 only; the claims are `sub`, the principal's id, and `tenant_id`; the issuer is also the audience unless `options.Audience` says otherwise). **Issuing is yours:** your login use case verifies an account's password (the accounts, the hash and the login endpoint are your application's own) and returns `IOwnTokenIssuer.Issue(accountId, tenantId)` (a principal of the host has no tenant: `null`).
<!--#endif-->
2. **Grants** (`OwnGrantStore`): an `IGrantStore` that grants nothing, so every operation that needs a permission answers 403 until you replace it with what your own tables say an account may do (`Grants.None` for nobody). A module of yours serves `GET /api/v1/me/access` with `app.MapEolentAccess("<module>")` (map it in the module's manifest test too).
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

The template signs people in at an external identity provider. **A new application whose accounts are its own (a table of accounts, a password, a token the host signs itself) starts with `eolent new <Name> --auth own`** (tool `new_application`, field `auth`), which generates the host, the settings and the deployment kit described below without an identity provider. An application that already exists changes its host in six places; `build/check-own-tokens.sh` of eolent-dotnet applies steps 1 to 5 to a generated application (not the access endpoint of step 2 and not step 6, which need a module and a database) and builds it, runs its manifest check, mints a token and tries the key checks of a Production host, so most of the recipe is tested:

1. **Authentication.** In `Program.cs` replace the `AddAuthentication(...).AddJwtBearer(...)` block with `builder.AddEolentOwnTokens(options => options.Issuer = "AppPrefix");` (HS256 only; the issuer is the audience unless `options.Audience` says otherwise; the claims are `sub` and `tenant_id`). Delete the check of `Authentication:Authority` near the end of the file and the `Authentication` section of `appsettings.json`. Issue a token in your login use case with `IOwnTokenIssuer.Issue(accountId, tenantId)` (a host principal has no tenant: `null`).
2. **No identity module.** Remove `modules.AddModule(new IdentityModule())`, `app.MapEolentIdentity()` and the `Identity` sections of the settings. The grants come from an `IGrantStore` of yours (`builder.Services.AddSingleton<IGrantStore, ...>()`; it answers what an account may do from your own table, `Grants.None` for nobody), and `app.MapEolentAccess("<module>")` serves `GET /api/v1/me/access` (also map it in the module's manifest test). A generated class needs its XML comments (`/// <inheritdoc />` on the interface method).
3. **The signing key.** `Tokens:SigningKey` (environment `Tokens__SigningKey`): at least 32 bytes, random, a secret of the deployment and in no file you commit. `appsettings.Development.json` carries a key that starts with `development-only-`; a host outside Development does not start with a missing, short or development key (the message names the setting and never prints the key). Note that `dotnet run` without a launch profile is Production: run `--manifests=check` and `--openapi=` with `ASPNETCORE_ENVIRONMENT=Development`.
4. **The first tenant** (a multi deployment; a single one has its built-in tenant and nothing to change). Set `Tenants:Bootstrap:RequireAdministrator` to `false` (nobody is invited).
5. **A development token** for tests, the conformance suite and a terminal: after `Build()` in `Program.cs` add `if (EolentDevelopmentTokens.TryRun(args, app.Services, app.Environment, out var exitCode)) { return exitCode; }`; then `ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host -- --mint-token sub=<uuid> tenant=<uuid>|none` prints a token for that principal. It refuses outside Development and there is no endpoint for it.
6. **A second tenant for the conformance suite.** The suite's fixtures name tenant B with a principal of its own. Do not insert rows with SQL: `TenantProvisioner.EnsureAsync(id, slug, name, administratorEmail: null, ct)` of the tenants module creates the tenant (it is idempotent), from a development-only command of the host in the style of `--mint-token`; the principals of the fixtures are accounts of yours with the ids the fixtures name, and their tokens come from `--mint-token`.

The deployment kit (`deploy/compose.yaml`, `.env.example`) and the web image of this variant of the template still ask for the identity provider's settings (`AUTHENTICATION_AUTHORITY`, `WEB_CLIENT_ID`, `WEB_SCOPE`): replace them with `TOKENS_SIGNINGKEY` (required, no default, passed to the host as `Tokens__SigningKey`) as the `--auth own` variant does (`deploy/compose.yaml`, `.env.example` and the Caddyfile of a generated one show it), and serve the web project your own way.
<!--#endif-->

## The deployment mode
<!--#if (Single)-->

This application is a **single deployment** (hub ADR 0017; `eolent new --tenancy single`, the default): one organisation runs it, and all of its data belongs to one **built-in tenant** whose id is `Eolent:Tenancy:BuiltInTenantId` in `appsettings.json`, generated when the application was made. **Keep that id**: the rows of every tenant-scoped table carry it, so a changed id hides the data written so far (and moving to a multi deployment later keeps it as the first tenant's id). There is no tenants module, no tenant resolution (`X-Eolent-Tenant` and the host name are ignored) and no host principal: every signed-in person is a user of the built-in tenant, and a token needs no `tenant_id` claim (one that names another tenant is refused). Operations meant for host operators answer 404 and are not in the API description. Modules are written as for any Eolent application, tenant-scoped (`ITenantScoped`), so the same code runs in a multi deployment. The application can become one later and keep its data ("From one organisation to many tenants" in [DEPLOYMENT.md](DEPLOYMENT.md)); the other direction is not supported.
<!--#else-->

This application is a **multi deployment** (hub ADR 0017; `eolent new --tenancy multi`): a platform for many tenants, with the tenants module (`/api/v1/tenants`), tenant resolution (the token's `tenant_id`, the `X-Eolent-Tenant` header for a host operator who may switch, the host name with a base domain) and host principals who manage tenants. An application that one organisation runs is simpler as a single deployment (`eolent new <Name>` without `--tenancy`).
<!--#endif-->

## Packages, lock files and the licence list

The `Eolent.*` packages come from nuget.org and the `@eolent/*` web kit from npm, at the version of the `eolent` tool that made this application (the same number for all of them). A restore and an `npm install` need nothing else: no feed folder, no tarballs, no source mapping.

1. **Lock files.** The `packages.lock.json` files hold content hashes, and the image restores with `RestoreLockedMode=true`: `dotnet restore` writes them, commit them, and commit the new ones when a project or a package version changes. If a restore in the image fails with `NU1403` while your own build passes, your global packages folder is hiding the difference: write them again against an empty one, `NUGET_PACKAGES=$(mktemp -d) dotnet restore --force-evaluate`.
2. **Packages you build yourself.** Only when you use code of the Eolent repositories that is not released (a clone, a pull request): pack it into a folder, copy the `Eolent.*` `.nupkg` files to `.nuget-feed/` and commit them, add that folder to `nuget.config` with a `packageSourceMapping` that sends `Eolent.*` to it and `*` to nuget.org (the `Dockerfile` already copies the folder), and install the kit from its tarballs: `npm pkg set "dependencies.@eolent/core=file:./kit/<file>.tgz"` for each, in `web/kit/` (the web `Dockerfile` copies `kit/` first). A `nuget.config` with a source mapping makes `dotnet tool install --add-source` fail ("cannot be combined with package source mapping"): install tools from a folder outside the repository. Delete all of it when you move to a released version.
3. **The licence list.** Nothing in the template produces one. A product that ships to people lists the licences of what it ships (the npm packages of the built site, `npx license-checker --production`; the .NET packages of the host are the restore of `src/AppPrefix.Host`) in a `NOTICE` or `THIRD-PARTY` file, and a pull request that adds a dependency updates it.

## Rules (the architecture tests fail a pull request that breaks them)

- A module has five projects: Domain, Contracts, Application, Infrastructure, Api. Layers depend inward only (Domain and Contracts on nothing, Application on Domain and Contracts, Infrastructure on those, Api on Application, Infrastructure and Contracts).
- A module uses another module through its **Contracts** project only, and lists it under `dependencies` in its `module.json` (ADR 0009). Never read another module's tables, never put a foreign key across modules.
- Each layer bans namespaces (Domain: no EF Core, no ASP.NET Core, no HTTP; Application: no EF Core, no ASP.NET Core; and so on): see the `BannedSymbols.txt` files of the `Eolent.Architecture` package. The compiler reports a banned namespace used in an expression as `RS0030`; the architecture tests also check the compiled types.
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
- **Database**: `APP_CONNECTION` is the PostgreSQL connection string. The host creates the tables from the model for development; an application owns migrations (`docs/data-layer.md` in the eolent-dotnet repository).

<!--#if (AuthOwn)-->
## The web project and running it locally

`eolent new <Name> --auth own --web` (tool `new_application` with `auth` and `web`) or `eolent web add` (tool `add_web_project`, in an application made with `--auth own`; the CLI sees that the host wires `AddEolentOwnTokens`) creates `web/`: a Vite and React application on the Eolent kit (`@eolent/shell`, `core`, `ui`, `api-client`) with **a password sign-in form** (`web/src/session.ts`: `createPasswordSession` of `@eolent/core/password` over your login), no identity provider settings, and the screens of the platform modules this host has (the audit log and, for a host operator, the tenants; no users and roles, which are the identity module's). Its typed client comes from the host's OpenAPI description (`eolent web sync`, as in the default variant); screens for an entity are `eolent entity add ... --ui` as usual.

**What the host must have for the web project to work, and it is yours to write:** a login at `POST /api/v1/login` (or the path in `VITE_LOGIN_PATH`) that takes `{ "email", "password" }`, checks the password against your accounts and answers `{ "token": "<IOwnTokenIssuer.Issue(accountId, tenantId)>", "name"?: "..", "email"?: ".." }` (problem details on a refusal), and the access endpoint of your first module (`app.MapEolentAccess("<module>")` in the host, and the same line in the module's manifest test), which the shell calls after the sign-in to learn what the person may do. The token lives in the browser's sessionStorage (any script in the page can read it) and is not renewed: the session drops it at its `exp` claim (`IOwnTokenIssuer` sets one) and shows the form again, and a token without `exp` lasts until the person signs out or the host refuses it. The kit's READMEs are in `web/node_modules/@eolent/*/README.md` and `search_docs` finds them. Deploy it with `COMPOSE_PROFILES=web` in `deploy/.env` (the `web` service builds `web/` and serves it, TLS and the proxy of `/api` and `/openapi` included).

Run it locally: a PostgreSQL database (`docker run -d -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=app_dev -p 5432:5432 postgres:17-alpine`), then

```bash
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host    # listens on http://localhost:5000; creates the tables from the model while there is no migration
TOKEN=$(ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host --no-build -- --mint-token sub=11111111-1111-4111-8111-111111111111 tenant=none)
curl -H "Authorization: Bearer $TOKEN" http://localhost:5000/api/v1/tenants    # 403 until OwnGrantStore grants that principal the tenants permissions; 401 without the token
```
<!--#else-->
## The web project

`eolent new <Name> --web` (tool `new_application` with `web`; or `eolent web add`, tool `add_web_project`, in an existing application) creates `web/` with `@eolent/web` (run through npx; Node.js 22.18 or later): a Vite and React application on the Eolent kit (`@eolent/shell`, `core`, `ui`, `api-client`) that signs the person in at your identity provider (authorization code with PKCE), asks the host what the person may do and shows the modules registered in `web/src/modules/index.ts`. Its typed client comes from the host's OpenAPI description: `eolent web sync` (tool `sync_web_client`) has the host write its description (`dotnet run --project src/<Name>.Host -- --openapi=<file>`, no database needed), then `@eolent/web` copies it to `web/openapi/v1.json` and generates the types; commit both. Settings are in `web/.env.local` (see `web/.env.example`). Screens for an entity: `eolent entity add <Entity> --module <Module> --field name:type ... --ui` (tool `add_entity` with `ui`; and `eolent module add <Name> --entity <Entity> --ui`, tool `add_module` with `ui`) also writes, in `web/src/modules/<module>/`, the page of the entity (list, create form, detail with `If-Match`, field errors under their fields, permissions on the buttons), its texts (`<entity>.messages.ts`, English and the fixed Czech words) and its tests, and registers them in `web/src/modules/index.ts`; run `eolent web sync` afterwards so the page is typed against the host's API, then `npm run typecheck` and `npm test` in `web/`. The files are ordinary code: edit them (a re-run refuses to overwrite one that differs). The generated forms check the rules of their fields in the browser before they send (required, the longest text, whole numbers and numbers, e-mail addresses, identifiers: the same `--field` declarations the backend's validators come from; a change checks only the fields it sends), and the backend's refusals are shown as before. The header names the tenant (`tenantName` of `GET /api/v1/me/access`) and the person's menu (avatar, name, tenant, language and theme, Sign out) is in it. **The platform screens are in it from the start** (`@eolent/identity`: Users and Roles with the grid of permissions; `@eolent/audit`: the audit log; `@eolent/tenants`: Tenants, for host operators), each only for a person who holds its permission, registered at the end of `web/src/modules/index.ts` after your own modules through `registerPlatformModule` (a module of the kit is skipped with a console warning when a route of yours has the same path or id, so your screen wins). They use a second client, `createPlatformClient`, typed by the kit's own description of the platform operations, which the checks that generate an application compare with the host's; do not write your own screens for users, roles, tenants or the audit log unless you need to change them.

### Sign in in production

The web project signs in with `oidc-client-ts` (authorization code with PKCE, no client secret). Settings (`web/.env.local` or the build environment): `VITE_AUTHORITY` (the issuer), `VITE_CLIENT_ID`, `VITE_SCOPE`. At your provider the application is a **public client** (a user-agent or SPA application, no secret) with the redirect URI `https://<your host>/callback` and the post-logout redirect URI `https://<your host>` (the origin, without a path: the application sends `window.location.origin`, and a provider that does not know the exact address refuses the sign-out; the reference setup registers the origin of each redirect URI).

- **Scopes:** `openid profile email`, the scope that puts your API's audience into the access token (ZITADEL: `urn:zitadel:iam:org:project:id:<project id>:aud`), and `offline_access`.
- **The session renews itself** with a refresh token (`offline_access`): the provider must allow the refresh token grant for the application. Without it the session ends when the access token expires and the person sees "Your session has ended" and signs in again.
- **Where the tokens live:** in the browser's `sessionStorage`, so a reload keeps the session and a new tab asks to sign in again (a click, while the provider's own session lasts). Any script that runs in the page can read them: keep the page free of injected script (a Content-Security-Policy, no untrusted dependencies).
- **Lifetimes and rotation at your provider:** keep the access token short (an hour), give the refresh token an idle and an absolute lifetime, and switch on **rotation at every use** (the old refresh token then stops working). At ZITADEL v4.20.6 (checked against the reference setup) a refresh token is rotated at every use and a used one is refused, but a refused reuse does **not** end the chain (the newer token keeps working): a stolen token that is used after the person's own renewal is refused, one used first is not detected. A provider without rotation is not a place for a refresh token in a browser: leave `offline_access` out and accept that the session ends with the access token, or put a backend in front that holds the tokens.
- **When the host refuses the token** (revoked, a changed tenant, a removed user) the application drops it and shows "Your session has ended", and the sign-in returns to the page the person was on.
- There is no token picker or test token in the web project: it exists only for the reference provider's scripts (`deploy/reference-idp/login.sh`), never in a browser.

## Run it locally

<!--#if (Single)-->
You need an application (this one, from `dotnet new install Eolent.Templates` and `dotnet new eolent-app -n <Name>`, or `eolent new <Name>`), a PostgreSQL database and an identity provider. The quickest way is the **reference identity provider** (a local ZITADEL):

```bash
git clone https://github.com/eolent/eolent-dotnet && cd eolent-dotnet/deploy/reference-idp   # Docker, curl, jq and openssl are needed
IDP="$PWD"; ./up.sh && ./bootstrap.sh     # about a minute the first time; prepares the organisation Acme and admin@acme.test
docker run -d -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=app_dev -p 5432:5432 postgres:17-alpine
export $(./host-env.sh --single)          # issuer, audience, the built-in tenant set to Acme's id, admin@acme.test invited as the first administrator, AutoProvision off
cd <this application's folder> && ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host     # listens on http://localhost:5000
# in another terminal:
TOKEN=$("$IDP/login.sh" admin@acme.test)      # IDP is the deploy/reference-idp folder from above
curl -H "Authorization: Bearer $TOKEN" http://localhost:5000/api/v1/me/access     # the administrator holds every permission; "tenancy": "single"
```

The first sign-in of `admin@acme.test` binds the invitation that `Identity:Bootstrap:TenantAdministrators` created, by the verified e-mail. Anyone else needs an invitation from that administrator (`POST /api/v1/users`). The reference provider puts Acme's id into its tokens as `tenant_id`; `host-env.sh --single` makes that id the built-in tenant's, so the claim matches (a token without the claim would be accepted too). The passwords are in `deploy/reference-idp/.stack/secrets/users.tsv`. **It is for local use only**; see its README for what it loosens.

With **your own provider**: `Authentication:Authority` is its issuer URL and `Authentication:Audience` the id of your API there; its tokens need `email` and `email_verified` and **no tenant claim**; set `Identity:Bootstrap:TenantAdministrators` (the verified address of your first administrator) in `appsettings.Development.json` or the environment (`Identity__Bootstrap__TenantAdministrators__0`). The host creates the tables, the administrator role and the invitation at startup.

<!--#else-->
You need an application (this one, from `dotnet new install Eolent.Templates` and `dotnet new eolent-app --tenancy multi -n <Name>`, or `eolent new <Name> --tenancy multi`), a PostgreSQL database, an identity provider and a first tenant. The quickest way is the **reference identity provider** (a local ZITADEL that gives every token the `tenant_id` claim):

```bash
git clone https://github.com/eolent/eolent-dotnet && cd eolent-dotnet/deploy/reference-idp   # Docker, curl, jq and openssl are needed
IDP="$PWD"; ./up.sh && ./bootstrap.sh     # about a minute the first time; prepares the tenant Acme, admin@acme.test and a host operator
docker run -d -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=app_dev -p 5432:5432 postgres:17-alpine
export $(./host-env.sh)                   # issuer, audience, the first tenant and its administrator's invitation, the host operator, AutoProvision off
cd <this application's folder> && ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host     # listens on http://localhost:5000
# in another terminal:
TOKEN=$("$IDP/login.sh" admin@acme.test)      # IDP is the deploy/reference-idp folder from above
curl -H "Authorization: Bearer $TOKEN" http://localhost:5000/api/v1/me/access     # the administrator holds every permission
```

The first sign-in of `admin@acme.test` binds the invitation that `Tenants:Bootstrap` created, by the verified e-mail. Anyone else needs an invitation from that administrator (`POST /api/v1/users`). Another tenant: a host operator creates it (`POST /api/v1/tenants`, which returns the id), then `./add-tenant.sh <id> "Name" admin@name.test` creates its organisation. The passwords are in `deploy/reference-idp/.stack/secrets/users.tsv`. **It is for local use only**; see its README for what it loosens.

With **your own provider**: `Authentication:Authority` is its issuer URL and `Authentication:Audience` the id of your API there; its tokens must carry a `tenant_id` claim for a user of a tenant (a claim action or a token enrichment) and `email` and `email_verified`; set `Tenants:Bootstrap` (`Enabled`, a `Slug`, a `Name`, the verified address of your first administrator) and `Identity:Bootstrap:HostOperators` (your own `Issuer` and `Subject`) in `appsettings.Development.json` or the environment (`Identity__Bootstrap__HostOperators__0__Subject`). The host creates the tables, the first tenant (its id is logged), the administrator role and the invitation at startup.

<!--#endif-->
### Known gotchas with identity providers

Items marked (ZITADEL) or (reference setup) are specific to them; the others hold for any provider.

- **The access token must be a JWT.** ZITADEL issues opaque tokens unless the application (and a machine user) is created with the JWT token type; the host cannot validate an opaque one and answers 401.
- **The audience has to be asked for (ZITADEL).** At ZITADEL the project id appears in `aud` only when the client requests the scope `urn:zitadel:iam:org:project:id:<project id>:aud`. A token without it is refused (401).
- **`tenant_id` is a claim that the provider must add** (a multi deployment; a single one needs none). Any provider needs a claim action or token enrichment for it; (ZITADEL) its own organisation claim is a number, not a tenant id. The reference setup adds `tenant_id` from organisation metadata with an action; an organisation without that metadata gets tokens without it, and the host refuses them (a host operator's token has none on purpose).
- **`email` and `email_verified` must be in the access token.** ZITADEL puts them in the id token and userinfo only; the reference setup's action adds them. An unverified address never binds an invitation.
- **`sub` is the provider's id, not a UUID.** The identity module maps `(iss, sub)` to the person; do not use the token's `sub` as an Eolent id.
- **Nobody can sign in without an invitation** while `Identity:AutoProvision` is off (the production default): a valid token of a person with no invitation is 401. Invite first, then sign in.
- **A provider on plain http works in Development only**; elsewhere the authority must be https (`RequireHttpsMetadata`).
- **One tenant claim per organisation (reference setup).** The reference setup binds the first organisation that reports a tenant id and refuses a second one that repeats it (no `tenant_id`, so 401); that is a guard, not a bug.

<!--#endif-->
## Checks

```bash
dotnet format --verify-no-changes   # the layout, usings and naming of .editorconfig (the build fails on layout and naming); `dotnet format` fixes what it reports
dotnet build
dotnet test
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host -- --manifests=check   # manifest operations match the endpoints; needs no database; Development because a Production host refuses the empty signing key
```
