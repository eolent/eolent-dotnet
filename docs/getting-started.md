# Getting started

From an empty folder to an application that runs, that you can sign in to, and that answers for its tenant. About 20 minutes, most of it waiting for downloads (as an example only, not an expected duration: in one run, by one agent on one machine and network with a cold cache, about 3 minutes for `dotnet pack`, up to 5 for the first restore and about 2 for `npm install` in the web project. During the first restore nuget.org may time out on some packages and NuGet retries them, which shows as warnings; a restore that ends with an error or a missing-package message is **not** complete: run it again until it exits with 0: `echo $?` right after the command; the commands here hide the output, so the exit code is what tells). The [tutorial](tutorial-ticket-tracker.md) continues where this page ends.

> **Status: alpha.** The packages are on nuget.org and the web kit is on npm, as `0.2.0-alpha.10`. To use them, do the three commands at the end of step 2 and skip the rest of that step and the feed file in step 3. Every command here is run by [`build/check-tutorial.sh`](../build/check-tutorial.sh) in CI, except the blocks that say **Documented only**; those say why. CI builds the packages from a clone of this repository into a local feed (step 2), so the sources are what is proved; installing from nuget.org and npm was checked by hand on the published `0.1.0-alpha.1` (the templates, the tool, `eolent new Tickets --web`, the build and the tests of both projects, `npm install` of the web project).

