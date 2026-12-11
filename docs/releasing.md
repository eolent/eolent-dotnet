# Releasing the packages

Every `Eolent.*` package of this repository is released together, with one version (ADR 0004, lockstep). The release workflow (`.github/workflows/release.yml`) does everything up to the publication on every version tag, and publishes only when two switches are on. This page is the maintainer's guide; the gates that a release must pass are in the hub's [release checklist](https://github.com/eolent/eolent/blob/main/docs/release-checklist.md).

## What the pipeline does

| Step | Where | What it guarantees |
|---|---|---|
| Pack and check on every pull request | `ci.yml`, job `build` | every source project packs, and `build/check-packages.py` finds in every package: id with the reserved prefix `Eolent.`, authors, licence expression Apache-2.0, readme, icon (a PNG of 128 x 128 whose bytes are the ones pinned in `build/package-icon.sha256`), project URL, repository URL and commit, a symbol package |
| The module template generates, builds and tests a module | `ci.yml`, job `template` | the template follows the kernel |
| Licence scan of the dependencies | `ci.yml`, job `licences` | ADR 0005 |
| Pack, check, SBOM, attestation | `release.yml`, job `pack`, on a `v*` tag or a manual run | the tag equals the version in `Directory.Build.props`; the software bill of materials (CycloneDX, JSON) is built; where the repository is public, GitHub attests where each package was built (a signature without a key of ours) |
| Publish | `release.yml`, job `publish` | see below |

## The trademark gate

While no trademark clearance is recorded, **only an alpha prerelease can be released**: `build/check-release-version.sh` (a step of the `pack` job, before anything is built or installed, so a tag of any other version fails there, long before the publication) accepts `X.Y.Z-alpha.N` and nothing else. Only when the maintainer has recorded the clearance (a dated line headed "Clearance" at the end of the names and trademark issue in the maintainers' planning notes) and sets the repository variable **`TRADEMARK_CLEARED`** to `true` does a beta, a release candidate or a stable version pass. The variable lives in the repository's settings, so a tag cannot change it.

**What the gate is, and is not.** The gate step and the script run from the tagged commit, so the gate is a **review control**, not a barrier against a person who may push a commit and a tag: they could remove it in the commit they tag. What stands against that is, in order: a change to `.github/workflows/` or to the script is a change that the code-owners file sends to the maintainer for review (`.github/CODEOWNERS`, once branch protection requires it, which public repositories allow); the publication still needs `PUBLISH_ENABLED` and the approval of the `release` environment by the maintainer; and a tag ruleset can limit who may push `v*` tags (to be set when the repository is made public, plan item GL3). CI checks that the workflow calls the gate before it packs and that the gate step has no `if:` and no `continue-on-error:`, so removing or disabling the gate shows as a failing check on the pull request that does it. The rule itself has a self-test that CI runs on every pull request.

## The two switches that guard publication

1. The repository variable **`PUBLISH_ENABLED`** is `true`. Alpha prereleases (`X.Y.Z-alpha.N`) may be published before the trademark clearance (decision Q2 of 2026-11-25, recorded in the hub's [release checklist](https://github.com/eolent/eolent/blob/main/docs/release-checklist.md): the registry names and organisations are reserved or requested first, the clearance goes on in parallel; nuget.org decides a prefix reservation on its own schedule), so the variable is set when steps 1 to 3 of the one-time setup below are done. Every other version (beta, release candidate, stable) is stopped by the trademark gate above until `TRADEMARK_CLEARED` is set as well.
2. The **`release` environment** has a required reviewer (the maintainer). The publish job waits for their approval every time.

When both hold, the job asks nuget.org for a short-lived API key with **trusted publishing** (`NuGet/login`, the repository variable `NUGET_USER` names the nuget.org account that owns the prefix) and pushes the packages and their symbols. There is no long-lived API key in the repository or in its secrets.

## One-time setup (the maintainer, on the websites)

1. nuget.org: the account or organisation that owns the packages exists, and the prefix `Eolent.` is requested for it. This is the "reserved or requested first" of decision Q2: the request is made before the first push, and the answer is not awaited, because the reservation protects the namespace but is not a technical condition for pushing; the first push of an id fixes its owner, so all ids are pushed in one sitting.
2. nuget.org, Trusted Publishing: add a policy for the owner, with the repository `eolent/eolent-dotnet` and the workflow file `release.yml`, and the environment `release`.
3. GitHub, repository settings: create the environment `release` with the maintainer as required reviewer; add the repository variable `NUGET_USER` (the nuget.org user name, not an e-mail address).
4. Leave `PUBLISH_ENABLED` unset until steps 1 to 3 are done (in step 1, the request for the prefix has been made); then set it to `true`, so that the first alpha tag can be published by the workflow. (Exception: if nuget.org refuses a new package id through trusted publishing, the first push of each id may be made by hand. It keeps the controls of the release: the packages are the ones the release job produced for the tagged commit (downloaded from its run, never rebuilt), the version is an alpha, the API key is scoped to these package ids and expires within a day, the maintainer who approves the `release` environment is the person who pushes, the key is revoked afterwards, and the push is recorded in the release notes.)

## To release

1. Change `<Version>` in `Directory.Build.props` in a pull request, with the release notes, and set `build/hub-ref.txt` to the commit of `eolent/eolent` whose documents this release carries (the command line tool packs them for `search_docs`; the workflow checks out exactly that commit, so a build is reproducible). All checks green; the notes also list which of the known limitations in [stability](stability.md), section 8, are gone in this release.
2. Tag the merge commit `vX.Y.Z` (or `vX.Y.Z-alpha.N`) and push the tag. The tag must equal the version, or the workflow stops.
3. Read the `pack` job: the checked packages, the SBOM and the attestation are its artifacts. To rehearse, run the workflow by hand from the Actions tab (`publish` off): the artifacts are produced and nothing is pushed.
4. With `PUBLISH_ENABLED` on, approve the `release` environment. The packages appear on nuget.org after its validation.

The publish job also refuses to run unless the CI workflow has succeeded on the tagged commit (the release itself does not re-run the database tests). The attestation runs in its own job, so the build and the tests have no permission to write attestations. The signing of the attestation goes through the public Sigstore service, which sometimes answers 500 for a while: the attest step is tried a second time after a wait, and a second failure fails the job (rerun the failed jobs later).

Only a version tag publishes: a manual run publishes only when it was started from a tag and with `publish` on, never from a branch.

A published version cannot be changed or reused. A mistake is fixed with a new version, and the bad one is unlisted.

## Notes on the tools

- The tests of the release job use the same filter as the CI workflow (`Category!=Database`): every database test carries the trait `[Trait("Category", "Database")]`, and the data jobs of `ci.yml` run them.
- The SBOM tool is pinned (CycloneDX 6.3.2). `dotnet dotnet-CycloneDX --help` of that version: `-t` excludes test projects, `-dpr` disables the package restore (the restore of the job has run), `-fn` names the file.

## Known gaps

- **While the repository is private there is no build-origin attestation** (the step is skipped, not failed). A release made from a private repository therefore has the SBOM and nuget.org's repository signature, but not the attestation. Make the repository public, or have a plan with attestations, before the first release that should carry one.
- The two actions with write permissions in `release.yml` (`attest-build-provenance`, `NuGet/login`) are pinned to commit SHAs; the other actions use major tags. Pin them too when a Dependabot configuration updates the pins.

## Not done yet

- Signing the packages with a certificate of our own (nuget.org signs every package it accepts as the repository; the attestation proves the build origin).
- The architecture rules as a package that applications reference (plan item P0, next pull request).
