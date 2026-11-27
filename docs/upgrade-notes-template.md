# Upgrade notes: `<version>` (template)

Copy this file's headings into the notes of a release (the GitHub release and `CHANGELOG.md`). Delete a heading only when the answer is "nothing"; write "nothing" when a reader would wonder. The policy this serves is [stability.md](stability.md), section 3 and 7. Write for someone who has not read the pull requests.

**Release:** `<version>`, `<date>`. **Specification version:** `<MAJOR.MINOR>`. **Packages:** `Eolent.*` `<version>`; `@eolent/*` `<version>`.
**Upgrade from:** `<the earliest version these notes cover, and the one most people are on>`.

## Summary

Two or three sentences: what this release is, and whether the upgrade is **routine** (bump the versions, build), **needs a migration**, or **needs changes in your code**.

## Do I need a migration?

- **No**, or
- **Yes**: `eolent migrations add UpgradeEolent<Version> --provider postgresql` (or `sqlserver`: the application's provider) (the version as letters and digits, `010Alpha1` for `0.1.0-alpha.1`: the command accepts no dots or hyphens), then review the file. It is **additive** (a new table, a nullable column, an index: the previous host version keeps working against the new schema and a rollback of the host needs no restore) or **destructive** (it drops, renames or tightens something: say what, say what data is lost or rewritten, and say that a rollback needs the backup taken before the upgrade). Say how long it locks and whether it can run while the old host serves.

## Breaking changes

For each one: what changed, **why**, the replacement, and the change you make, with a before and after.

| Surface (see stability.md) | Was | Is now | What you change |
|---|---|---|---|
| | | | |

## Deprecations

What is deprecated in this release, the replacement, and the first release in which it may be removed (at least one minor release later).

## Changes to settings, `.env` and `deploy/`

New or renamed settings (`Section__Key` and the `.env` name), a new required key (and what the host does without it: it should refuse to start and name it), a changed service name or port.

## Changes to generated code

Files that `eolent new`, `module add` or `entity add` write differently now, why, and whether you want the change (a fix you want, an optional improvement). The diff, or how to see it: run the command with the same definition in a scratch folder.

## Web project

The kit versions to use, a regenerated client (`eolent web sync`), a changed export, a changed message key of the Czech and English texts.

## Fixes and additions

The rest, one line each, with the pull request.

## Security

Anything that was a vulnerability, how it could be used, who is affected, and whether you must **rotate** something. Leave a CVE or advisory link when there is one. A security fix may break the rules above; say so here.

## How to roll back

The order: restore the database from the backup taken before the upgrade (only if the migration was destructive), check out the previous version, `docker compose build`, `restore.sh` or `docker compose up -d`. A short list, not a reference to the guide.

## Checked by

What was run against a generated application on this version: the check scripts (`check-deployment-image.sh`, `check-compose.sh`, `check-backup-restore.sh`, `check-tutorial.sh`), the conformance suite and the data tests on PostgreSQL and SQL Server, and the one thing that was **not** (say so).
