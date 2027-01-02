# Tutorial: a ticket tracker

A multi-tenant ticket tracker on Eolent: a module with two entities, permissions, a second tenant that cannot see the first one's data, a user who may only read, the audit entry of what happened, the application's tests, and the screens. About an hour.

Watch a recording of the run, with each command shown: <https://eolentislabs.com/eolent/tutorial/>.

It continues [Getting started](getting-started.md): you are in `Tickets/`, the database is running, the host is running in a second terminal (`http://127.0.0.1:5190`), and `$ADMIN` holds the administrator's token. The same commands, in the same order, are run by [`build/check-tutorial.sh`](../build/check-tutorial.sh) in CI. A block that says **Documented only** is not run there, and says why.

For an order whose lines are typed and saved with it, see [Tutorial: an order with lines](tutorial-order-with-lines.md).

The tutorial follows the nine steps of the *stranger test*, the task that an outside developer is asked to do before Eolent is called ready; a heading that says "(step N)" is that step. The parts are numbered in the order you do them, and that is not the order of the steps (part 4 does step 6, part 5 step 5, part 6 step 7). Step 1 and 2 are Getting started, step 9 is the [deployment guide](../templates/eolent-app/content/DEPLOYMENT.md).

## 1. A module with two entities

A module is five projects (Domain, Application, Contracts, Infrastructure, Api) with the rules between them enforced by the build (a project may only reference the layers below it). The `Tracker` module has a `Ticket` and, belonging to it, a `Comment`. `eolent module add` makes the module with its first entity and wires it into the host; `eolent entity add` adds the second. Each field is `name:type[:option...]`; `--ui` also writes the entity's screens into `web/` (part 5 below):

```bash run
eolent module add Tracker --entity Ticket --plural Tickets --ui \
  --field title:string:required --field status:string:20:required --field description:string:2000 > /dev/null
eolent entity add Comment --module Tracker --ui \
  --field ticketId:guid:required:ref=Ticket --field body:string:2000:required > /dev/null
```

`ref=Ticket` says that `ticketId` holds the id of a `Ticket` of this module. The backend keeps a plain `Guid`; the comment's screen gets a picker of tickets (a box that searches the ticket list as you type) instead of a text box that wants a pasted id. The target must exist, have its screens, and have a list that searches, which every entity `eolent module add` and `eolent entity add` writes does.

Each entity got its model class, its validation, its store, its service (the use cases), its lookup contract for other modules, its endpoints, its tests, and five permissions (the group, Read, Create, Update, Import) in the module's manifest, `module.json`. Nothing was copied by hand and nothing needs editing to work. Look at the permissions:

```bash run
jq -r '.permissions[].name' src/Tickets.Tracker/Tickets.Tracker.Api/module.json
```

```text output
Tracker.Tickets
Tracker.Tickets.Read
Tracker.Tickets.Create
Tracker.Tickets.Update
Tracker.Tickets.Import
Tracker.Comments
Tracker.Comments.Read
Tracker.Comments.Create
Tracker.Comments.Update
Tracker.Comments.Import
```

The group (`Tracker.Tickets`) holds the four below it; a role that holds a group holds them all. The two `Import` permissions let a person create many records at once from rows (`POST /api/v1/tickets/actions/import`, or the import screen), which also needs the matching `Create`. A `Comment` belongs to a ticket through `ticketId`; the generated code does not check that the ticket exists, because that is a rule of *your* module. The way to ask is the ticket's lookup contract (`ITicketLookup` in `Tickets.Tracker.Contracts`), which is also what another module would use, since a module never reaches into another's tables.

Two more things the generator did not do, on purpose: it did not create a migration (a migration names a change to *your* database, so you make it), and it did not start anything. Make the migration and restart the host (stop it with Ctrl-C in its terminal first; in Development it applies the migration at start):

```bash run
eolent migrations add AddTracker > /dev/null
```

<!-- check: stop-background -->

```bash background
export $("$IDP/host-env.sh")
export APP_CONNECTION="Host=127.0.0.1;Port=${DB_PORT:-5433};Username=postgres;Password=postgres;Database=tickets"
export ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5190
dotnet run --project src/Tickets.Host
```

