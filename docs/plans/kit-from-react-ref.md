# The web kit in CI from a pinned eolent-react commit

Status: plan (2026-12-16). Asked for after the 0.2.0-alpha.11 release.

## Why

Two CI jobs take the web kit (`@eolent/*`) from npm at the version of this repository:

- `templates for an application (local feed)`: step 9 of `build/check-templates-external.sh` generates applications with `--web` and runs the checks their `AGENTS.md` lists (`npm ci` with the template's lock file among them);
- `reference identity provider`: `build/check-tutorial.sh` runs `docs/getting-started.md` and the tutorial as written, and `eolent new --web` runs `npx @eolent/web@<version>`.

A release pull request raises the version before the kit of that version is on npm, so both jobs fail until eolent-react is published, and the releases must go in order (react first). eolent-kotlin does not have this: its CI packs eolent-react at the commit in `react-ref.txt` and uses those packages, so its release pull request is green before anything is published. The `web project` job here packs eolent-react too, but its `main`, with a read token, not a pinned commit.

## What changes

1. **`build/react-ref.txt`** holds the 40-character commit of eolent/eolent-react whose kit this version is checked against, as `build/hub-ref.txt` does for the hub. A check in the `build` job: the version of `@eolent/web` at that commit equals `<Version>` of `Directory.Build.props`. So a release pull request moves the ref to eolent-react's release commit, in the same pull request, and a commit between releases points at a kit of the released version.
2. **`build/serve-kit.sh <folder of tarballs>`** starts a local npm registry (Verdaccio, pinned) that serves the packed `@eolent/*` packages and passes every other package through to npmjs.org, and points npm at it (`NPM_CONFIG_REGISTRY` in `GITHUB_ENV`). npm replaces the registry host of the lock file's `resolved` addresses with the configured one, so `npm ci`, `npm install` and `npx @eolent/web@<version>` run **as written**, and a lock file's `integrity` of an `@eolent` package is checked against the packed bytes (the template's lock file is written from the same packed tarballs, `pnpm web:lock` of eolent-react).
3. **The jobs** `templates for an application`, `reference identity provider` and `web project` check out eolent-react at the ref without a token (eolent/eolent-react has been public since 2026-12; the read token dates from when it was private), pack it (`pnpm check:packages`) and serve the kit before their checks. `web project` drops `EOLENT_REACT_READ_TOKEN` and its "not a gate" branch: it is a gate.
4. **After a release** a new workflow, `published.yml`, runs the same document and template checks with nothing but the published packages (npmjs.org and nuget.org, no local registry, no feed of its own): on a published release (the tag's release run finished) and every night. It proves that what people install works; it does not block a pull request. A failure opens an issue.

## Not in this plan

- eolent-kotlin keeps `react-ref.txt` and `EOLENT_WEB_PACKAGE`; a `published.yml` there is a follow-up of its own.
- `build/check-compose.sh` and `build/check-web-template.sh` keep their tarball arguments; they get the packed folder as today.

## Done when

- A pull request that raises the version (with the ref at eolent-react's release commit) is green before the kit is on npm.
- `published.yml` runs green on 0.2.0-alpha.11 from npm and nuget.org.
- `docs/releasing.md` step 1 says to move `build/react-ref.txt` with the version.
