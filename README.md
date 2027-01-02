# eolent-dotnet

The .NET backend of [Eolent](https://github.com/eolent/eolent), and its C# reference implementation. Eolent is an open-source framework for multi-tenant business applications: modules, tenancy, permissions, audit and localization that work together, on **.NET** (this repository) or on **Java** ([eolent-kotlin](https://github.com/eolent/eolent-kotlin), Kotlin and Spring Boot), with one [React kit](https://github.com/eolent/eolent-react) for both and a [specification](https://github.com/eolent/eolent/tree/main/spec) that every backend follows. By [Eolentis Labs](https://eolentislabs.com).

> **Status: alpha (`0.1.0-alpha.N`).** Anything may change in any release; every breaking change is recorded in the [changelog](https://github.com/eolent/eolent-dotnet/blob/main/CHANGELOG.md). Read [Stability and upgrades](https://github.com/eolent/eolent-dotnet/blob/main/docs/stability.md) for the proposed rules and the known limitations of this alpha before you build something you want to keep. There has been no outside security review.

## What is in it

- **The kernel** (`Eolent.Kernel*`): the module system and manifests, tenant isolation, versioned entities with `ETag`/`If-Match`, a transactional outbox and events, validation and problem-details errors, and the data layer for **PostgreSQL** and **SQL Server**.
- **Platform modules**: identity (users, roles, permissions), tenants, audit, localization, settings, jobs and webhooks. Add-ons such as Parties and Invoicing live in repositories of their own.
- **The `eolent` command line** (`Eolent.Cli`) and its MCP server: creates an application and its modules from templates, adds entities, creates and applies migrations. Every command has `--dry-run` and `--json`.
- **Templates** (`Eolent.Templates`): `eolent-app` (an application of your own, `--tenancy single` for one organisation, the default, or `multi` for a platform of many tenants; `eolent-saas` is its former name, multi by default, kept for one release) and `eolent-module`. An application's React web project comes from `@eolent/web` (eolent-react), which `eolent web add` and `--ui` run.
- **Architecture tests and analyzers** (`Eolent.Architecture`) that fail the build when a layer or module boundary is crossed.
- **A deployment kit** in the generated application: image, compose stack, backup and restore scripts.

Eolent is built to be read and extended by people and by coding agents alike: every application and module carries an `AGENTS.md`, and the CLI and MCP server do the scaffolding. See [Using Eolent with Claude Code and other coding agents](https://github.com/eolent/eolent/blob/main/docs/using-with-coding-agents.md).

## Try it

You need the .NET SDK named in [global.json](https://github.com/eolent/eolent-dotnet/blob/main/global.json) (10.0), and Docker for the local database and identity provider. **.NET 11 is not supported yet**; we plan to support it in Q1 2027. For the web project (`--web`) you also need Node.js 22 or later; the kit (`@eolent/*`) installs from npm, and Node.js 22.18 or later is needed only to build the kit from its sources.

```bash
dotnet new install Eolent.Templates@0.2.0-alpha.21
dotnet tool install --global Eolent.Cli --prerelease
dotnet tool install --global dotnet-ef
eolent new Tickets --web
cd Tickets
```

Then follow [Getting started](https://github.com/eolent/eolent-dotnet/blob/main/docs/getting-started.md): it starts a local reference identity provider (ZITADEL, a separate service that any OpenID Connect provider can replace), applies the first migration, runs the host and signs you in. The [tutorial](https://github.com/eolent/eolent-dotnet/blob/main/docs/tutorial-ticket-tracker.md) builds a multi-tenant ticket tracker on it. CI runs the commands of both pages on a generated application; it does so against a local package feed, so installing from nuget.org is what the alpha adds to that proof.

## Documentation

- [Getting started](https://github.com/eolent/eolent-dotnet/blob/main/docs/getting-started.md) and the [ticket-tracker tutorial](https://github.com/eolent/eolent-dotnet/blob/main/docs/tutorial-ticket-tracker.md)
- [Stability and upgrades](https://github.com/eolent/eolent-dotnet/blob/main/docs/stability.md) and the [changelog](https://github.com/eolent/eolent-dotnet/blob/main/CHANGELOG.md)
- [The data layer](https://github.com/eolent/eolent-dotnet/blob/main/docs/data-layer.md)
- [Screens over an existing database](https://github.com/eolent/eolent-dotnet/blob/main/docs/database-first.md): from a read-only user to sign-in, and what is not safe
- [The specification, the architecture decisions and the module guide](https://github.com/eolent/eolent) in the hub
- [AGENTS.md](https://github.com/eolent/eolent-dotnet/blob/main/AGENTS.md): the layout of this repository and the rules for changing it

## Build from source

```bash
dotnet build
dotnet test
```

Warnings are errors. The build runs the .NET analyzers at the recommended level and the code style rules in `.editorconfig`. The packages are packed, checked and described by a software bill of materials on every version tag; see [docs/releasing.md](https://github.com/eolent/eolent-dotnet/blob/main/docs/releasing.md).

## Contributing and feedback

Issues and pull requests are welcome; read [CONTRIBUTING.md](https://github.com/eolent/eolent-dotnet/blob/main/CONTRIBUTING.md) first (contributions are signed off under the Developer Certificate of Origin). Report a security problem as [SECURITY.md](https://github.com/eolent/eolent-dotnet/blob/main/SECURITY.md) says, not in a public issue.

## Licence

Apache-2.0, see [LICENSE](https://github.com/eolent/eolent-dotnet/blob/main/LICENSE). What is free and what Eolentis Labs may offer commercially: [free-and-commercial](https://github.com/eolent/eolent/blob/main/docs/free-and-commercial.md).
