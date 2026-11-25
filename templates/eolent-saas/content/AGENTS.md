# AGENTS.md

Guidance for AI coding agents (and humans) working in this solution. It is an application built on [Eolent](https://github.com/eolent/eolent), the open-source modular framework for multi-tenant business applications. The specification, the architecture decisions (ADRs), and the product and data designs (PRDs and ERDs) of Eolent live in that repository; **when this code and the specification disagree, the specification wins.**

## Layout

```
AppPrefix.slnx                    the solution
Directory.Build.props             shared settings (warnings are errors: the layer rules are enforced through them)
Directory.Packages.props          every package version, only here; the Eolent packages share one version
src/AppPrefix.Host/               the host: wiring of modules, tenancy, authorization, data, audit, localization (ConfiguredStores.cs: the starting stores)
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

- **Authentication**: set `Authentication:Authority` and `Authentication:Audience` (appsettings or environment) to your identity provider. The host validates its bearer tokens and fails at startup without them. The kernel reads the claims `sub`, `tenant_id` (a user of a tenant), `principal_type` and `on_behalf_of` as they are in the token.
- **Tenants**: they live in the database, managed by the tenants module (`/api/v1/tenants`, host operators only). The first one of a new installation comes from `Tenants:Bootstrap` (`Enabled`, `Slug`, `Name`, `AdministratorEmail`, optionally `Id`): it is created at startup when the tenants table is empty, after the migrations, and a bad value stops the host with the setting named. The directory caches tenants for `Tenants:DirectoryCacheDuration` (10 s by default), so a suspension reaches another instance within that time.
- **Administrators and host operators** (until the identity module exists): `Administrators` and `HostOperators` in the configuration are starting stores (`ConfiguredStores.cs`). Each `Administrators` entry has `Subject` (the user's GUID, the token's `sub`) and `TenantId` (GUID): the administrator of that tenant (use the id the bootstrap printed, or set `Tenants:Bootstrap:Id`). Each `HostOperators` entry has `Subject`: it may manage tenants (and act within one). A malformed value stops the host at startup with the key named. Settings and feature overrides are in memory.
- **Database**: `APP_CONNECTION` is the PostgreSQL connection string. The host creates the tables from the model for development; an application owns migrations (`docs/data-layer.md` in the eolent-dotnet repository).

## Checks

```bash
dotnet build
dotnet test
dotnet run --project src/AppPrefix.Host -- --manifests=check   # manifest operations match the endpoints; needs no database
```
