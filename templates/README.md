# Eolent.Templates

`dotnet new` templates for [Eolent](https://github.com/eolent/eolent), the open-source modular framework for multi-tenant business applications.

```bash
dotnet new install Eolent.Templates
```

## eolent-app: an application of your own

```bash
dotnet new eolent-app -n Acme                    # one organisation: a single deployment (the default)
dotnet new eolent-app -n Acme --tenancy multi    # a platform for many tenants
cd Acme
```

`--tenancy` chooses the deployment mode (hub ADR 0017). **`single`** (the default): one organisation runs the application, all data belongs to one built-in tenant whose id is generated into `appsettings.json` (`Eolent:Tenancy`), and there is no tenants module, no tenant resolution and no host operator; the identity provider needs no tenant claim, and the first administrators come from `Identity:Bootstrap:TenantAdministrators`. **`multi`**: the tenants module, tenant resolution and host operators, the first tenant from `Tenants:Bootstrap`. `--auth oidc` (the default) or `own` works with either. `eolent-saas`, the former name, is the same template with `--tenancy multi` as its default; it prints a notice and is kept for one release.

A solution on the Eolent packages (all released together; the templates default to the version they were released with, `--eolent-version` changes it): a host with tenancy, permissions, audit, localization and the OpenAPI description, central package management, warnings as errors, an architecture test project that applies the rules of the `Eolent.Architecture` package to your solution, an `AGENTS.md` for agents (with a `CLAUDE.md` that imports it, for Claude Code), and an `eolent.json` at the root that marks the stack (`dotnet`), the Eolent version and the name for tools such as the Claude plugin. The host validates the tokens of your identity provider (`Authentication:Authority` and `:Audience`); the tenants and the administrators come from the configuration until the tenants and identity modules exist. With `--auth own` the accounts in `Accounts:Administrators` hold every permission (`appsettings.Development.json` lists the account the guide mints a development token for; `appsettings.json` lists nobody). `THIRD-PARTY.md` lists the licences of the host's direct packages.

## The web project of an application

There is no `dotnet new` template for it any more: `eolent new Acme --web` or, in an existing application, `eolent web add` writes it with `@eolent/web` (eolent-react, run through npx; Node.js 22.18 or later), the same web tooling the Kotlin command line uses (docs/plans/web-delegation.md).

```bash
eolent new Acme --web            # or, in an existing application: eolent web add
cd Acme/web && npm install && cp .env.example .env.local
eolent web sync                  # the host writes its OpenAPI description; @eolent/web generates the typed client from it
npm run dev
```

A Vite and React project (`web/`) on the Eolent kit: sign-in at your identity provider (authorization code with PKCE), the shell, the module registry and a client typed from your host's API. Screens for an entity come from `eolent entity add ... --ui`, from the entity's definition (`src/<Prefix>.<Module>/entities/<Entity>.json`, which `entity add` writes). `build/check-web-template.sh` proves it with the kit and `@eolent/web` packed from eolent-react's sources.

## eolent-module: a module

Inside your application (an `Acme` solution made with `eolent-app`):

```bash
dotnet new eolent-module -n Billing --entity Invoice --plural Invoices --prefix Acme --external true
dotnet restore
```

Inside a clone of [eolent-dotnet](https://github.com/eolent/eolent-dotnet) (a module of the Eolent repository itself, with `Eolent` as the prefix and project references; the default):

```bash
dotnet new eolent-module -n Parties --entity Company --plural Companies
dotnet restore
dotnet test tests/Eolent.Parties.Tests
```

Both create the five layer projects, the package that references them, a manifest, one tenant-scoped and versioned entity with create, read, list and change operations, a lookup for other modules, a test project, and an `AGENTS.md` (with a `CLAUDE.md` that imports it; the application's root `CLAUDE.md` is expected beside the root `AGENTS.md`) and `llms.txt` for the module. The module's `AGENTS.md` is short: a block the `eolent` tool writes (at most 2 KiB, between `<!-- eolent:generated` and `<!-- eolent:end -->`) and the module's own rules (8 KiB of them); the reference part (layout, how to add things, the rules that are easy to break) is `docs/agents/module-guide.md`, linked from the module's `llms.txt`. The projects are added to the solution; run `dotnet restore` once afterwards and commit the new `packages.lock.json` files.

| Option | Meaning |
|---|---|
| `-n` | The module name, one PascalCase word. It becomes `<prefix>.<name>` and the manifest name in lower case |
| `--entity` | The first entity, PascalCase and singular |
| `--plural` | Its plural, PascalCase: used in permission names, operation ids and the route |
| `--prefix` | The first part of the project names (default `Eolent`) |
| `--external` | `true` in an application of your own: Eolent packages (versions from `Directory.Packages.props`) instead of repository projects |

CI proves both: the `template` job generates a module in the repository, and the `templates-external` job generates an application and a module from the packed packages in a local feed and builds and tests them.

Licence: Apache-2.0.
