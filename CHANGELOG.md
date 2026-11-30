# Changelog

Every released version of the `Eolent.*` packages, newest first. While the version is `0.x` a breaking change is allowed but must be recorded here (ADR 0004); [docs/stability.md](docs/stability.md) says what each kind of change promises, and [docs/upgrade-notes-template.md](docs/upgrade-notes-template.md) is the shape of the notes of a release that needs work from you.

## Unreleased

### Breaking changes

Nothing has been published yet, but the version in `Directory.Build.props` is already `0.1.0-alpha.0`: a change that breaks an application written against the previous commit is listed here from now on, with the surface it belongs to (the names in the table of `docs/stability.md`).

- **The HTTP contract, permissions (the identity module): a grantor gives only what they hold** (finding S1 of the first security review; [ADR 0011](https://github.com/eolent/eolent/blob/main/docs/adr/0011-grants-within-the-callers-permissions.md), spec/permissions.md section 2). `POST /api/v1/roles/{roleId}/grants`, `PUT /api/v1/users/{userId}/roles/{roleId}` and `POST /api/v1/users` with `roleIds` now answer `403 Eolent.PermissionNotHeld` (one error item per permission) unless the caller holds every permission that is given; the administrator role needs a caller who holds every tenant permission, in practice an administrator, and so does taking it from a user. The refusal is audited as a denied attempt. **Upgrade:** a role manager who is not an administrator needs the permissions it delegates, in addition to `Identity.Roles.Grant` and `Identity.Users.AssignRoles`; administrators are not affected; there is no schema change. A change of what a caller holds takes effect within the cache of effective permissions (30 seconds by default, at most 60), so a role manager who has just been given the delegated permissions may be refused for that long. In code, `IdentityService` takes an `IPermissionChecker` and an `ICallerAccessor` (the module registers it, so only code that constructs it by hand changes), and a call without a current caller is refused.

### Added

- `eolent entity add --ui` writes a complete Czech block next to the English one: the sentences (nothing yet, changed meanwhile, remove this record) are translated, and the entity's own words (title, menu entry, field labels) are written out in English at the top of the block, marked, to be translated by the application.
- The web template has the screens of the platform from the start (users and roles, the audit log, and for host operators the tenants): the template depends on `@eolent/identity`, `@eolent/tenants` and `@eolent/audit` and registers them after the application's own modules. An application that moves to this version gets new menu entries for the people who hold the permissions; a screen of its own at one of their paths wins, with a warning in the browser's console. The checks that generate an application compare the host's platform operations with the description the kit ships.
- The deployment kit of a generated application (image, compose, backup and restore drill, deployment guide), the getting started page and the ticket-tracker tutorial, the stability policy.
