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

`eolent module add`, `eolent entity add` and `eolent migrations add` (all with `--dry-run` and `--json`) do the scaffolding; do not copy files by hand. `.mcp.json` registers `eolent mcp`, the development-time MCP server, for agent clients that read it: tools to list the modules and manifests, search the documents, and run those commands. `eolent mcp --allow-database` also offers the tool that applies migrations; it is off by default.

## Add a module

```bash
dotnet new install Eolent.Templates
dotnet new eolent-module -n Billing --entity Invoice --plural Invoices --prefix AppPrefix --external true
dotnet restore
```

It creates `src/AppPrefix.Billing/` and `tests/AppPrefix.Billing.Tests/` and adds them to the solution. Then: reference `AppPrefix.Billing` from `src/AppPrefix.Host`, add `using AppPrefix.Billing.Api;`, `modules.AddModule(new BillingModule());` and `app.MapEolentBilling();` to `Program.cs` where it says so, and read the module's own `AGENTS.md`. Commit the `packages.lock.json` files that the restore creates.

Write the PRD and the ERD of a module before its code (the hub's `docs/prd/` and `docs/erd/` show how) and name tests after the PRD requirement they check.

## Rules (the architecture tests fail a pull request that breaks them)

- A module has five projects: Domain, Contracts, Application, Infrastructure, Api. Layers depend inward only (Domain and Contracts on nothing, Application on Domain and Contracts, Infrastructure on those, Api on Application, Infrastructure and Contracts).
- A module uses another module through its **Contracts** project only, and lists it under `dependencies` in its `module.json` (ADR 0009). Never read another module's tables, never put a foreign key across modules.
- Each layer bans namespaces (Domain: no EF Core, no ASP.NET Core, no HTTP; Application: no EF Core, no ASP.NET Core; and so on): see the `BannedSymbols.txt` files of the `Eolent.Architecture` package. The compiler reports a banned namespace used in an expression as `RS0030`; the architecture tests also check the compiled types.
- A module's data is tenant-scoped (`ITenantScoped`) unless its manifest says otherwise; never write `TenantId` yourself and never bypass the tenant filter.
- Entities that are changed need a version (`IVersioned`) and endpoints that change them check `If-Match`; creating endpoints that may be repeated are idempotent. The module template shows all of it.

## Configure before the host runs

- **Authentication**: set `Authentication:Authority` and `Authentication:Audience` (appsettings or environment) to your identity provider. The host validates its bearer tokens and fails at startup without them. The provider's `sub` can be any string: the identity module maps `(iss, sub)` to the person's principal in the tenant that the token's `tenant_id` claim names (a UUID), and the kernel sees the principal's id as `sub`. A token with no `tenant_id` is a host operator's; one with a `tenant_id` that is not a UUID, and an agent token, get no access. The claim names are `Identity:Claims` (defaults `iss`, `sub`, `tenant_id`, `email`, `email_verified`, `name`); a provider that does not put the tenant into its tokens needs a claim mapping (an action or a token enrichment at the provider).
- **Tenants**: they live in the database, managed by the tenants module (`/api/v1/tenants`, host operators only). The first one of a new installation comes from `Tenants:Bootstrap` (`Enabled`, `Slug`, `Name`, `AdministratorEmail`, optionally `Id`): it is created at startup when the tenants table is empty, after the migrations, and a bad value stops the host with the setting named. The directory caches tenants for `Tenants:DirectoryCacheDuration` (10 s by default), so a suspension reaches another instance within that time.
- **Users, roles and host operators**: the identity module keeps them in the database (`/api/v1/users`, `/api/v1/roles`, `/api/v1/host/operators`, `/api/v1/host/roles`). A new tenant gets its administrator role and, when `Tenants:Bootstrap:AdministratorEmail` (or the administrator of `POST /api/v1/tenants`) names one, an **invitation**: the person signs in at the identity provider with that address, **verified**, and is bound to the invitation (an unverified address never binds). The first host operator of a new installation comes from `Identity:Bootstrap:HostOperators` (a list of `Issuer`, `Subject`, `DisplayName`; the `iss` and `sub` of the operator's token): they are created at startup while no operator exists, with the host administrator role (every host permission); it is allowed in Production, and later operators are invited through the API. `Identity:AutoProvision` (off in `appsettings.json`, on in `appsettings.Development.json`: it is safe there only because the host accepts the one provider named in `Authentication:Authority`, and anybody who can sign in at that provider with a tenant claim gets a user, so do not point a development host at a provider that other people can register at) lets a person with a valid token of a tenant and no invitation in as a user with no role, at most `Identity:AutoProvisionLimitPerMinute` (60) per tenant per minute per instance; leave it off in production. The host accepts only identity providers whose address verification you trust (one provider per deployment). **`Identity:Seed` and `Identity:Issuers` are for tests and samples and the host refuses to start with them in Production.** Settings and feature overrides are in memory.
- **Database**: `APP_CONNECTION` is the PostgreSQL connection string. The host creates the tables from the model for development; an application owns migrations (`docs/data-layer.md` in the eolent-dotnet repository).

## Run it locally

1. A PostgreSQL database and the connection string in `APP_CONNECTION` (for example `docker run -d -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=app_dev -p 5432:5432 postgres:17-alpine` and the default of `Program.cs`).
2. Your identity provider (a ZITADEL project is the reference one; to try the application locally, clone `eolent/eolent-dotnet` and run `deploy/reference-idp/up.sh`, `bootstrap.sh` and `export $(./host-env.sh)` before `dotnet run`: it prepares a tenant, its first administrator by invitation and the `tenant_id` claim; the host accepts a provider on plain http in Development only): `Authentication:Authority` is its issuer URL, `Authentication:Audience` the id of your API project there. Its tokens must carry a `tenant_id` claim for a user of a tenant (a claim action or a user metadata mapping at the provider) and `email` and `email_verified`.
3. `Tenants:Bootstrap` with `Enabled` true, a `Slug`, a `Name` and your own `AdministratorEmail` (the address your identity provider verified for you), and `Identity:Bootstrap:HostOperators` with your own `Issuer` and `Subject` (the `iss` and `sub` of a token of yours), in `appsettings.Development.json` or the environment (`Identity__Bootstrap__HostOperators__0__Subject`).
4. `ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host` creates the tables, the first tenant (its id is logged), the administrator role and the invitation. Sign in at the provider with the invited address and call `GET /api/v1/me/access`: the administrator holds every permission.

## Checks

```bash
dotnet build
dotnet test
dotnet run --project src/AppPrefix.Host -- --manifests=check   # manifest operations match the endpoints; needs no database
```
