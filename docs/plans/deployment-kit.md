# Plan: the deployment kit (GL4)

Status: proposed 2026-11-27. Item GL4 of the go-live plan (`GO-LIVE-PLAN.md` in the strategy repository, W2, blocker B5 "no way to run it for real", gate IP), with the minimal part of D21 (health checks, logs, telemetry). Builds on the template application (`eolent new`), the reference identity provider (`docs/plans/reference-idp.md`, which is **local use only** and is not part of this kit) and the web project (`docs/plans/entity-add-ui.md`).

## Why

A developer who has built an application with `eolent new` can run it on their machine. Nothing yet says how to run it for real: the generated host does not create its schema outside Development (the application owns migrations, `docs/data-layer.md`, and the template has none), it has no health endpoints, no container image, no compose file, no backup guidance, and logs are plain text. The exit of W2 asks for "a deployment from the guide runs on a test server". This plan is the smallest kit that makes that true and checkable: **one machine with Docker, a domain, an identity provider, and an application that comes up, migrates, serves HTTPS, is healthy, and can be restored from a backup**.

## What exists, what is missing

| Need | State |
|---|---|
| Schema in production | `EolentDatabase.MigrateAsync<TContext>` and `eolent migrations add|apply` exist; the template host calls `EnsureCreated` in Development only, so a Production host on an empty database fails; the first migration is not created for the developer |
| First tenant and administrator | `Tenants:Bootstrap` and `Identity:Bootstrap:HostOperators` create them at startup **after the migrations**, so the order is: migrate, then host |
| Health | none |
| Logs | `Microsoft.Extensions.Logging` to the console as text; no structure, no trace id in the line |
| Image, compose, TLS, web serving | none; the web project is a static site that the Vite dev server proxies (`/api`, `/openapi`) to the host |
| Backup and restore | none |
| Outbox pruning, scheduled maintenance | D18 minimal, a separate item of the same wave |

## Decisions (made here, change by editing this file)

1. **One machine, Docker Compose, PostgreSQL, a reverse proxy that does TLS.** Compose services: `postgres` (named volume, not published), `migrate` (the host image run once with `--migrate`), `host` (the host image, starts after `migrate` finished), `web` (the built web project served as static files) behind **Caddy**, which gets and renews the certificate for `SITE_ADDRESS` by itself and sends `/api/*` and `/openapi/*` to the host: the browser makes same-origin calls, as with the Vite proxy, so the host needs no CORS settings. Kubernetes, Helm, several host instances and blue-green are **not** in this item (the outbox dispatcher and the in-memory settings and feature stores need their own answers first: D18, the settings store).
2. **PostgreSQL only** (tier 1 of the data layer). SQL Server hosts follow the same `--migrate` and health contract but get no compose file here.
3. **The image is built from the generated application's own source**, from a `Dockerfile` that the template carries: restore in locked mode, publish, run on `mcr.microsoft.com/dotnet/aspnet:10.0-alpine` as a non-root user on port 8080 with `ASPNETCORE_ENVIRONMENT=Production`. Alpine because the health check of Compose needs `wget`, which busybox brings.
4. **Migrations are an explicit step, not something the host does at start.** The host gains `--migrate` (apply the migrations of its context and exit 0, or exit 1 with the reason); Compose runs it as `migrate` before `host`; `eolent migrations add Initial` writes the first migration and the deployment guide has it as step one (`eolent new` does not, because it needs the `dotnet-ef` tool). A host that starts against a database with **pending migrations** keeps serving nothing useful, so readiness (below) reports it.
5. **Two health endpoints, outside `/api/v1`, no authentication, no data:** `/health/live` (the process answers; 200) and `/health/ready` (the database answers a trivial query and no migration is pending; 200, else 503 with the names of what is wrong, never connection strings or exception text). They are infrastructure, not Eolent operations: no manifest entry, no OpenAPI path. Provided as `app.MapEolentHealth<TContext>()` in `Eolent.Kernel.AspNetCore`/`Data`, so every application has the same contract.
6. **Logs: the built-in JSON console formatter** in Production (`appsettings.Production.json` of the template), with scopes, so every line carries the trace id; no Serilog (a dependency that the built-in formatter makes unnecessary here). **Telemetry: OpenTelemetry, off until configured**: when `OTEL_EXPORTER_OTLP_ENDPOINT` is set the host exports traces (ASP.NET Core, HTTP client, Npgsql) and metrics over OTLP; with nothing set nothing is exported and nothing is started. The packages are Apache-2.0 (ADR 0005).
7. **Secrets are environment variables from an `.env` file that is not committed** (`.env.example` lists them: `SITE_ADDRESS`, `POSTGRES_PASSWORD`, `AUTHENTICATION_AUTHORITY`, `AUTHENTICATION_AUDIENCE`, the first tenant's settings, the web client id and scope). The guide says what must not be left at a default. A secret store is out of scope.
8. **Backup is `pg_dump` in the custom format** to a folder, with a retention in days, and **a restore drill** that restores the newest dump into a scratch database next to the live one, checks it (the migration history, the row counts of the tenant and identity tables, the audit table), prints PASS or FAIL and drops the scratch database. Off-host copies, point-in-time recovery and encryption are named in the guide as the operator's job, with the commands that would do them; the drill is the proof that the dump can be read.
9. **The identity provider is not part of this compose file.** A production provider is the operator's (ZITADEL's own deployment guide, or another): `AUTHENTICATION_AUTHORITY` is its https issuer and the template's "Sign in in production" section (GL2a) says what the application needs from it. The reference provider stays local.