What you get at the end: a .NET host with the kernel and the identity, tenants and audit modules; a PostgreSQL database with its first migration; and a local identity provider ([ZITADEL](https://zitadel.com), the *reference provider*) that signs people in and puts the tenant into their tokens.

## 0. What you need

- The .NET SDK named in [`global.json`](../global.json) (10.0).
- Docker with Compose v2 (the database and the reference provider run in it), `curl` and `jq`.
- `git`, to clone this repository.
- Node.js 22.18 or later, only for the web project, which the tutorial adds at the end. The web project is written by `@eolent/web` and its `@eolent/*` packages install from npm.

The commands are for bash or zsh. Two folders are named once and used everywhere:

```bash run
: "${EOLENT_DOTNET:=$HOME/src/eolent-dotnet}"   # your clone of eolent/eolent-dotnet
: "${WORK:=$HOME/eolent-work}"                  # where the feed, the tools and your application go
IDP="${IDP:-$EOLENT_DOTNET/deploy/reference-idp}"
mkdir -p "$WORK"
```

Documented only (a clone has to exist before anything can run; CI runs in the clone it was started in):

```bash documented
git clone https://github.com/eolent/eolent-dotnet.git "$EOLENT_DOTNET"
```

## 1. The reference identity provider

An Eolent host does not store passwords. It accepts the tokens of an OpenID Connect provider and takes the tenant from a claim (`tenant_id`). On your machine the provider is a local ZITADEL with a prepared organisation, **Acme**, whose users are `admin@acme.test` and `user@acme.test`; [its README](../deploy/reference-idp/README.md) says what it loosens and why it is for local use only.

Documented only (CI starts the provider before it runs this page, with the same two commands):

```bash documented
"$IDP/up.sh"          # fetches ZITADEL's compose files at the pinned version, generates secrets, starts it (about 30 seconds the first time)
"$IDP/bootstrap.sh"   # creates the project, the web application, the claim target and the organisation Acme, then checks a token
```

Ask it for a token (`login.sh` signs the person in without a browser and prints the access token; `--claims` prints what is in it instead). The claims are what the host will read:

```bash run
"$IDP/login.sh" admin@acme.test --claims | jq -r '.access_token | [.iss, (.tenant_id|length), .email] | @tsv'
```

```text output
http://localhost:8080	36	admin@acme.test
```

The `tenant_id` is a UUID (36 characters). The issuer, the audience, the tenant and the invitation of the first administrator are what `host-env.sh` hands to the host in step 5.

## 2. The packages, the templates and the command line

An application is made by `eolent new` from the **eolent-app** template; modules by `eolent module add` from **eolent-module**. Both are in this repository and on nuget.org. To use the published ones, run the three commands at the end of this step and go on to step 3. The commands below build the same packages from your clone into a feed folder and install the templates and the tool from it, which is what CI does to prove the sources:

```bash run
dotnet pack "$EOLENT_DOTNET/Eolent.sln" -c Release -o "$WORK/feed" > "$WORK/pack.log" 2>&1 || { tail -n 20 "$WORK/pack.log"; false; }
dotnet new install --force "$EOLENT_DOTNET/templates/eolent-app" "$EOLENT_DOTNET/templates/eolent-module" > /dev/null
dotnet tool install Eolent.Cli --tool-path "$WORK/tools" --add-source "$WORK/feed" --prerelease > /dev/null
dotnet tool install dotnet-ef --tool-path "$WORK/tools" > /dev/null
export PATH="$WORK/tools:$PATH"
eolent --help | head -n 1
```

```text output
eolent new <Name> [--eolentVersion <version>] [--tenancy single|multi] [--here] [--web]
```

`dotnet-ef` is what `eolent migrations add` calls. If you pack a second time under the same version, clear NuGet's copy of the old packages first (`dotnet nuget locals all --clear`), or the restore keeps using them.

From nuget.org, the whole step is these three commands (documented only: CI uses the feed above). Only prerelease versions exist, so `--prerelease` is what lets the tool install:

```bash documented
dotnet new install Eolent.Templates@0.2.0-alpha.10
dotnet tool install --global Eolent.Cli --prerelease
dotnet tool install --global dotnet-ef
```

## 3. Create the application

```bash run
cd "$WORK"
eolent new Tickets --tenancy multi --web > /dev/null
cd Tickets
```

`--tenancy multi` makes a platform for many tenants, with the tenants module and host operators, which this guide and the tutorial use (they create a second tenant). Without it the application is a **single deployment** (hub ADR 0017): one organisation, one built-in tenant, no tenants module and no host operators, the right choice when one company runs the application; [An application of one organisation](single-deployment.md) makes one, signs in and runs the conformance suite against it. `--web` also creates the web project, with `@eolent/web` run through npx (it needs Node.js 22.18 or later; leave `--web` out for an API-only application; `eolent web add` adds it later). Everything is in `Tickets/`: a solution, a host, a test project for the architecture rules, a `Dockerfile` and the `deploy/` folder (see the [deployment guide](../templates/eolent-app/content/DEPLOYMENT.md) the application carries), and `AGENTS.md`, which tells a coding agent (or you) the layout and the rules. The layout:

```
Tickets/
  src/Tickets.Host/        the one executable: Program.cs, HostContext.cs (the database), appsettings*.json, Migrations/
  tests/Tickets.Architecture.Tests/   the layer rules, checked on every build
  web/                     the web project (React on the Eolent kit); the tutorial puts the screens in it
  deploy/                  compose.yaml, .env.example, backup and restore scripts
  AGENTS.md  README.md  llms.txt      for a person and for an agent
```

A module (next page) adds `src/Tickets.<Module>/` with five projects, one per layer: Domain, Application, Contracts, Infrastructure, Api. The host references the modules and wires them in `Program.cs`; it contains no business code of its own.

If you built the packages into a feed in step 2, the application restores them from it. Skip this block when you installed from nuget.org: the default NuGet sources already have them.

```bash run
cat > nuget.config <<NUGET
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$WORK/feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
NUGET
dotnet restore src/Tickets.Host > /dev/null
```

## 4. The database and its first migration

The data layer never creates tables from the model in an application you deploy: the schema is a migration that you keep in source control. The database below listens on `127.0.0.1:DB_PORT`, 5433 when `DB_PORT` is unset; if `docker run` says the port is already allocated, export another `DB_PORT` here and in the host's terminal (step 5). Use only this database, never another application's. The first one:

```bash run
docker rm -f tickets-pg > /dev/null 2>&1 || true
docker run -d --name tickets-pg -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=tickets -p "127.0.0.1:${DB_PORT:-5433}:5432" postgres:17-alpine > /dev/null
until docker exec -e PGPASSWORD=postgres tickets-pg psql -h 127.0.0.1 -U postgres -d tickets -tAc 'select 1' > /dev/null 2>&1; do sleep 1; done
eolent migrations add Initial > /dev/null
ls src/Tickets.Host/Migrations/PostgreSql | grep -c Initial
```

```text output
2
```

`eolent migrations add` wrote the migration and its designer file under `src/Tickets.Host/Migrations/PostgreSql/`. Commit them. (SQL Server is the other provider: `--provider sqlserver`.)

## 5. Run it and sign in

The host is configured by environment variables (ASP.NET Core's `Section__Key` form). `host-env.sh` prints the ones that point it at the reference provider: issuer and audience, the first tenant **Acme**, the invitation of its first administrator `admin@acme.test`, a host operator, and `Identity__AutoProvision=false` (only invited people can sign in). In a **second terminal**, in `Tickets/`:

```bash background
export $("$IDP/host-env.sh")
export APP_CONNECTION="Host=127.0.0.1;Port=${DB_PORT:-5433};Username=postgres;Password=postgres;Database=tickets"
export ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5190
dotnet run --project src/Tickets.Host
```

<!-- check: wait-for http://127.0.0.1:5190/health/ready -->

In Development the host applies the application's migrations itself at start (while the application has no migration yet it builds the schema from the model instead, and a database made that way cannot be migrated later: drop it once after adding the first migration). In any other environment it applies nothing: `dotnet run -- --migrate` does it, once, and that is what the deployment guide's `migrate` service runs.

Back in the first terminal: the host answers `ready`, and a call without a token is refused.

```bash run
BASE=http://127.0.0.1:5190
curl -sS "$BASE/health/ready"; echo
curl -sS -o /dev/null -w '%{http_code}\n' "$BASE/api/v1/me/access"
```

```text output
{"status":"ready"}
401
```

Now sign in as the administrator. The first sign-in of `admin@acme.test` binds the invitation the host created at start (the identity module matches a person by the verified e-mail of the token), and `/api/v1/me/access` says who you are and what you may do:

```bash run
ADMIN=$("$IDP/login.sh" admin@acme.test)
curl -sS -H "Authorization: Bearer $ADMIN" "$BASE/api/v1/me/access" | jq -r '.tenantName, (.permissions | length > 10)'
```

```text output
Acme
true
```

The access response is the one call every client makes after sign-in: the tenant, and the list of permissions that user holds. The web project of the tutorial hides every button the list does not allow; the host refuses the call anyway.

A token lives for an hour. Ask for a new one the same way.

## 6. What the host exposes

```bash run
curl -sS "$BASE/openapi/v1.json" | jq -r '.paths | keys[]' | grep -E '^/api/v1/(users|roles|permissions|audit-logs|tenants)$'
```

```text output
/api/v1/audit-logs
/api/v1/permissions
/api/v1/roles
/api/v1/tenants
/api/v1/users
```

`/openapi/v1.json` is the description of the whole API; the web project generates its typed client from it. `/api/v1/permissions` is the catalogue of every permission of the installed modules (a role is a set of them), `/api/v1/audit-logs` is the audit log, and `/api/v1/tenants` is for the host operator. `/health/live` and `/health/ready` are the probes.

## Where next

- [The tutorial](tutorial-ticket-tracker.md): a ticket tracker with two entities, a second tenant, a read-only user, the audit entry, and the screens.
- [The deployment guide](../templates/eolent-app/content/DEPLOYMENT.md): the same application on a server.
- The hub's [module author guide](https://github.com/eolent/eolent/blob/main/docs/module-author-guide.md) and the conventions every module follows.

Stop the host with Ctrl-C in its terminal, and the database with `docker rm -f tickets-pg`. `"$IDP/up.sh" down` stops the reference provider and keeps its data; `"$IDP/up.sh" reset` deletes it.
