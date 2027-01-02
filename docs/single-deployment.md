# An application of one organisation (a single deployment)

`eolent new <Name>` makes a **single deployment** unless you pass `--tenancy multi` (hub [ADR 0017](https://github.com/eolent/eolent/blob/main/docs/adr/0017-single-and-multi-tenant-deployments.md)). One organisation runs the application, and all of its data belongs to one **built-in tenant**. There is no tenants module, no tenant resolution and no host operator. The identity provider needs no tenant claim, and the first administrators come from the configuration.

This page makes one, signs in to it and runs the hub's conformance suite against it. It goes on from [Getting started](getting-started.md): you need its step 1 (the reference identity provider, `IDP`) and step 2 (the packages, the templates and the `eolent` tool, with `WORK`). The checks of this repository run this page after the [tutorial](tutorial-ticket-tracker.md), in the same shell.

## 1. Create the application and a module

```bash run
cd "$WORK"
eolent new Helpdesk > /dev/null
cd Helpdesk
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
jq -r '.Eolent.Tenancy.Mode, .Eolent.Tenancy.BuiltInTenantName' src/Helpdesk.Host/appsettings.json
```

```text output
Single
Helpdesk
```

`Eolent:Tenancy:BuiltInTenantId` in the same file is the built-in tenant's id. It was generated for this application, and the rows of every tenant-scoped table carry it, so keep it. This page's run replaces it for the reference provider, through the environment (`Eolent__Tenancy__BuiltInTenantId` from `host-env.sh --single` in step 2), with the id the provider puts into Acme's tokens. With your own provider, which needs no tenant claim, the generated id stays. The nuget.config is only for this run: the packages come from the feed of Getting started, not from nuget.org.

A module is written as in any Eolent application, tenant-scoped, so the same code also runs in a multi deployment:

```bash run
eolent module add Tracker --entity Ticket --plural Tickets \
  --field title:string:required --field status:string:20:required > /dev/null
docker rm -f helpdesk-pg > /dev/null 2>&1 || true
docker run -d --name helpdesk-pg -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=helpdesk -p 127.0.0.1:5434:5432 postgres:17-alpine > /dev/null
until docker exec -e PGPASSWORD=postgres helpdesk-pg psql -h 127.0.0.1 -U postgres -d helpdesk -tAc 'select 1' > /dev/null 2>&1; do sleep 1; done
eolent migrations add Initial > /dev/null
ls src/Helpdesk.Host/Migrations/PostgreSql | grep -c Initial
```

```text output
2
```

## 2. Sign in

The people of the run need to be set up first:

- **`admin@acme.test`**, the reference provider's Acme administrator, becomes the application's first administrator.
- **`desk@eolent-host.localhost`** is a second administrator from the provider's host organisation. That organisation's tokens carry no `tenant_id`, which a single host accepts as a user of its built-in tenant.

```bash run
"$IDP/add-host-user.sh" desk@eolent-host.localhost > /dev/null
```

`host-env.sh --single` prints these settings:

- the issuer and the audience;
- `Identity:AutoProvision` off;
- the built-in tenant set to Acme's id, so the `tenant_id` that the reference provider puts into Acme's tokens names it;
- `admin@acme.test` as the first administrator (`Identity:Bootstrap:TenantAdministrators`).

The host below also invites the second address. It uses port 5191, so it can run beside the tutorial's host. It runs in a subshell, so the settings of a multi host exported earlier in the same terminal (the tutorial's `host-env.sh` without `--single`) cannot reach it: a single host refuses host-operator settings at start.

```bash background
( export $("$IDP/host-env.sh" --single)
  export Identity__Bootstrap__TenantAdministrators__1=desk@eolent-host.localhost
  export APP_CONNECTION="Host=127.0.0.1;Port=5434;Username=postgres;Password=postgres;Database=helpdesk"
  export ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5191
  dotnet run --project src/Helpdesk.Host )
```

<!-- check: wait-for http://127.0.0.1:5191/health/ready -->

The access endpoint says `single`, and the administrator holds every permission. There are no tenant or host operations:

```bash run
BASE=http://127.0.0.1:5191
api() { curl -sS -H "Authorization: Bearer $1" -H 'Content-Type: application/json' "${@:2}"; }
status() { curl -sS -o /dev/null -w '%{http_code}\n' -H "Authorization: Bearer $1" "${@:2}"; }
ADMIN=$("$IDP/login.sh" admin@acme.test)
api "$ADMIN" "$BASE/api/v1/me/access" | jq -r '.tenancy, .tenantName, (.permissions | index("Tracker.Tickets.Create") != null)'
curl -sS "$BASE/openapi/v1.json" | jq '[.paths | keys[] | select(startswith("/api/v1/tenants") or startswith("/api/v1/host/"))] | length'
status "$ADMIN" "$BASE/api/v1/host/operators"
```

```text output
single
Helpdesk
true
0
404
```

A token without a tenant claim is a user of the built-in tenant. A token that names another tenant is refused. `add-tenant.sh` creates the organisation Contoso for a tenant this application does not have:

```bash run
DESK=$("$IDP/login.sh" desk@eolent-host.localhost)
"$IDP/login.sh" desk@eolent-host.localhost --claims | jq -r '.access_token | has("tenant_id")'
for _ in $(seq 1 30); do [ "$(status "$DESK" "$BASE/api/v1/me/access")" = 200 ] && break; sleep 1; done
api "$DESK" "$BASE/api/v1/me/access" | jq -r .tenancy
"$IDP/add-tenant.sh" "$(python3 -c 'import uuid; print(uuid.uuid4())')" Contoso admin@contoso.test > /dev/null
OTHER=$("$IDP/login.sh" admin@contoso.test)
status "$OTHER" "$BASE/api/v1/me/access"
```

```text output
false
single
401
```

## 3. The conformance suite in single mode

Besides the administrator, the suite needs four principals:
- a user without the collection's permissions (`user@acme.test`, invited with no role);
- the token without a tenant claim (`desk@eolent-host.localhost`);
- the token of another tenant (Contoso).

The fixtures say `"tenancy": "single"`. They name one tenant, the built-in one, and a host-only path that must answer 404. With `EOLENT_REQUIRE_ALL_PRINCIPALS=1`, a missing principal is an error instead of a skipped test:

```bash run
api "$ADMIN" -X POST "$BASE/api/v1/users" -H 'Idempotency-Key: single-user-1' -d '{"email":"user@acme.test","displayName":"Acme user"}' | jq -r .status
LIMITED=$("$IDP/login.sh" user@acme.test)
for _ in $(seq 1 30); do [ "$(status "$LIMITED" "$BASE/api/v1/me/access")" = 200 ] && break; sleep 1; done
BUILT_IN=$(api "$ADMIN" "$BASE/api/v1/me/access" | jq -r .tenantId)
cat > "$WORK/fixtures-single.json" <<JSON
{
  "fixturesVersion": "0.1",
  "tenants": { "a": { "id": "$BUILT_IN" } },
  "principals": {
    "tenantA": { "tokenEnv": "EOLENT_TOKEN_TENANT_A" },
    "tenantALimited": { "tokenEnv": "EOLENT_TOKEN_TENANT_A_LIMITED" },
    "noTenantClaim": { "tokenEnv": "EOLENT_TOKEN_NO_TENANT_CLAIM" },
    "otherTenantClaim": { "tokenEnv": "EOLENT_TOKEN_OTHER_TENANT_CLAIM" }
  },
  "resource": {
    "collectionPath": "/api/v1/tickets",
    "createBody": { "title": "conformance ticket", "status": "open" },
    "updateBody": { "title": "conformance ticket, changed" },
    "permission": "Tracker.Tickets.Create",
    "sortProperty": "createdAt"
  },
  "deployment": { "tenancy": "single", "hostOnlyPaths": ["/api/v1/host/operators"], "capabilities": ["concurrency", "idempotency", "localization", "audit"], "culture": "cs" }
}
JSON
```

```text output
invited
```

```bash run
EOLENT_BASE_URL="$BASE" EOLENT_FIXTURES="$WORK/fixtures-single.json" EOLENT_AUDIT_WAIT_MS=30000 EOLENT_REQUIRE_ALL_PRINCIPALS=1 \
  EOLENT_TOKEN_TENANT_A="$ADMIN" EOLENT_TOKEN_TENANT_A_LIMITED="$LIMITED" EOLENT_TOKEN_NO_TENANT_CLAIM="$DESK" EOLENT_TOKEN_OTHER_TENANT_CLAIM="$OTHER" \
  node --test --test-reporter=spec "$HUB"/conformance/tests/*.test.mjs 2>&1 | grep -E '^ℹ (pass|fail|cancelled|skipped)'
```

```text output
ℹ pass 38
ℹ fail 0
ℹ cancelled 0
ℹ skipped 25
```

38 tests passed and none failed. These categories do not run, and the suite says why:
- **Tenancy isolation, the bound tenant and the audit tests of another tenant's log and of tenant switches**, because they need a second tenant or a host principal, which a single deployment does not have.
- **The optional categories that the fixtures do not claim:** assignments from groups, external grants, jobs, secret settings, webhooks, the Everyone role and the people lookup.
- **The invitation with a bad role id**, because the fixtures name no `userInvitation`.
- **The sort by a property that may be empty**, because the fixtures name no `optionalSort`.

The **single-mode category** runs. It checks six things:
- a token without `tenant_id` acts in the built-in tenant;
- another tenant's token is refused with `401`, and ignored on an operation that needs no caller (the public localization messages answer `200`);
- the tenant header changes nothing;
- the host-only path is not served;
- the access endpoint says `single`.

## Clean up

```bash run
docker rm -f helpdesk-pg > /dev/null
```

<!-- check: stop-background -->

Stop the host with Ctrl-C in the terminal where it runs.