<!-- check: wait-for http://127.0.0.1:5190/health/ready -->

Check that the host and its manifest agree. The operations in `module.json` are *generated from the code* by the build (`--manifests=check` fails when they differ), never written by hand:

```bash run
dotnet run --project src/Tickets.Host --no-build -- --manifests=check | tail -n 1
```

```text output
The manifest operations match the code.
```

## 2. A ticket and a comment

Two helpers keep the calls short. `api` is `curl` with the token and JSON; `status` prints only the HTTP status:

```bash run
api() { curl -sS -H "Authorization: Bearer $1" -H 'Content-Type: application/json' "${@:2}"; }
status() { curl -sS -o /dev/null -w '%{http_code}\n' -H "Authorization: Bearer $1" "${@:2}"; }
ADMIN=$("$IDP/login.sh" admin@acme.test)
TICKET=$(api "$ADMIN" -X POST "$BASE/api/v1/tickets" -H 'Idempotency-Key: tutorial-ticket-1' -d '{"title":"Printer is on fire","status":"open"}' | jq -r .id)
api "$ADMIN" -X POST "$BASE/api/v1/comments" -H 'Idempotency-Key: tutorial-comment-1' -d "{\"ticketId\":\"$TICKET\",\"body\":\"On it.\"}" | jq -r .body
api "$ADMIN" "$BASE/api/v1/tickets" | jq -r '.items[].title'
```

```text output
On it.
Printer is on fire
```

