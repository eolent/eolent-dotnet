# Eolent.Templates

`dotnet new` templates for [Eolent](https://github.com/eolent/eolent), the open-source modular framework for multi-tenant business applications.

```bash
dotnet new install Eolent.Templates
```

## eolent-module

A module of the Eolent repository (ADR 0004 layout): the five layer projects, the package that references them, a manifest, one tenant-scoped entity with create, read, list and change operations, a lookup for other modules, a test project, and an `AGENTS.md` and `llms.txt` for the module. Run it from the root of a clone of [eolent-dotnet](https://github.com/eolent/eolent-dotnet):

```bash
dotnet new eolent-module -n Parties --entity Company --plural Companies
dotnet restore
dotnet test tests/Eolent.Parties.Tests
```

| Option | Meaning |
|---|---|
| `-n` | The module name, one PascalCase word. It becomes `Eolent.<name>` and the manifest name in lower case |
| `--entity` | The first entity, PascalCase and singular |
| `--plural` | Its plural, PascalCase: used in permission names, operation ids and the route |

The new projects are added to `Eolent.sln`. Run `dotnet restore` once afterwards and commit the new `packages.lock.json` files: the repository restores in locked mode. 
## Who uses it how

- **A module of the Eolent repository itself** (Parties, Audit, Localization and the like): clone `eolent-dotnet`, run the template there, open a pull request. This is the only mode that works today.
- **An application of your own on top of Eolent** (planned): you do not clone or fork the repository. You install the published packages, create a solution with an `eolent-saas` host template, and add your own modules with the same `eolent-module` template in an "external mode" that references the `Eolent.*` packages at the lockstep version instead of repository projects. For that, the packages must be published, the layer rules and architecture tests must ship as a package a test project can reference, and the host template must exist. Until then the template does not work outside the Eolent repository.

Licence: Apache-2.0.
