# The reference identity provider

A local [ZITADEL](https://zitadel.com) with an Eolent project, one web application, two organisations' worth of test users and a **claim target** that puts the `tenant_id` claim into every token. It is what `eolent new` applications sign in against on a developer's machine, and what the stranger test (GL9) runs against.

**LOCAL USE ONLY.** It is not a deployment kit. See [What it loosens](#what-it-loosens) and [Guards](#guards).

Plan and decisions: [`docs/plans/reference-idp.md`](../../docs/plans/reference-idp.md). ZITADEL is AGPL-3.0 and is a separate service here, never a dependency of an Eolent package (ADR 0005). Any OIDC/JWT provider can replace it; only these scripts change.

## Use

Needs Docker (Compose v2), `curl`, `jq` and `openssl`. Nothing else is installed on the host.

```bash
cd deploy/reference-idp
./up.sh            # fetch ZITADEL's compose files at the pinned version, check them, generate secrets, start (about 30 s the first time)
./bootstrap.sh     # create the project, the web application, the claim target, the first organisation (Acme); then check a token
./login.sh admin@acme.test --claims    # a token's claims as JSON
./add-tenant.sh <tenant-id> "Beta" admin@beta.test    # an organisation for another Eolent tenant
./add-host-user.sh support@eolent-host.localhost        # another person of the host organisation; prints the subject to register as a host operator
./add-user.sh new.person@acme.test [Acme]               # another person of an existing organisation (default Acme); then invite the same e-mail in the application and give a role
./password.sh admin@acme.test                           # puts the password on the clipboard and prints nothing; --show prints it (in your own terminal only, never into a coding agent's conversation)
./check.sh --full  # the assertions below, plus second tenant, no metadata, conflicting metadata, unsigned call
export $(./host-env.sh)   # the settings of a host that signs in with this provider (issuer, audience, the first tenant and its administrator's invitation, the host operator, AutoProvision off)
./up.sh down       # stop, keep the data
./up.sh reset      # stop and delete everything (data, generated secrets, the claim target's bindings)
```

**One stack per folder.** Each folder's stack has its own Docker Compose project, `eolent-idp-<8 hex of the folder's path>`, kept in `.stack/project`, so its containers and volumes are its own: `./up.sh reset` in one clone never deletes another clone's data. A stack made before `.stack/project` existed keeps the old shared name `eolent-idp` until its next `./up.sh reset`. With nothing set, every stack also uses the network `zitadel`, its subnet `172.30.250.0/24` and the port 8080, so two of them cannot run at the same time: `./up.sh` says which network, subnet or port is taken and by whom, and `./up.sh down` in the other folder stops it and keeps its data. To run two at once, see [Two stacks](#two-stacks). Do not copy a `.stack` folder to another clone: it carries the first folder's project. `./up.sh` and `./up.sh reset` refuse such a copy while the first folder's containers exist, but not after `./up.sh down` has removed them (volumes do not record their folder).

Everything generated lives in the git-ignored `.stack/`: ZITADEL's own compose file and `.env` (new random master key, cookie secret and database password on the first run), `secrets/` (the host operator's password, the users' passwords in `users.tsv`, the machine users' client secrets in `service-<slug>.env`, the ids), `claims/` (the claim target's signing key and its service token) and `claims-state/` (its first-binding guard).

| What | Value |
|---|---|
| Issuer | `http://localhost:8080` |
| Audience | the project id (`.stack/secrets/project-id`); a client asks for it with the scope `urn:zitadel:iam:org:project:id:<id>:aud` |
| Web application | `eolent-web`, authorization code with PKCE, no secret, **JWT** access tokens, `devMode` (http redirect URIs). Redirect URIs: `EOLENT_IDP_REDIRECT_URIS` (comma separated, default `http://localhost:3000/callback,http://localhost:5173/callback`), fixed when the application is created |
| Host organisation | `eolent-host`, the first organisation of the instance; its user (the host operator) has **no** `tenant_id`, so the identity module treats it as a host-level principal. Its password is in `.stack/secrets/host-operator.password` |
| First tenant | organisation `Acme`, tenant id in `.stack/secrets/first-tenant-id`, users `admin@acme.test` and `user@acme.test`, machine user `acme-service` |
| Machine users | one per organisation, `<slug>-service`, client credentials (`./login.sh --service acme`) |

ZITADEL project roles are **not** used: Eolent's permissions come from its own identity module, so the project asserts no roles into tokens.

## Two stacks

A rehearsal that moves people from one identity provider to another (hub ADR 0037) needs two providers at once. Give the second folder's stack its own values **the first time you run `./up.sh` there**; the folder keeps them in `.stack/` and every later script (`bootstrap.sh`, `login.sh`, `check.sh`, `reset`) uses them without the variables:

| Variable | Default | What it sets |
|---|---|---|
| `EOLENT_IDP_PROJECT` | `eolent-idp-<8 hex of the folder's path>` | the Docker Compose project: the names of the containers and volumes, and the tag of the claim target's image (`eolent-reference-idp-claims:<project>`) |
| `EOLENT_IDP_NETWORK` | `zitadel` | the Docker network; the stack's Traefik routes only the containers of its own project, on this network |
| `EOLENT_IDP_SUBNET` | `172.30.250.0/24` | the network's subnet, which is the one range the deny list opens (see [What it loosens](#what-it-loosens)); inside `172.16.0.0/12`, prefix length 16 to 28 |
| `EOLENT_IDP_PORT` | `8080` | the port on the host, and so the issuer `http://localhost:<port>` (1024 to 65535) |

```bash
# the first stack, as always (folder: ~/work/idp-one)
cd ~/work/idp-one/deploy/reference-idp && ./up.sh && ./bootstrap.sh      # http://localhost:8080

# the second stack, from another clone or worktree of the repository (folder: ~/work/idp-two)
cd ~/work/idp-two/deploy/reference-idp
EOLENT_IDP_PROJECT=idp-two EOLENT_IDP_NETWORK=idp-two-net EOLENT_IDP_SUBNET=172.30.251.0/24 EOLENT_IDP_PORT=8081 ./up.sh
./bootstrap.sh                                                          # http://localhost:8081; no variables needed any more
./up.sh down      # or ./up.sh reset: only this stack's containers, volumes, network, image tag and .stack/
```

- The two stacks are two instances: separate users, organisations, project ids, client ids and claim targets. `./host-env.sh` and `./web-env.sh` in each folder print that stack's own issuer and ids.
- `./up.sh` refuses only a real clash: a network name that another project holds, a subnet that overlaps one of another Docker network, or a port another container publishes (it names it and points here), or a variable that disagrees with a stack that already exists (the values are fixed when the stack is created; `./up.sh reset` and start again to change them). Running `./up.sh` again in a folder is still harmless.
- `./up.sh reset` removes the stack's own image tag. The tag `eolent-reference-idp-claims:local` of earlier versions is shared by the stacks that were made with them, so it is removed only when no container of any stack uses it any more.
- Browsers keep cookies per host name, not per port, so two stacks on `localhost` can disturb each other's sign-in sessions: use a private window or another browser profile for each.
- The default of every variable is the old value: a folder that sets none of them behaves as before. A stack that already exists keeps what it has.

## The session: renewal and lifetimes

The web application has the refresh token grant and the instance's token lifetimes are set by `bootstrap.sh`: an access token and an id token of one hour, a refresh token that is dropped after a week without use and after thirty days at most. `./check.sh` asserts the grant, the finite lifetimes, that a refresh token is **rotated** at every use (the response carries a different refresh token) and that a used one is **refused** (`invalid_request`, `RefreshTokenInvalid`). What was measured on v4.20.6 and is **not** asserted: a refused reuse of an old token does not end the chain, the newer token keeps working (no reuse detection that revokes the session). `./login.sh <login name> --refresh-token` prints a refresh token (it asks for `offline_access`); `web-env.sh` puts `offline_access` into the web project's scope.

## What a token carries

For a person of an organisation that is bound to a tenant (checked by `./check.sh`, which `./bootstrap.sh` runs):

| Claim | Value |
|---|---|
| `iss` | `http://localhost:8080` |
| `aud` | contains the project id |
| `sub` | ZITADEL's numeric user id (the identity module maps it) |
| `tenant_id` | the Eolent tenant's UUID, from the organisation's `tenant_id` metadata |
| `email`, `email_verified` | in the **access** token (ZITADEL puts them only in the id token and userinfo by default; the claim target adds them), because the identity module binds a person by the verified e-mail |

An organisation with no usable metadata, or one whose metadata repeats an already-bound tenant, gets a **normal token without `tenant_id`**; the kernel refuses it with 401 and the identity module treats it as a host-operator candidate only.

## The claim target

ZITADEL's Actions v2 call it (a `restCall` target on the functions `preaccesstoken` and `preuserinfo`) with the user and the organisation; it answers `{"append_claims":[…]}`. Source: [`claims/Eolent.ReferenceIdp.Claims`](claims/Eolent.ReferenceIdp.Claims), tests in [`claims/Eolent.ReferenceIdp.Claims.Tests`](claims/Eolent.ReferenceIdp.Claims.Tests). It is built into a local image by the compose file and is never published.

- **Signed calls only.** `Zitadel-Signature: t=<unix>,v1=<hex>` (HMAC-SHA256 with the target's signing key over `"<t>." + body`) is checked; an unsigned, wrongly signed or stale (over five minutes) call answers `401`. The key is created with the target by `bootstrap.sh` and lives in `.stack/claims/signing-key`.
- **A failed lookup is not a missing tenant.** If ZITADEL's API cannot be read (unreachable, error status, timeout) the target answers `503` and the token request fails. An organisation that has no metadata gets `200` and no `tenant_id`.
- **First-binding guard.** Whoever can write an organisation's metadata chooses the tenant of every token of that organisation, so the target keeps the first binding it sees (organisation to tenant) in `.stack/claims-state/bindings.json`, refuses a tenant that is already bound to another organisation and refuses a changed tenant of a bound organisation (no `tenant_id`, logged as `CONFLICT`). Changing a binding on purpose is an operator step: `./up.sh reset`, or delete the entry from that file (the target notices the changed file at its next call, no restart needed). `add-tenant.sh` reads the same file and refuses a binding the target would refuse, but the file only knows tenants that have had a first token request, so the target is the authority. The metadata is written only by `add-tenant.sh` with the bootstrap token; the organisations' users have no management rights.
- **Read-only service user.** The target reads organisation metadata with the token of `eolent-claims`, whose instance role is `IAM_OWNER_VIEWER`. Checked on ZITADEL v4.20.6: it can read organisation metadata and cannot write metadata or settings, change members, or create targets or organisations (all answer 403). Its token is reachable from the compose network, which is why the role matters.

## What it loosens

ZITADEL refuses to call private addresses from actions by default. The claim target runs on the compose network, so the setup **replaces** the default deny list of ZITADEL's outbound HTTP client (`ZITADEL_HTTPCLIENT_DENYLIST`) with the same list in which one range is opened: **the compose network's own subnet `172.30.250.0/24`** (the default, or the stack's `EOLENT_IDP_SUBNET`, fixed per stack; `lib.sh` splits `172.16.0.0/12` into the ranges around it). Everything else of the default stays denied: `localhost`, `0.0.0.0/8`, `10.0.0.0/8`, `100.64.0.0/10`, `127.0.0.0/8`, `169.254.0.0/16`, `192.168.0.0/16`, `198.18.0.0/15`, `::/128`, `::1/128`, `fc00::/7`, `fe80::/10`.

This is still a loosening: a ZITADEL that may call a private subnet lets whoever can create an action target make it call services there. **Never copy this setting to a deployment.** `check-denylist.py` compares the list `lib.sh` builds (for the default subnet and for five others) with ZITADEL's own `defaults.yaml` at the pinned tag (CI runs it; run it again when `ZITADEL_VERSION` changes). `check.sh --full` proves that targets at private addresses outside the subnet are refused; in the wide mode it skips those probes and says so.

If ZITADEL does not accept the list, `bootstrap.sh` fails with the reason; it does not fall back. A developer who accepts the wide state on purpose sets `EOLENT_IDP_WIDE_DENYLIST=yes` before `./up.sh` (the list is then `169.254.0.0/16` only, so ZITADEL's client may call every other private and loopback range) and `up.sh` prints a warning.

## Guards

- `up.sh`, `bootstrap.sh`, `add-tenant.sh`, `add-user.sh`, `password.sh`, `login.sh` and `check.sh` refuse to run when `ASPNETCORE_ENVIRONMENT` or `DOTNET_ENVIRONMENT` is `Production` or when ZITADEL's domain in `.stack/.env` is not `localhost`.
- The claim target exits at start-up in the `Production` environment (the compose file sets `Development`, because ASP.NET's default is `Production`).
- ZITADEL's own files are fetched at the version in `ZITADEL_VERSION` and are **not** part of this repository. `ZITADEL_FILES.sha256` holds the SHA-256 of `docker-compose.yml` and `.env.example` at that tag; `up.sh` stops when they differ. To move to another version: change `ZITADEL_VERSION`, read the diff of the two files, update the checksums, run `./check-denylist.py`, run `./up.sh reset`, `./up.sh`, `./bootstrap.sh`, `./check.sh --full`, and re-verify the facts below.

## Facts about ZITADEL v4.20.6 the scripts rely on

- Access tokens are JWTs only when the application (and machine user) is created with the JWT type; the default is opaque.
- `restWebhook` targets are called but their answer is ignored; only `restCall` applies it. Executions are on the functions `preaccesstoken` and `preuserinfo`; a claim key that starts with `urn:zitadel:iam` is reserved and a key the token already has is not overwritten.
- The request does not carry the organisation's metadata; the target reads it with `POST /v2/organizations/{id}/metadata/search` (values are base64).
- ZITADEL checks a new target's address when the target is **created**: the name must resolve (so the claim target container is started first) to an address the deny list allows.
- A human login without a browser: `POST /v2/sessions` with the login name and password, then `POST /v2/oidc/auth_requests/{id}` with the **login client's** token (the bootstrap token is refused), then the token endpoint with the PKCE verifier. `login.sh` does this.
- `sub` is ZITADEL's numeric user id; the organisation of the user arrives as `urn:zitadel:iam:user:resourceowner:id`, which is not a tenant id and is not used.

## A host that signs in with it

`./host-env.sh` prints the settings of a host generated by `eolent new` as environment variables (`export $(./host-env.sh)`, then `dotnet run`): the issuer and audience, `Identity:AutoProvision` **off**, the first tenant (Acme, with the id the claim target puts into its tokens) with the invitation of `admin@acme.test`, and the host operator (the user of the host organisation). The first sign-in of `admin@acme.test` binds the invitation by its verified e-mail; anyone else needs an invitation from that administrator. A development host accepts the provider on plain http (`RequireHttpsMetadata` is off in Development only).

An application of one organisation (`eolent new --tenancy single`, the default since the single mode) takes `export $(./host-env.sh --single)` instead: the issuer and audience, `Identity:AutoProvision` off, the built-in tenant set to Acme's id (`Eolent:Tenancy:BuiltInTenantId`, so the `tenant_id` that the claim target puts into Acme's tokens names it) and `admin@acme.test` as its first administrator (`Identity:Bootstrap:TenantAdministrators`); no host operator and no tenant bootstrap, which a single host refuses. A single host does not need the claim target: a token with no `tenant_id` is a user of its built-in tenant, so your own provider needs no claim mapping for it.

Another tenant: a host operator creates it (`POST /api/v1/tenants`, which returns the tenant id), then `./add-tenant.sh <that id> "Name" admin@name.test` creates its organisation with that id in the metadata.

The **web project** of the application (`web/`, written by `@eolent/web` through `eolent new <Name> --web` or `eolent web add`) signs in at this provider: `./web-env.sh > <application>/web/.env.local` writes its three settings (issuer, client id, scopes with the audience), and the client's redirect URI is `http://localhost:5173/callback`, the Vite dev server.

`build/check-reference-idp-e2e.sh` (CI runs it after `check.sh --full`) does exactly this with a host generated from the template and a real PostgreSQL, and checks the 401 for a person without an invitation, the invitation path, `GET /api/v1/me/access`, the host operator, a second tenant, and the 403 when a tenant's administrator names another tenant.

## For an application of your own

The generated application's `AGENTS.md` ("Run it locally") has the steps and the known gotchas with identity providers. Most hold for any provider (JWT access token, `tenant_id` and the e-mail claims in the access token, `sub` as the provider's id, invitations before sign-in, https outside Development); the scope URN, the organisation claim and the one-tenant guard are ZITADEL or reference-setup specific.