The conventions you just used, which every Eolent endpoint follows ([the specification](https://github.com/eolent/eolent) has the full list):

- **`Idempotency-Key`** on a create: send the same call again with the same key and you get the first answer, not a second ticket. Use a new key for a new ticket.
- **A page, not an array**: a list is `{"items": [...], "nextCursor": ...}`, newest first; the cursor is opaque.
- **`version` and `If-Match`**: every record carries a `version` (also its `ETag`). A change is a JSON merge patch and must say which version it is based on, or it is refused (428); a stale version is refused too (412), so two people editing the same ticket never overwrite each other silently:

```bash run
patch() { curl -sS -o /dev/null -w '%{http_code}\n' -X PATCH -H "Authorization: Bearer $ADMIN" -H 'Content-Type: application/merge-patch+json' "$@"; }
VERSION=$(api "$ADMIN" "$BASE/api/v1/tickets/$TICKET" | jq -r .version)
patch "$BASE/api/v1/tickets/$TICKET" -d '{"status":"in progress"}'
patch "$BASE/api/v1/tickets/$TICKET" -H "If-Match: \"$VERSION\"" -d '{"status":"in progress"}'
patch "$BASE/api/v1/tickets/$TICKET" -H "If-Match: \"$VERSION\"" -d '{"status":"closed"}'
```

```text output
428
200
412
```

(The third call used the version from before the second one. To go on, read the ticket again for its new version.)

- **Errors are one format**: `application/problem+json` with a stable `code`, a `traceId` that is also in the host's log lines, and for a bad request the `pointer` of each wrong field:

```bash run
api "$ADMIN" -X POST "$BASE/api/v1/tickets" -H 'Idempotency-Key: tutorial-bad-1' -d '{"title":"","status":"open"}' | jq -r '.code, .errors[0].pointer'
```

```text output
Eolent.Validation
/title
```

## 3. A second tenant (step 3 of the stranger test)

A tenant is one customer's slice of the application. The host operator (a person of the identity provider's *host* organisation, who has no tenant of their own) creates it, and names its first administrator by e-mail. The identity provider needs an organisation for the new tenant's people, bound to the tenant's id: `add-tenant.sh` creates it.

```bash run
OPERATOR=$("$IDP/login.sh" zitadel-admin@eolent-host.localhost)
INITECH=$(api "$OPERATOR" -X POST "$BASE/api/v1/tenants" -d '{"slug":"initech","name":"Initech","administrator":{"email":"admin@initech.test"}}' | jq -r .id)
"$IDP/add-tenant.sh" "$INITECH" Initech admin@initech.test > /dev/null
INITECH_ADMIN=$("$IDP/login.sh" admin@initech.test)
for _ in $(seq 1 30); do [ "$(status "$INITECH_ADMIN" "$BASE/api/v1/me/access")" = 200 ] && break; sleep 1; done
api "$INITECH_ADMIN" "$BASE/api/v1/me/access" | jq -r .tenantName
```

```text output
Initech
```

(`add-tenant.sh` refuses to create an organisation that already exists, so run this part once per `up.sh reset`.) Now the isolation. The administrator of Initech sees no ticket of Acme, whatever they ask for, and cannot choose another tenant:

```bash run
api "$INITECH_ADMIN" "$BASE/api/v1/tickets" | jq -r '.items | length'
status "$INITECH_ADMIN" "$BASE/api/v1/tickets/$TICKET"
status "$INITECH_ADMIN" "$BASE/api/v1/tickets" -H "X-Eolent-Tenant: $(api "$ADMIN" "$BASE/api/v1/me/access" | jq -r .tenantId)"
status "$ADMIN" "$BASE/api/v1/tenants"
```

```text output
0
404
403
403
```

An id of another tenant is a `404`, the same as an id that does not exist: the answer does not say that the ticket exists somewhere else. Naming another tenant in the `X-Eolent-Tenant` header is refused (`403`) because the tenant is the one in the token. And the tenant operations are for the host operator only. The kernel does this below the application's code: every query of a tenant-scoped entity is filtered by the tenant of the call, and a missing tenant is an error, not "all rows".

## 4. Permissions: a user who may only read (step 6)

A person holds no permission until a role gives it to them. The tenant administrator role holds everything. Make a role that only reads the tracker, invite a user, and give the user the role:

```bash run
ROLE=$(api "$ADMIN" -X POST "$BASE/api/v1/roles" -d '{"name":"Ticket reader","description":"Reads tickets and comments"}' | jq -r .id)
api "$ADMIN" -X POST "$BASE/api/v1/roles/$ROLE/grants" -d '{"permissions":["Tracker.Tickets.Read","Tracker.Comments.Read"]}' | jq -r '.permissions | join(",")'
USER_ID=$(api "$ADMIN" -X POST "$BASE/api/v1/users" -H 'Idempotency-Key: tutorial-user-1' -d '{"email":"user@acme.test","displayName":"Acme user"}' | jq -r .id)
api "$ADMIN" -X PUT "$BASE/api/v1/users/$USER_ID/roles/$ROLE" | jq -r .status
```

```text output
Tracker.Comments.Read,Tracker.Tickets.Read
invited
```

**A grantor gives only what they hold.** Granting a permission to a role, giving a role to a user and inviting a user with roles all need the caller to hold every permission that is given: a user who may create roles and grant them cannot give themselves, or anyone, a permission they do not hold (`403 Eolent.PermissionNotHeld`), and only a caller who holds every tenant permission, in practice an administrator, can give the administrator role. To let a person manage roles without being an administrator, give them the manager permissions and the permissions they will hand out. The rule is section 2 of the hub's [permission contract](https://github.com/eolent/eolent/blob/main/spec/permissions.md).

The user is `invited` until their first sign-in binds the invitation. Sign in as them and try (the list holds one more permission than the role gives: `Identity.People.Read`, which every active user holds through the built-in Everyone role, so that a person can pick a colleague by name):

```bash run
READER=$("$IDP/login.sh" user@acme.test)
api "$READER" "$BASE/api/v1/me/access" | jq -r '.permissions | join(",")'
status "$READER" "$BASE/api/v1/tickets"
status "$READER" -X POST "$BASE/api/v1/tickets" -H 'Content-Type: application/json' -H 'Idempotency-Key: tutorial-denied-1' -d '{"title":"Not allowed","status":"open"}'
```

```text output
Identity.People.Read,Tracker.Comments.Read,Tracker.Tickets.Read
200
403
```

The access response lists exactly what the user may do, which is what the web project uses to hide a button; the host refuses the call itself (`403`) whatever the web project shows. Checking permissions in the interface only is not a control, and the generated endpoints do not rely on it.

## 5. The screens (step 5)

`--ui` in part 1 wrote, for each entity, a list page, a create form, a detail page, its texts and tests, into `web/src/modules/tracker/`, and registered the module in `web/src/modules/index.ts`. The texts are in `ticket.messages.ts` and `comment.messages.ts`, in English and in Czech. The Czech block is complete: the buttons, the states and the sentences ("nothing here yet", "changed meanwhile", "remove this record?") are translated, with the word *záznam* (record) where the entity's own name would need Czech grammar. **The names of the entity and its fields (the title, the menu entry, the field labels) are still the English words in the Czech block**, because a tool cannot translate your domain; the first entries of each `cs` block say so. Translate them there and the screens are Czech from end to end.

### The kit

The web project depends on the `@eolent/*` packages (the *kit*: seven of them, six for an application with its own tokens). They are on npm as `0.2.0-alpha.21`, so `npm install` in `web/` fetches them and there is nothing to build first (checked on a freshly generated web project: `npm install`, `eolent web sync`, `npm run build` and `npm test` pass).

If you built the packages from the sources instead (a change to the kit itself), build the tarballs from your clone of [`eolent/eolent-react`](https://github.com/eolent/eolent-react) with `pnpm install && pnpm check:packages` (`pnpm` 10, which `corepack enable` gives you, and Node.js 22.18 or later), put them in `web/kit/` and point each `@eolent/*` dependency at its tarball with a relative path (`file:./kit/<file>.tgz`): the web image of the deployment kit copies `kit/` before it installs, and an absolute path works on your machine only.

Then the rest of this part, documented only (the sign-in needs a browser; a CI job of the `eolent-react` repository runs these same commands with the kit's tarballs and a browser that signs in, creates a ticket, creates a comment by choosing that ticket in the picker and checks a read-only user, on an application generated like this one):

```bash documented
cd web
npm install                          # the kit comes from npm
"$IDP/web-env.sh" > .env.local       # the issuer, the client and the scopes of the reference provider
cd ..
eolent web sync                      # the host's OpenAPI description -> web/openapi/v1.json -> the typed client
cd web
EOLENT_API_URL=http://127.0.0.1:5190 npm run dev    # http://localhost:5173
```

The same project has the **platform screens** from the start, so the parts of this tutorial that you did with `curl` (a role, a user, the audit entry) can also be done in the browser: *Users* invites a person and gives them roles, *Roles* has the grid of permissions (a tick is a grant), and *Audit log* finds the entry of the ticket's creation (filter the operation `trackerTicketsCreate`). *Tenants* appears only for a host operator. The browser proof of the project does exactly those steps.

Open `http://localhost:5173`, sign in as `admin@acme.test` (the password of the test users is the second column of `$IDP/.stack/secrets/users.tsv`: login name, password, organisation, tenant; the provider's login pages answer slowly, several seconds, so wait for a field to appear before typing, or the text lands in the wrong field), open *Tickets*, create one, open it and add a comment (the comment's form has a picker for the ticket: click in the box and type part of the ticket's title, then choose it from the list). Then sign out and in as `user@acme.test` (the read-only user that part 4 made; do part 4 first. The web application's *Sign out* ends only its own session, so the provider's page may show an account picker: choose *Add another account*): the list is there, and the *Create* button is not.

## 6. The audit entry (step 7)

Every change that goes through the kernel writes an audit entry in the same transaction as the change: who, when, what, which fields, and whether it succeeded, was refused, or failed. Find the entry of the ticket's creation:

```bash run
api "$ADMIN" "$BASE/api/v1/audit-logs?limit=50" | jq -r --arg id "$TICKET" '.items[] | select(.resource.id == $id and .kind == "create") | [.operation, .outcome, (.changes[] | select(.path == "/title") | .new)] | @tsv'
```

```text output
trackerTicketsCreate	succeeded	Printer is on fire
```

The refusal of part 4 is in the log too: a call that was denied is audited with the outcome `denied`, and the user who made it:

```bash run
api "$ADMIN" "$BASE/api/v1/audit-logs?limit=50" | jq -r --arg id "$USER_ID" '.items[] | select(.actor.id == $id and .outcome == "denied") | .operation' | head -n 1
```

```text output
trackerTicketsCreate
```

## 7. Tests (step 8, first half)

The module has its tests, written by the generator: the service rules (validation, the version precondition, the audit and idempotency behaviour) with a fake unit of work, the store on the in-memory database provider (tenant isolation, paging), and the manifest check of part 1. What a real database enforces (unique indexes, transactions) is tested in the data tests of the Eolent repository, not in yours. The application has the architecture tests. Run the module's, and count the line that says it passed:

```bash run
dotnet test tests/Tickets.Tracker.Tests --nologo 2>&1 | grep -c '^Passed!'
```

```text output
1
```

Run all of them with `dotnet test` from the solution folder; add your own rules to `CommentService` and a test beside the generated ones.

## 8. The conformance suite (step 8, second half)

The hub of Eolent ([`eolent/eolent`](https://github.com/eolent/eolent)) has a **conformance suite**: black-box tests that call a running backend and check it against the specification: tenant isolation, the error format, permissions, paging and sorting, `If-Match`, idempotency, localization and the audit log. It needs Node.js 22 or later and a clone of the hub at the commit this release documents. Documented only (CI checks the hub out at that commit; the clone is not something a script of this repository can do for you):

```bash documented
: "${HUB:=$HOME/src/eolent}"                       # your clone of eolent/eolent
git clone https://github.com/eolent/eolent.git "$HUB"
git -C "$HUB" checkout "$(cat "$EOLENT_DOTNET/build/hub-ref.txt")"
```

The suite is told about your deployment by a **fixtures file**: two tenants that exist (Acme and Initech, from part 3), the people who call it (a user of each tenant who holds every permission of the collection and of the audit log: the two administrators, a user of Acme who holds **none** of them, and two host operators: one who holds the tenant-switching permission and one who does not), and one tenant-scoped collection that can be created, read and changed, here the tickets. The limited user is the reader of part 4, so first take their role away (to repeat part 4 or 5 afterwards, give it back in the same shell, with the administrator's token as in part 4: `api "$ADMIN" -X PUT "$BASE/api/v1/users/$USER_ID/roles/$ROLE"`, and wait up to 30 seconds, because the host caches a person's permissions, as said a few lines below). The host caches a person's permissions for up to 30 seconds, so wait before the suite runs:

The operator of part 3 is the host administrator, who holds the tenant-switching permission (`Tenants.Tenants.Switch`). The suite also needs a host operator **without** it, to check that such an operator cannot act within a tenant. Create a second person in the identity provider's host organisation (`add-host-user.sh` prints the id that its tokens carry as `sub`), and register them as a host operator with no role, so they hold no host permission at all:

```bash run
OPERATOR=$("$IDP/login.sh" zitadel-admin@eolent-host.localhost)   # a fresh token: the one of part 3 may have expired
SUPPORT_SUB=$("$IDP/add-host-user.sh" support@eolent-host.localhost)
ISSUER=$("$IDP/login.sh" support@eolent-host.localhost --claims | jq -r .access_token.iss)
api "$OPERATOR" -X POST "$BASE/api/v1/host/operators" -d "{\"issuer\":\"$ISSUER\",\"subject\":\"$SUPPORT_SUB\",\"displayName\":\"Support\"}" | jq -c '{status, roleIds}'
```

```text output
{"status":"active","roleIds":[]}
```

```bash run
: "${HUB:=$HOME/src/eolent}"                       # your clone of eolent/eolent
ACME=$(api "$ADMIN" "$BASE/api/v1/me/access" | jq -r .tenantId)
api "$ADMIN" -X DELETE "$BASE/api/v1/users/$USER_ID/roles/$ROLE"
sleep 35
cat > "$WORK/fixtures.json" <<JSON
{
  "fixturesVersion": "0.1",
  "tenants": { "a": { "id": "$ACME", "slug": "acme" }, "b": { "id": "$INITECH", "slug": "initech" } },
  "principals": {
    "tenantA": { "tokenEnv": "EOLENT_TOKEN_TENANT_A" },
    "tenantB": { "tokenEnv": "EOLENT_TOKEN_TENANT_B" },
    "tenantALimited": { "tokenEnv": "EOLENT_TOKEN_TENANT_A_LIMITED" },
    "host": { "tokenEnv": "EOLENT_TOKEN_HOST" },
    "hostSwitch": { "tokenEnv": "EOLENT_TOKEN_HOST_SWITCH" }
  },
  "resource": {
    "collectionPath": "/api/v1/tickets",
    "createBody": { "title": "conformance ticket", "status": "open" },
    "updateBody": { "title": "conformance ticket, changed" },
    "permission": "Tracker.Tickets.Create",
    "sortProperty": "createdAt"
  },
  "deployment": { "capabilities": ["concurrency", "idempotency", "localization", "audit"], "culture": "cs" }
}
JSON
```

Run it. The tokens are passed in the environment variables the fixtures name; the audit tests wait up to 30 seconds for an entry (audit is asynchronous). `node --test` exits with a failure when a test fails, and the lines that are kept are the counts, which this page checks against the numbers below (a run in which the fixtures were misread and every test was skipped would not match them):

```bash run
EOLENT_BASE_URL="$BASE" EOLENT_FIXTURES="$WORK/fixtures.json" EOLENT_AUDIT_WAIT_MS=30000 \
  EOLENT_TOKEN_TENANT_A="$ADMIN" EOLENT_TOKEN_TENANT_B="$INITECH_ADMIN" EOLENT_TOKEN_TENANT_A_LIMITED="$("$IDP/login.sh" user@acme.test)" \
  EOLENT_TOKEN_HOST="$("$IDP/login.sh" support@eolent-host.localhost)" EOLENT_TOKEN_HOST_SWITCH="$OPERATOR" \
  node --test --test-reporter=spec "$HUB"/conformance/tests/*.test.mjs 2>&1 | grep -E '^ℹ (pass|fail|cancelled|skipped)'
```

```text output
ℹ pass 48
ℹ fail 0
ℹ cancelled 0
ℹ skipped 22
```

What ran: 48 tests passed, none failed. What did **not** run, and why (the suite skips a test whose principal, capability or deployment it does not have, and says so): **assignments from groups** (12) and **external grants** (6), because the fixtures do not claim the capabilities `groups` and `externalGrants` (the reference identity provider's tokens carry no groups, and no permission service is configured); and **the host-only operations of a multi deployment** (1), because the fixtures name no `deployment.hostOnlyPaths`; and **the invitation with a bad role id** (1), because the fixtures name no `userInvitation`; and **the Everyone role and the people lookup** (1, in all), because the fixtures do not claim `everyoneRole` and `peopleLookup`; and **the sort by a property that may be empty** (1), because the fixtures name no `optionalSort`. The categories for a bound tenant, imported entities and the single mode are skipped as a whole (the fixtures have no imported module, and the deployment is multi), so they add no tests to the counts. The host operators' tests call `GET /api/v1/me/access`, which needs no permission, because a host operator holds host permissions only (the specification, `permissions.md`): the operator acts within Acme without being able to read its tickets, and every such request leaves a `tenantSwitch` entry in Acme's audit log.

The fixtures file and the tokens are yours; to run it against a deployed application, change `EOLENT_BASE_URL` and the five tokens.

## 9. Putting it on a server (step 9)

The [deployment guide](../templates/eolent-app/content/DEPLOYMENT.md) is in the application (`DEPLOYMENT.md`): one `docker compose` stack with PostgreSQL, the migration step, the host, and Caddy serving the web project over TLS; backups and a restore drill; upgrades and rollbacks. CI proves the stack on a generated application (the image, the compose stack with the first tenant, the backup and the restore); a real server and a real TLS certificate have not been tried.

## Clean up

```bash run
docker rm -f tickets-pg > /dev/null
```

<!-- check: stop-background -->

Stop the host with Ctrl-C in the terminal where it runs; if you started it in the background of your shell instead, find its process with `pgrep -fl Tickets.Host` and stop it with `kill <pid>` (untested here on Linux and macOS; take care to stop the `dotnet run` parent as well as the host process, if both are listed). `"$IDP/up.sh" reset` deletes the reference provider and everything in it.
