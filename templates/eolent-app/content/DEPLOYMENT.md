# Deploying AppPrefix

<!--#if (AuthOwn)-->
This is the reference deployment: **one machine with Docker**, PostgreSQL, the host, and Caddy in front of them with HTTPS. It is what `deploy/` sets up. The host issues and checks its own tokens, so the deployment needs a signing key and no identity provider.
<!--#else-->
<!--#if (Single)-->
This is the reference deployment: **one machine with Docker**, PostgreSQL, the host, and Caddy in front of them with HTTPS and the web project. It is what `deploy/` sets up. What the checks of the Eolent repository run on a generated application is: the first migration, the images, the start of the stack in order, readiness, the proxy and the web project (plain http), a backup taken while the application writes, the restore drill, and the recovery after the database volume is deleted. What they do **not** run, and you should try once on your machine before you rely on it: a real domain and its certificate, the cron example, an upgrade and a rollback, signing in at your identity provider. It is not high availability: a restart of the host is a short outage, and there is one database. That is the right size for a first deployment and for many small ones. See "What this does not cover" at the end.
<!--#else-->
This is the reference deployment: **one machine with Docker**, PostgreSQL, the host, and Caddy in front of them with HTTPS and the web project. It is what `deploy/` sets up. What the checks of the Eolent repository run on a generated application is: the first migration, the images, the start of the stack in order, readiness, the first tenant in the database, the proxy and the web project (plain http), a backup taken while the application writes, the restore drill, and the recovery after the database volume is deleted. What they do **not** run, and you should try once on your machine before you rely on it: a real domain and its certificate, the cron example, an upgrade and a rollback, signing in at your identity provider, and the host operator steps. It is not high availability: a restart of the host is a short outage, and there is one database. That is the right size for a first deployment and for many small ones. See "What this does not cover" at the end.
<!--#endif-->
<!--#endif-->

## What you need

- **A machine** running Linux with Docker Engine and the Compose plugin (`docker compose version` works), ports 80 and 443 reachable from the internet, and a few gigabytes of disk. A small virtual server is enough to start.
- **A domain name** that points at the machine (an `A` or `AAAA` record). Caddy gets and renews the certificate by itself; for that it must be able to answer on port 80 and 443.
<!--#if (AuthOwn)-->
- **A signing key** for the host's tokens: at least 32 random bytes (`openssl rand -base64 48`), kept in `.env` and nowhere else. The application's login (which accounts exist, how a password is checked) is the application's own.
<!--#else-->
<!--#if (Single)-->
- **An identity provider** of yours (ZITADEL, Keycloak, Entra ID, ...). It is not part of this setup: the reference provider of `deploy/reference-idp` in the Eolent repository is for local use only. What the application needs from it is in "Sign in in production" of [docs/agents/sign-in.md](docs/agents/sign-in.md): JWT access tokens, `email` and `email_verified`, the audience of your API, a public client for the web project (authorization code with PKCE, `offline_access`) with the redirect URI `https://<your domain>/callback` and the post-logout redirect URI `https://<your domain>`.
<!--#else-->
- **An identity provider** of yours (ZITADEL, Keycloak, Entra ID, ...). It is not part of this setup: the reference provider of `deploy/reference-idp` in the Eolent repository is for local use only. What the application needs from it is in "Sign in in production" of [docs/agents/sign-in.md](docs/agents/sign-in.md): JWT access tokens, a `tenant_id` claim for a user of a tenant, `email` and `email_verified`, the audience of your API, a public client for the web project (authorization code with PKCE, `offline_access`) with the redirect URI `https://<your domain>/callback` and the post-logout redirect URI `https://<your domain>`.
<!--#endif-->
<!--#endif-->
- **On your own machine**, once, before the first deployment: the first database migration.

## 1. The first migration (your machine)

The application owns its migrations. Nothing creates the database schema in Production until you have one:

```bash
dotnet tool install --global dotnet-ef        # once
eolent migrations add Initial                  # writes src/AppPrefix.Host/Migrations/PostgreSql
git add -A && git commit -m "The first migration"
```

