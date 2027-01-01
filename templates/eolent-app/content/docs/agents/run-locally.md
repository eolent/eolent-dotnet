# Run it locally

Reference for the section "Run it locally" of [AGENTS.md](../../AGENTS.md).

The development database listens on `127.0.0.1:DB_PORT` (5432 when `DB_PORT` is unset), and without `APP_CONNECTION` the host connects to `localhost:DB_PORT`, database `app_dev`. If `docker run` says the port is already allocated, another database holds it: export another `DB_PORT` (for example 5433) in the shell that starts the database and in the one that runs the host. Use only the database this application started: never point `APP_CONNECTION` at another application's database, and never change its rows by hand to make sign-in or a check pass.

<!--#if (AuthOwn)-->
Run it locally: a PostgreSQL database (`docker run -d -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=app_dev -p "127.0.0.1:${DB_PORT:-5432}:5432" postgres:17-alpine`), then

```bash
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host    # listens on http://localhost:5000; creates the tables from the model while there is no migration
<!--#if (Single)-->
TOKEN=$(ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host --no-build -- --mint-token sub=11111111-1111-4111-8111-111111111111 tenant=none)
curl -H "Authorization: Bearer $TOKEN" http://localhost:5000/api/v1/settings    # the settings of the modules and their values; 401 without the token
curl -X PUT -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" -d '{"value": "..."}' http://localhost:5000/api/v1/settings/<Module>.<Name>    # set one (Settings.Settings.Manage)
<!--#else-->
TOKEN=$(ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host --no-build -- --mint-token sub=11111111-1111-4111-8111-111111111111 tenant=none)
curl -H "Authorization: Bearer $TOKEN" http://localhost:5000/api/v1/tenants    # a principal of the host; 401 without the token
TENANT_TOKEN=$(ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host --no-build -- --mint-token sub=11111111-1111-4111-8111-111111111111 tenant=<the id of a tenant>)
curl -X PUT -H "Authorization: Bearer $TENANT_TOKEN" -H "Content-Type: application/json" -d '{"value": "..."}' http://localhost:5000/api/v1/settings/<Module>.<Name>    # set one setting of that tenant (Settings.Settings.Manage)
<!--#endif-->
```

The account `11111111-1111-4111-8111-111111111111` is in `Accounts:Administrators` of `appsettings.Development.json`, so `OwnGrantStore` gives it every permission: as the administrator of a tenant (settings, audit and every module's permissions), and at host level every permission of scope host. Any other account holds nothing (403) until your own grants say otherwise. `appsettings.json` lists nobody: do not put the development account into a deployment.
<!--#else-->
<!--#if (Single)-->
You need an application (this one, from `dotnet new install Eolent.Templates` and `dotnet new eolent-app -n <Name>`, or `eolent new <Name>`), a PostgreSQL database and an identity provider. The quickest way is the **reference identity provider** (a local ZITADEL):

```bash
git clone https://github.com/eolent/eolent-dotnet && cd eolent-dotnet/deploy/reference-idp   # Docker, curl, jq and openssl are needed
IDP="$PWD"; ./up.sh && ./bootstrap.sh     # about a minute the first time; prepares the organisation Acme and admin@acme.test
docker run -d -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=app_dev -p "127.0.0.1:${DB_PORT:-5432}:5432" postgres:17-alpine
export $(./host-env.sh --single)          # issuer, audience, the built-in tenant set to Acme's id, admin@acme.test invited as the first administrator, AutoProvision off
cd <this application's folder> && ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host     # listens on http://localhost:5000
# in another terminal:
TOKEN=$("$IDP/login.sh" admin@acme.test)      # IDP is the deploy/reference-idp folder from above
curl -H "Authorization: Bearer $TOKEN" http://localhost:5000/api/v1/me/access     # the administrator holds every permission; "tenancy": "single"
```

The first sign-in of `admin@acme.test` binds the invitation that `Identity:Bootstrap:TenantAdministrators` created, by the verified e-mail. Anyone else needs an invitation from that administrator (`POST /api/v1/users`). The reference provider puts Acme's id into its tokens as `tenant_id`; `host-env.sh --single` makes that id the built-in tenant's, so the claim matches (a token without the claim would be accepted too). The passwords are in `deploy/reference-idp/.stack/secrets/users.tsv`. **It is for local use only**; see its README for what it loosens.

With **your own provider**: `Authentication:Authority` is its issuer URL and `Authentication:Audience` the id of your API there; its tokens need `email` and `email_verified` and **no tenant claim**; set `Identity:Bootstrap:TenantAdministrators` (the verified address of your first administrator) in `appsettings.Development.json` or the environment (`Identity__Bootstrap__TenantAdministrators__0`). The host creates the tables, the administrator role and the invitation at startup.

<!--#else-->
You need an application (this one, from `dotnet new install Eolent.Templates` and `dotnet new eolent-app --tenancy multi -n <Name>`, or `eolent new <Name> --tenancy multi`), a PostgreSQL database, an identity provider and a first tenant. The quickest way is the **reference identity provider** (a local ZITADEL that gives every token the `tenant_id` claim):

```bash
git clone https://github.com/eolent/eolent-dotnet && cd eolent-dotnet/deploy/reference-idp   # Docker, curl, jq and openssl are needed
IDP="$PWD"; ./up.sh && ./bootstrap.sh     # about a minute the first time; prepares the tenant Acme, admin@acme.test and a host operator
docker run -d -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=app_dev -p "127.0.0.1:${DB_PORT:-5432}:5432" postgres:17-alpine
export $(./host-env.sh)                   # issuer, audience, the first tenant and its administrator's invitation, the host operator, AutoProvision off
cd <this application's folder> && ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host     # listens on http://localhost:5000
# in another terminal:
TOKEN=$("$IDP/login.sh" admin@acme.test)      # IDP is the deploy/reference-idp folder from above
curl -H "Authorization: Bearer $TOKEN" http://localhost:5000/api/v1/me/access     # the administrator holds every permission
```

The first sign-in of `admin@acme.test` binds the invitation that `Tenants:Bootstrap` created, by the verified e-mail. Anyone else needs an invitation from that administrator (`POST /api/v1/users`). Another tenant: a host operator creates it (`POST /api/v1/tenants`, which returns the id), then `./add-tenant.sh <id> "Name" admin@name.test` creates its organisation. The passwords are in `deploy/reference-idp/.stack/secrets/users.tsv`. **It is for local use only**; see its README for what it loosens.

With **your own provider**: `Authentication:Authority` is its issuer URL and `Authentication:Audience` the id of your API there; its tokens must carry a `tenant_id` claim for a user of a tenant (a claim action or a token enrichment) and `email` and `email_verified`; set `Tenants:Bootstrap` (`Enabled`, a `Slug`, a `Name`, the verified address of your first administrator) and `Identity:Bootstrap:HostOperators` (your own `Issuer` and `Subject`) in `appsettings.Development.json` or the environment (`Identity__Bootstrap__HostOperators__0__Subject`). The host creates the tables, the first tenant (its id is logged), the administrator role and the invitation at startup.

<!--#endif-->
<!--#endif-->

The host listens on port 5000, which macOS uses for AirPlay. When it is taken, set `ASPNETCORE_URLS=http://localhost:5080` for the host and `EOLENT_API_URL` to the same for `npm run dev` of the web project.

Screens over the database of another application (`eolent db import`): [the guide from start to end](https://github.com/eolent/eolent-dotnet/blob/main/docs/database-first.md).