## Steps (one pull request each, merged before the next)

**GL4a, health, logs, telemetry (D21 minimal).** `MapEolentHealth<TContext>()`, the JSON console in Production, opt-in OpenTelemetry, wired in the template host; tests: live is 200 without a database, ready is 503 with a named reason when the database is down or a migration is pending and 200 when neither, no connection string in any body; the architecture tests and the OpenAPI golden files do not change.

**GL4b, migrate and image.** The host's `--migrate`; `Dockerfile` and `.dockerignore` in the template; `eolent migrations add Initial` documented and tested in the template check (the generated application builds, gets its first migration, and `--migrate` applies it to a PostgreSQL); the image builds in CI.

**GL4c, compose, Caddy and the web image.** `deploy/compose.yaml`, `deploy/Caddyfile`, `deploy/.env.example` and the web project's `Dockerfile` (a node build stage, the static files into a Caddy image) in the template (`eolent web add` adds the web part); `eolent new` keeps its output small: the `deploy/` folder is part of the `eolent-saas` template.

**GL4d, backup and restore.** `deploy/backup.sh`, `deploy/restore-drill.sh`, `deploy/restore.sh` in the template, with their documentation.

**GL4e, the proof and the guide.** `DEPLOYMENT.md` of the generated application (the reference deployment guide: prerequisites, the steps in order, TLS and DNS, the first tenant, upgrades (new image, `migrate`, `host`), backups and the drill on a schedule, logs, health and telemetry, the security checklist) and a CI job: generate an application, build its images, bring the compose stack up with a test address and a placeholder https authority, check `/health/ready`, check that an unauthenticated call is 401, check that the first tenant exists (`Tenants:Bootstrap`), take a backup, **delete the database volume**, start again, restore, and check the tenant is back; the drill must say PASS. A real server run is part of the stranger test (GL9): the guide is the document that run follows.

## What this does not do

- A secrets manager, Kubernetes manifests, several host instances, blue-green or zero-downtime upgrades (a restart of `host` is a short outage; the guide says so).
- Deploying the identity provider (the operator's; the reference setup is for local use).
- Outbox pruning and scheduled maintenance (D18 minimal), file storage (D19), schema-per-tenant (D20).
- SQL Server compose, Windows containers, an ARM-specific guide (the images are multi-arch bases, nothing more is promised).
- Point-in-time recovery and encrypted off-host backups: described in the guide, not scripted.

## Risks

- **The first migration is a developer step.** A guide that forgets it gives an empty database and a host that is never ready; the readiness endpoint says "pending migration" and the CI job starts from a generated application whose first step is that migration, so the guide is the tested path.
- **TLS needs DNS.** The CI job uses a plain-http address; the Caddy configuration for a real domain is the same file with `SITE_ADDRESS` set, and is checked on the test server of the stranger test, not in CI.
- **A container's health check and the readiness endpoint answer different questions.** Compose uses `/health/live` for the host's own check (a restart loop on a database outage would be worse than waiting) and `/health/ready` is for the proxy and the operator.