Commit the `packages.lock.json` files too (they come from `dotnet restore`; the image restores in locked mode). Every later change of an entity needs a migration of its own (`eolent migrations add <Name>`).

## 2. Put the application on the machine

Clone your repository on the machine (or copy it), then go to the deployment folder:

```bash
git clone <your repository> app && cd app/deploy
cp .env.example .env
chmod 600 .env
```

The Eolent packages come from nuget.org and the web kit from npm, so the build needs nothing prepared. Only if you build the packages yourself from code that is not released: put the `.nupkg` files in a folder `.nuget-feed` next to the solution and let `nuget.config` name it (`<add key="local" value="./.nuget-feed" />`); the `Dockerfile` copes with that folder.

## 3. Fill in `deploy/.env`

`.env` holds secrets. It is not committed (`.gitignore`) and should be readable by you only.

| Variable | What to put | Where it comes from |
|---|---|---|
| `SITE_ADDRESS` | the domain, for example `app.example.com`; `:80` is plain http, for a test | your DNS |
| `WEB_CONNECT_ORIGINS` | optional, for the web project: the https origins of outside services that its screens call from the browser, space-separated, no wildcard and no path (`https://maps.example.com`); added to `connect-src` of the Content-Security-Policy. The web image checks the value when it starts (`scripts/start-web.sh`) and exits with status 1, naming the value, on one that is not an origin (`https://host` or `https://host:port`, or `http://localhost` for a test); it applies each value that passes to `connect-src`. A `command:` in `compose.yaml` that replaces the image's own command skips the check and leaves `connect-src` without the origins. Empty: the screens call this site only | you |
| `POSTGRES_PASSWORD` | a long random password, **hexadecimal only** (`openssl rand -hex 24`): it goes into a connection string | you |
<!--#if (AuthOwn)-->
| `TOKENS_SIGNINGKEY` | at least 32 random bytes (`openssl rand -base64 48`): the host signs and checks its tokens with it; changing it signs everybody out; the host does not start with a missing or short key | you |
<!--#else-->
| `AUTHENTICATION_AUTHORITY` | the **https** issuer of your identity provider | the provider |
| `AUTHENTICATION_AUDIENCE` | the id of your API at the provider (the `aud` the tokens carry) | the provider |
| `WEB_CLIENT_ID`, `WEB_SCOPE` | the web client's id, and its scopes: `openid profile email`, the scope that puts the audience into the access token, and `offline_access` | the provider |
<!--#endif-->
<!--#if (!Single)-->
<!--#if (AuthOwn)-->
| `TENANT_BOOTSTRAP_ENABLED`, `TENANT_ID`, `TENANT_SLUG`, `TENANT_NAME` | the first tenant (see step 5); `TENANT_ID` is the id of the application's one tenant, or empty for a generated one | you |
<!--#else-->
| `TENANT_BOOTSTRAP_ENABLED`, `TENANT_SLUG`, `TENANT_NAME`, `TENANT_ADMINISTRATOR_EMAIL` | the first tenant and the **verified** e-mail address of its administrator (see step 5) | you |
| `HOST_OPERATOR_ISSUER`, `HOST_OPERATOR_SUBJECT` | the `iss` and `sub` of your own token, to create further tenants through the API (optional) | the provider |
<!--#endif-->
<!--#else-->
<!--#if (!AuthOwn)-->
| `ADMINISTRATOR_EMAIL` | the **verified** e-mail address of the first administrator (see step 5); required, `docker compose up` refuses to start without it | you |
<!--#endif-->
<!--#endif-->
<!--#if (AuthOwn)-->
| `COMPOSE_PROFILES` | `api` (the default: Caddy proxies `/api` and `/openapi`), or `web` when the application has a web project in `web/` (Caddy then serves it and proxies the same) | |
<!--#else-->
| `COMPOSE_PROFILES` | `web` (the public service with the web project); remove the line if the application has no `web/` folder | |
<!--#endif-->
| `OUTBOX_RETAIN_DELIVERED` | how long the host keeps the events it has delivered before it deletes them (`7.00:00:00`, seven days, when empty; `0` keeps them for ever) | you |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | where to send traces and metrics, or nothing | your collector |
| `OTEL_SERVICE_NAME` | the service name in the telemetry (the application's name when empty) | you |

## 4. Start it

```bash
docker compose up -d --build
docker compose ps
```

<!--#if (AuthOwn)-->
What happens, in this order: `postgres` starts and becomes healthy; `migrate` (the host image run with `--migrate`) applies the migrations and exits; only then `host` starts; `caddy` gets the certificate and proxies `/api` and `/openapi` to the host. Only `caddy` is published.
<!--#else-->
What happens, in this order: `postgres` starts and becomes healthy; `migrate` (the host image run with `--migrate`) applies the migrations and exits; only then `host` starts; `caddy` serves the web project, gets the certificate and proxies `/api` and `/openapi` to the host. Only `caddy` is published.
<!--#endif-->

Check it:

```bash
docker compose ps                                                           # migrate: exited (0); the others: running (healthy)
docker compose exec host wget -qO- http://localhost:8080/health/ready       # {"status":"ready"}
<!--#if (AuthOwn)-->
curl -s -o /dev/null -w '%{http_code}\n' https://app.example.com/             # 404: only /api and /openapi are served
<!--#else-->
curl -I https://app.example.com/                                            # 200, with a certificate
<!--#endif-->
<!--#if (AuthOwn)-->
<!--#if (Single)-->
curl -s -o /dev/null -w '%{http_code}\n' https://app.example.com/api/v1/audit-logs   # 401: the API needs a token
<!--#else-->
curl -s -o /dev/null -w '%{http_code}\n' https://app.example.com/api/v1/tenants   # 401: the API needs a token
<!--#endif-->
<!--#else-->
curl -s -o /dev/null -w '%{http_code}\n' https://app.example.com/api/v1/me/access   # 401: the API needs a token
<!--#endif-->
```

`/health/ready` is deliberately not reachable from outside (Caddy does not route `/health`); you read it inside the network, as above. When the host is not ready the body is a status and reason codes (`database_unreachable`, `migrations_pending`, `not_ready`), and the log of the host says why.

If `migrate` does not finish, read its log (`docker compose logs migrate`): the reason is the first thing it prints (no migration yet, a database that was made from the model, a database that does not answer).

<!--#if (AuthOwn)-->
<!--#if (Single)-->
## 5. The first sign-in

There is no tenant to create: the application's data belongs to its built-in tenant (`Eolent:Tenancy:BuiltInTenantId` in `appsettings.json`, chosen when the application was made; keep it). Nobody is invited: the sign-in is the application's own (its login use case issues a token with `IOwnTokenIssuer.Issue(accountId, null)`, a user of the built-in tenant), and what a signed-in account may do is what the application's `OwnGrantStore` says.
<!--#else-->
## 5. The first tenant and the first sign-in

Set `TENANT_BOOTSTRAP_ENABLED=true` (with the id, slug and name of step 3) **before the first start**: it is `false` in `.env.example`, and with it off the host creates no tenant. With it on, the host creates the first tenant at its start, while there is none, and logs its id. Nobody is invited: the sign-in is the application's own (its login use case issues a token with `IOwnTokenIssuer.Issue(accountId, tenantId)`), and what a signed-in account may do is what the application's `OwnGrantStore` says.
<!--#endif-->
<!--#else-->
<!--#if (Single)-->
## 5. The first administrator and the first sign-in

Set `ADMINISTRATOR_EMAIL` **before the first start**. The host invites that address with the administrator role at its start, unless a person with that address exists already (so a restart never gives the role back). The person signs in at your identity provider with that address, **verified**, and is bound to the invitation: they become the administrator. An unverified address never binds. Anyone else needs an invitation from that administrator (`POST /api/v1/users`) before they can sign in: nobody signs themselves in (`Identity:AutoProvision` is off).

There is no tenant to create and no host operator: the application's data belongs to its built-in tenant (`Eolent:Tenancy:BuiltInTenantId` in `appsettings.json`, chosen when the application was made; keep it), and your identity provider needs no `tenant_id` claim.
<!--#else-->
## 5. The first tenant and the first sign-in

Set `TENANT_BOOTSTRAP_ENABLED=true` (with the slug, name and administrator's e-mail of step 3) **before the first start**: it is `false` in `.env.example`, and with it off the host creates no tenant. With it on, the host creates the first tenant at its start and an **invitation** for `TENANT_ADMINISTRATOR_EMAIL`. The person signs in at your identity provider with that address, **verified**, and is bound to the invitation: they become the tenant's administrator. An unverified address never binds. Anyone else needs an invitation from that administrator (`POST /api/v1/users`) before they can sign in: nobody signs themselves in (`Identity:AutoProvision` is off).

Your identity provider must put the tenant's id into that person's tokens as the `tenant_id` claim; the host logs the id of the tenant it created. A host operator (set `HOST_OPERATOR_ISSUER` and `HOST_OPERATOR_SUBJECT` once) creates further tenants with `POST /api/v1/tenants`.
<!--#endif-->
<!--#endif-->

## 6. Upgrades and rollbacks

```bash
cd app && git pull
cd deploy
# change APP_VERSION in .env to a new tag (for example the date), then:
docker compose up -d --build
```

`migrate` runs first and applies the new migrations; then the host is replaced. **While the new image builds and `migrate` runs, the old host keeps serving against the schema as it is being changed**, so a migration that the old code cannot live with (a column it still reads is dropped, a required column is added) fails requests during that window: split such a change over two upgrades (add first, remove later). **The host is down for the few seconds of its restart.** Take a backup before an upgrade (step 7).

The `Dockerfile` sets `PGGSSENCMODE=disable`: without it the Alpine image crashed now and then at its first database call (exit code 139; the cause was confirmed on arm64). As a precaution, keep it if you change the image or deploy the application another way.

To go back to the previous code, check out the previous tag (`git checkout <previous tag>` in `app/`), set `APP_VERSION` in `.env` to that tag, and run `docker compose up -d --build` in `deploy/` (Compose builds from whatever is checked out, so a rollback that only changes `APP_VERSION` would build the new code under the old tag). **Migrations only go forward, and the old code then runs against the newer schema.** That is safe only if the migrations since that tag were **additive** (a new table, a new nullable column, a new index). If one of them dropped, renamed or changed what the old code reads or writes, the rolled-back host fails its requests: restore the backup you took before the upgrade (`restore.sh`) **with** the previous version instead, and accept that what was written since the backup is lost. `restore.sh` runs `migrate` with the image of the version that is checked out and tagged in `.env`, so do the checkout and set `APP_VERSION` first, then `docker compose build`, then `restore.sh`.

**A new version of the web project reaches an open page** (this applies once the application has a web project: `eolent web add`; without one there is nothing to reload). From the kit release that carries the notice, the kit's shell shows a "new version available" notice with a _Reload_ button when the page runs an older build than the deployed one: the web template writes a build id into the bundle and into `version.json`, and the page reads that file (never from a cache) when its tab is visible again and every ten minutes. The `web/Caddyfile` of the web project (not `deploy/Caddyfile`, which only proxies the API) makes this work: it revalidates everything but `/assets/` (`Cache-Control: no-cache`) and keeps the hashed files under `/assets/` for a year (`immutable`). If a proxy or CDN of your own sits in front of the site, it must pass those headers as they are, or revalidate `index.html` and `version.json`, and must never cache either of them; a shared cache that holds an old `index.html` would also hold an old `version.json`, and the notice would never appear. Before that release nothing changes: an open page keeps the old build until it is reloaded, as today. The changelog of the web template says which release carries the notice, and then `eolent-web upgrade` moves the changed template files (`Caddyfile`, `vite.config.ts`, `src/App.tsx`, `src/vite-env.d.ts`) when you have not edited them and lists the ones you have.

## 7. Backups, and proof that they can be restored

Run these in `deploy/` (with `bash`, because the files may not be executable after generation).

```bash
bash backup.sh                      # deploy/backups/app-<time>.dump, .counts (the manifest) and .sha256; deploy/key-backups/app-<time>.keys.tar (the key ring); 14 days kept
bash restore-drill.sh               # restores the newest dump into a scratch database: PASS or FAIL
```

- **`backup.sh`** takes a consistent dump while the application runs: the dump and the row counts of the manifest come from one snapshot. `--to <folder>` and `--keep <days>` change the folder and the retention; the time stamp in the file name orders the dumps.
- **The key ring is half of the backup.** Secrets that the application stores (secret settings, webhook signing secrets) are encrypted with the Data Protection keys on the volume `keys` (`Eolent:DataProtection:KeysPath`), which is kept apart from the database on purpose: a dump alone does not reveal them. `backup.sh` copies the key ring at each backup into **a folder of its own**, `deploy/key-backups` (`--keys-to`), never next to the dumps; the drill FAILs without the copy, and `restore.sh` adds it back to the volume before the host starts (keys already there stay; `--keys-from` names another folder) and refuses a dump without its copy unless you say `--without-keys` (a dump from before the key ring was backed up). Copy the two folders off the machine to **different places with different access**: whoever holds a dump and its key ring can read the secrets. To make the key copies harmless on their own, set `Eolent:DataProtection:CertificatePath` (and `CertificatePassword`) so the key files are encrypted with a certificate that you keep in a third place. **A dump without its key ring restores every row but no secret**: the operators would have to set each secret again. Never delete a key from the volume by hand.
- **Files of records** (an application with the files module, where people attach files) are on the volume `files`. `backup.sh` copies them into `deploy/backups/files`, next to the dumps, each file **once** for all the dumps that list it (`app-<time>.dump.files`), so fourteen backups do not hold fourteen copies; a copy goes when no kept dump lists it. If a file cannot be copied, the script writes the dump, says `INCOMPLETE`, exits with an error and removes no older backup. **`backup.sh` does not read the copies it already has again**, so a copy that the backup disk damaged later is found by the drill and not by the backup: that is one more reason to run the drill after every backup. The drill compares every file with its checksum, and `restore.sh` checks them before it changes anything and puts them back before the host starts; with one missing or damaged it refuses, unless you say `--without-files`. The files are not encrypted by the application: they are as safe as the disk they are on. Nothing scans them for viruses unless your application adds a scanner.
- **Files of records in an S3-compatible bucket.** To keep the files in a bucket instead of the volume (several hosts, or a store you already run), set in `.env` `FILES_FOLDER=` (empty), `FILES_S3_BUCKET`, and as the store needs them `FILES_S3_ENDPOINT` (a store that is not AWS), `FILES_S3_REGION`, `FILES_S3_PREFIX`, `FILES_S3_PATHSTYLE=true` and the keys `FILES_S3_ACCESSKEY` and `FILES_S3_SECRETKEY` (both empty: the credentials of the machine, for example an AWS role). The host does not start when it cannot write, read and remove an object in the bucket. **The switch is for an application that has no files yet.** Files already on the volume `files` are not moved, and nothing in Eolent moves them: after the switch their rows point at keys that are not in the bucket, so opening one fails as a store failure. To switch an application that has files, stop the host and copy the files that have a row in `eolent_files` (and only those: content of removed files still waiting for the cleanup, and the remains of failed uploads, have no row and are not needed) from the volume to the bucket. The key of a file is `<tenant>/<name>` with no prefix set and `<prefix>/<tenant>/<name>` with one (no slash at either end of the prefix); the volume holds the same file as `<tenant>/<first two characters of name>/<name>`, so the folder in the middle goes. Then check that every row has an object under its key **and that its size and checksum equal the file's** (for example by comparing a SHA-256 of each file with one of the object read back; the bucket's own checksum is not the same thing for an object copied in parts), and only then switch and start the host. **The files are then not in the backup**: `backup.sh` says so each time, copies no file, and the drill and `restore.sh` do not check or restore them. The bucket needs its own protection: turn on **versioning**, and add two lifecycle rules (on AWS, under the bucket's _Management_): **expire noncurrent versions** at least 7 days after they became noncurrent, and no sooner than the oldest database backup you may restore, and **abort incomplete multipart uploads** after 7 days. The application keeps removed content 7 days and then deletes it; in a versioned bucket that only adds a delete marker, so without the first rule the bucket grows without limit, and the count of the rule starts at that delete (content is kept at least 14 days from the removal of its row). The application aborts an upload it could not finish; the second rule is for the ones a crash leaves, which are not objects and which the cleanup cannot list. Without versioning, a file deleted or overwritten in the bucket is gone for good and a restore of the database to an earlier moment finds no file that was removed since. Grant the application's keys the rights to list, read, write and delete objects in the bucket (under its prefix) and nothing else. The files are not encrypted by the application: turn on the bucket's own encryption.
<!--#if (Single)-->
- **`restore-drill.sh`** is the proof. It restores into a scratch database next to the live one (the live data is never touched) and says PASS only when the checksum, the restore, the latest migration and the row count of every table match the manifest and the key ring is there. **A backup that was never restored is a hope: run the drill after every backup.**
<!--#else-->
- **`restore-drill.sh`** is the proof. It restores into a scratch database next to the live one (the live data is never touched) and says PASS only when the checksum, the restore, the latest migration and the row count of every table match the manifest, the key ring is there and a tenant exists. **A backup that was never restored is a hope: run the drill after every backup.**
<!--#endif-->
- **Schedule them.** For example, in `/etc/cron.d/app-backup` (a backup every night and the drill right after). Both write to a log, and the `||` part prints one line **only when something failed**, which is the one thing cron mails (to the address in `MAILTO`, if the machine can send mail) or you see in a monitoring of cron's output:

  ```
  MAILTO=you@example.com
  30 2 * * *  deploy  cd /home/deploy/app/deploy && { bash backup.sh && bash restore-drill.sh; } >> /var/log/app-backup.log 2>&1 || echo "The backup or the restore drill FAILED on $(hostname): see /var/log/app-backup.log"
  ```

  Without a mailer, watch the log yourself (`grep FAIL /var/log/app-backup.log`) or have your monitoring read the exit status of that command. A failure nobody is told about is no better than no backup.
- **Copy them off the machine.** A backup on the machine that fails is gone with it. Copy `deploy/backups` (with its folder `files`, when there is one) somewhere else after the backup, for example `rsync -a deploy/backups/ backup-host:/srv/app-backups/` or `rclone copy deploy/backups remote:app-backups`. Copy `deploy/key-backups` too, **to another place than the dumps**. The dumps hold all your tenants' data: encrypt them in transit and at rest (for example `age` or your storage's own encryption), and limit who can read the folder.
- **Point-in-time recovery** (WAL archiving) is not part of this kit. If losing a day of data is too much, add it at the PostgreSQL level (pgBackRest or WAL-G) and keep these dumps as the simple second line.
- **Recovering** (a lost disk, a bad change, a new machine): install the stack as in steps 2 to 4 on the new machine, copy a dump with its `.counts` and `.sha256` there (and its `.files` and the folder `files`, when the application stores files), then

  ```bash
  docker compose up -d postgres
  bash restore.sh /path/to/app-<time>.dump     # asks you to type the name of the database; --yes is for scripts
  ```

  `restore.sh` checks the checksum and that the file is a readable archive, **then** stops the host, drops and recreates the database, restores it, runs the migrations (a current dump needs none; an older one is brought forward) and starts the host again. Practise this once on a spare machine before you need it.

## 8. Logs, health and telemetry

- **Logs** are JSON, one line each, on the container's output: `docker compose logs -f host`. A line written while a request runs carries its `TraceId`, the id that the error response of that request quotes as `traceId`: that is how a support reference becomes the lines of the host. Docker keeps these logs per container; set a log driver or rotation in `compose.yaml` (`logging:`) for a long-running machine, or ship them with your usual agent.
- **Health**: `/health/live` (the process answers; the image's `HEALTHCHECK` calls it, so `docker compose ps` shows the host as `healthy`; Compose needs no `healthcheck:` block of its own for the host) and `/health/ready` (the database answers and no migration is pending).
- **The outbox does not grow for ever**: every event the application publishes is a row in `eolent_outbox` until it is delivered, and delivered rows are deleted by the host after `OUTBOX_RETAIN_DELIVERED` (seven days) in batches, once an hour; a log line says how many went. A row that is waiting, has failed or is **dead** is never deleted: a dead one is logged as an error when it dies and stays for you to look at (`select id, type, attempts, last_error from eolent_outbox where dead`).
- **Telemetry**: set `OTEL_EXPORTER_OTLP_ENDPOINT` (and `OTEL_SERVICE_NAME`) in `.env` and the host exports traces and metrics over OTLP; with nothing set, nothing is exported.

## E-mail

If a module sends e-mail (the mail module is installed), the application sends nothing until the operator sets a relay: `Mail.Smtp.Host`, `Port`, `Security`, `User` and `Password`, and `Mail.Sender.Address`, through the settings API as a settings administrator. Until then every queued message ends `Failed / not-configured`. `Mail:DevRelay` is for development only and is ignored here. The table of settings, and a relay on a private network (`AllowedNetworks` for the client `mail`): [docs/agents/mail.md](docs/agents/mail.md).

## 9. A checklist before you let people in

- [ ] `.env` is not in git and is readable by you only; the database password is long and random.
<!--#if (AuthOwn)-->
- [ ] `TOKENS_SIGNINGKEY` is long and random, is in `.env` only, and is not the development key of `appsettings.Development.json` (the host refuses that one).
<!--#else-->
- [ ] `AUTHENTICATION_AUTHORITY` is **https**; nothing from the reference setup is in use (its host operator, its test users, `Identity:Seed`: the host refuses to start with the seed enabled in Production).
- [ ] `Identity:AutoProvision` is off (it is, unless you set it): people are invited.
<!--#endif-->
- [ ] Only ports 80 and 443 (tcp, and udp 443 for HTTP/3) are open at the firewall; the database and the host are not published (they are not, in `compose.yaml`).
<!--#if (AuthOwn)-->
<!--#else-->
- [ ] The refresh token's lifetime and rotation are set at your provider as "Sign in in production" in docs/agents/sign-in.md says.
<!--#endif-->
- [ ] If the application sends e-mail: the relay settings are set and a test message arrived (see "E-mail" above).
- [ ] A backup ran, **the drill said PASS**, and a copy is somewhere else.
- [ ] You know who gets the log line when a backup or the drill fails.

<!--#if (Single)-->
## From one organisation to many tenants (single to multi)

This application is a single deployment: all of its data belongs to the built-in tenant (`Eolent:Tenancy:BuiltInTenantId` in `appsettings.json`). It can become a multi deployment later, keeping that data, because every tenant-scoped row already carries the built-in tenant's id. The move is one change of configuration and one restart. **The other direction, from multi to single, is not supported.**

1. **Before anything else, the sign-in.** In a multi deployment a token without a `tenant_id` claim belongs to a host principal, not to a user. So the users of the built-in tenant need the claim in their tokens before the switch, with the built-in tenant's id as its value.
<!--#if (AuthOwn)-->
   Your login must issue `IOwnTokenIssuer.Issue(accountId, <the built-in tenant's id>)` instead of `null`.
<!--#else-->
   Your identity provider needs a claim action or token enrichment for it.
<!--#endif-->
2. **Stop the application.**
3. **Make one change to the code and the configuration:**
   - add the tenants module: the package `Eolent.Tenants`, `modules.AddModule(new TenantsModule())`, `app.MapEolentTenants()` and `builder.Services.AddEolentPermissionTenantSwitch()`;
   - in `Eolent:Tenancy`, set `Mode` to `Multi` and remove `BuiltInTenantId` and `BuiltInTenantName`;
<!--#if (!AuthOwn)-->
   - remove `Identity:Bootstrap:TenantAdministrators` (`ADMINISTRATOR_EMAIL`): a multi host refuses it;
<!--#endif-->
   - set the first-tenant bootstrap to the built-in tenant: `Tenants:Bootstrap:Enabled` `true`, `Id` = the former `BuiltInTenantId`, a `Slug` and a `Name`, and `RequireAdministrator` `false`. The administrators the tenant has stay administrators.
4. **Migrate.** Add and apply the migration that creates the tenants module's tables: `eolent migrations add AddTenants`, then the `migrate` service as in an upgrade.
5. **Start the application.** The bootstrap creates the built-in tenant as an ordinary tenant with the same id. Nobody is invited again, and the existing users, roles and invitations stay as they are.
<!--#if (!AuthOwn)-->
6. **Register a host operator** (`Identity:Bootstrap:HostOperators`) to create further tenants through the API.
<!--#endif-->

The integration test `SingleToMultiTests` of eolent-dotnet checks the heart of steps 3 and 5. It writes in single, then a multi host with the tenants module and that bootstrap reads the same data, on one in-memory database. Steps 1, 2, 4 and 6 are yours: the claim at the sign-in, the stop, the migration (which `eolent migrations add` makes from the model, as for any module) and the host operator.

<!--#endif-->
## When something is wrong

| What you see | Likely cause |
|---|---|
| `migrate` exits 1, "has no migration yet" | step 1 was skipped: create the first migration and rebuild |
| `migrate` exits 1, "created from the model" | the database was made by a Development host (`EnsureCreated`) and cannot be migrated: **if it holds nothing you need**, remove just the database volume (`docker compose down`, then `docker volume rm <project>_postgres-data`, the project being the name in `compose.yaml`) and start again; **if it holds data**, take a backup first and treat it as a restore into an empty database |
| the host is not ready, `migrations_pending` | `migrate` did not run or failed: `docker compose run --rm migrate` |
<!--#if (AuthOwn)-->
| `docker compose up` stops at once with "set TOKENS_SIGNINGKEY in .env" (or `POSTGRES_PASSWORD`) | that variable is empty or missing in `.env`: compose refuses it before any container starts |
| the host exits at start, "Tokens:SigningKey" | the key is shorter than 32 bytes, or it is the development key: set a random one |
<!--#else-->
| `docker compose up` stops at once with "set AUTHENTICATION_AUTHORITY in .env" (or `AUTHENTICATION_AUDIENCE`, `POSTGRES_PASSWORD`) | that variable is empty or missing in `.env`: compose refuses it before any container starts |
| the host exits at start, "Set Authentication:Authority (an absolute URL)" | `AUTHENTICATION_AUTHORITY` is set but is not an absolute URL (for example it has no `https://`) |
<!--#endif-->
<!--#if (AuthOwn)-->
| every call answers 401 | the token was signed with another key (the key changed), has expired, or its issuer or audience is not the host's |
| every call answers 403 | the application's `OwnGrantStore` grants that principal nothing |
| Caddy has no certificate | the domain does not point at this machine, or ports 80 and 443 are not reachable |
<!--#else-->
<!--#if (Single)-->
| every call answers 401 after sign-in | the audience is wrong, the token names a tenant other than the built-in one, or the person has no invitation (see step 5) |
<!--#else-->
| every call answers 401 after sign-in | the token has no `tenant_id`, the audience is wrong, or the person has no invitation (see step 5) |
<!--#endif-->
| Caddy has no certificate | the domain does not point at this machine, or ports 80 and 443 are not reachable |
| `docker compose up --build` fails while it builds the web image, "Set VITE_AUTHORITY, VITE_CLIENT_ID and VITE_SCOPE" | `WEB_CLIENT_ID` or `WEB_SCOPE` is still empty in `.env` (`.env.example` ships them empty): the web project cannot sign in without them, so the build refuses |
| the web page loads but sign-in fails at once | `WEB_CLIENT_ID` or `WEB_SCOPE` is wrong, or the redirect URIs at the provider differ from `https://<domain>/callback` |
<!--#endif-->

## What this does not cover

<!--#if (AuthOwn)-->
Several host instances that need different signing keys, key rotation and asymmetric keys (the host's tokens are HS256 with one key); a high-availability database; zero-downtime upgrades; a secrets manager (the `.env` file is the secret store here); a web project for this variant (see AGENTS.md); point-in-time recovery and off-host copies (described above, not scripted); Kubernetes; Windows containers. The design and the reasons are in `docs/plans/deployment-kit.md` of the Eolent repository.
<!--#else-->
Several host instances or a high-availability database; zero-downtime upgrades; a secrets manager (the `.env` file is the secret store here); deploying the identity provider (use its own guide); point-in-time recovery and off-host copies (described above, not scripted); Kubernetes; Windows containers. The design and the reasons are in `docs/plans/deployment-kit.md` of the Eolent repository.
<!--#endif-->
