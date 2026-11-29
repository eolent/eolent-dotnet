# Changelog

Every released version of the `Eolent.*` packages, newest first. While the version is `0.x` a breaking change is allowed but must be recorded here (ADR 0004); [docs/stability.md](docs/stability.md) says what each kind of change promises, and [docs/upgrade-notes-template.md](docs/upgrade-notes-template.md) is the shape of the notes of a release that needs work from you.

## Unreleased

### Breaking changes

Nothing has been published yet, but the version in `Directory.Build.props` is already `0.1.0-alpha.0`: a change that breaks an application written against the previous commit is listed here from now on, with the surface it belongs to (the names in the table of `docs/stability.md`). There is none yet.

### Added

- `eolent entity add --ui` writes a complete Czech block next to the English one: the sentences (nothing yet, changed meanwhile, remove this record) are translated, and the entity's own words (title, menu entry, field labels) are written out in English at the top of the block, marked, to be translated by the application.
- The web template has the screens of the platform from the start (users and roles, the audit log, and for host operators the tenants): the template depends on `@eolent/identity`, `@eolent/tenants` and `@eolent/audit` and registers them after the application's own modules. An application that moves to this version gets new menu entries for the people who hold the permissions; a screen of its own at one of their paths wins, with a warning in the browser's console. The checks that generate an application compare the host's platform operations with the description the kit ships.
- The deployment kit of a generated application (image, compose, backup and restore drill, deployment guide), the getting started page and the ticket-tracker tutorial, the stability policy.
