# Rehearsal: a generated application changes its identity provider

- **Date:** 2026-12-19
- **Step:** C6 of the hub plan [change of sign-in provider](https://github.com/eolent/eolent/blob/main/docs/plans/change-of-issuer.md) (ADR 0037, `spec/tokens.md` section 5b)
- **Code:** this repository at `41180429` (packages built from it as `0.2.0-alpha.12`), the hub plan as merged on 2026-12-19
- **Result:** the rule works as the plan describes. Nothing in the product was wrong. Two statements of the plan and some gaps of the local tooling are recorded under [What the plan or the tooling got wrong](#what-the-plan-or-the-tooling-got-wrong).

This is what one agent saw on one machine on one day, with one application and two local providers. It is not a measurement and does not show that a real provider behaves the same.

## What was rehearsed

An application made by `eolent new Tickets --tenancy single` (the default), with a PostgreSQL 17 of its own, moved from the reference provider (ZITADEL v4.20.6, issuer `http://localhost:18081`) to a **second, separate run** of the same reference provider (own Docker Compose project, own volumes, own project and web application, issuer `http://localhost:18082`). Both were bootstrapped with the same first-tenant id, so the single host's built-in tenant matched the `tenant_id` of both. The two providers have different subjects for the same person and different audiences (each has its own project).

| Person | At the old provider | At the new provider | Why |
| --- | --- | --- | --- |
| `admin@acme.test` | tenant administrator | same address | the listed administrator |
| `user@acme.test` | role `Viewer` (`Identity.Users.Read`) | same address | a user with a role |
| `carol` | `carol@acme.test`, role `Viewer` | `carol.new@acme.test` | cannot move: another address |
| `dave@acme.test` | signed in once, then disabled | same address | a leaver: stays out |

Not rehearsed: a `multi` deployment (host operators, `tenant_id` written by the provider, plan section 5), the web project's sign-in settings, a group mapping (section 6), a provider other than ZITADEL, two instances of the host.

## Setting up two providers side by side

The reference provider's scripts are made for one stack at a time (its README says so): both stacks would take port 8080, the network `zitadel` and the subnet `172.30.250.0/24`, and `up.sh` refuses to start when another stack's network `zitadel` exists, which includes a stopped one. The rehearsal ran on a machine that has such a stack, so it used a **local, uncommitted patch** of `deploy/reference-idp` (the change is not part of this pull request):

- `lib.sh`: the stack folder, the subnet, the deny list, the network name and the claim target's image name taken from environment variables (`EOLENT_IDP_STACK`, `C6_SUBNET`, `C6_DENYLIST`, `C6_NETWORK`, `C6_CLAIMS_IMAGE`); `compose.override.yml` uses the last two;
- the generated `docker-compose.yml` (checksum verified first): the network name in the two places Traefik uses it, and `--providers.docker.constraints=Label(com.docker.compose.project, <project>)`, so that one Traefik does not route to the other stack's containers (they would define routers and services of the same names);
- `.env`: `ZITADEL_EXTERNALPORT` and `PROXY_HTTP_PUBLISHED_PORT` set to 18081 and 18082, which makes the issuers differ;
- a subnet of its own per stack, with the deny list that opens exactly that subnet (the shipped list splits `172.16.0.0/12` around `172.30.250.0/24`; the other two subnets were opened the same way);
- `bootstrap.sh` without `--build` (the claim target's image was tagged under another name from the one that exists locally);
- `up.sh` was not used; its steps were done by hand, and `up.sh reset` was never run (it removes the image `eolent-reference-idp-claims:local`, which every stack uses).

Then, for each stack: `docker compose up --wait` of ZITADEL's four services, `bootstrap.sh`, `add-user.sh` for the extra people.

## The steps of plan section 8

All calls are `curl` with the access token that `login.sh` prints; `$IDP` is `deploy/reference-idp`.

**Before the move (the old provider).** The host started with `host-env.sh --single` of the old stack. `admin@acme.test` signed in (the bootstrap administrator), created the role `Viewer`, granted it `Identity.Users.Read`, invited `user@`, `carol@` and `dave@`, and gave `Viewer` to the first two. All four signed in once; `user@acme.test` could list users. The administrator then disabled `dave@acme.test`.

**The baseline, no former issuer.** The host restarted against the new provider only (`host-env.sh --single` of the new stack): all four got `401 Eolent.Unauthenticated`, the administrator included, although `host-env.sh` also sets `Identity:Bootstrap:TenantAdministrators` to `admin@acme.test`. This is the problem of plan section 1.

**1. Disable everybody who has left.** `dave@acme.test` was the leaver (disabled above). There were four users, so the list was read by eye; the last sign-in time is in the user representation (`lastSeenAt`).

**2. The new issuer's tokens carry a verified address.** `login.sh admin@acme.test --claims` against each stack, the access token:

```text
old: iss http://localhost:18081, tenant_id 1111…5555, email admin@acme.test, email_verified true
new: iss http://localhost:18082, tenant_id 1111…5555, email admin@acme.test, email_verified true
```

Both have `sub` (different numbers) and an `aud` list with the application's client id and the project id (different at each provider).

**3. New host operators.** Not applicable (`single`).

**4. Restart with the new issuer and the former issuer.** `host-env.sh --single` of the new stack gave the issuer, the audience and the built-in tenant; added:

```text
Identity__FormerIssuer__Issuer=http://localhost:18081
Identity__FormerIssuer__Until=2027-02-01T00:00:00Z
Identity__FormerIssuer__Administrators__0=admin@acme.test
```

Before that, the same settings with an `Until` of 2027-09-01 (more than 90 days ahead) made the host refuse to start: `Identity:FormerIssuer:Until is more than 90 days ahead: a rule that moves people is for a limited time.`

**5. The listed administrator signs in first and looks at the users.** `GET /api/v1/me/access` answered 200. `GET /api/v1/users` then showed, as `email status roles awaitingMove`:

```text
dave@acme.test     disabled  0  true
carol@acme.test    active    1  true
user@acme.test     active    1  true
admin@acme.test    active    1  false
```

`filter[awaitingMove]=true` listed the first three. Then the others signed in at the new provider:

| Person | Answer | After |
| --- | --- | --- |
| `user@acme.test` | 200, same user id | `awaitingMove` false, role kept |
| `carol.new@acme.test` | 401 | no user with that address: nothing moved, nothing written |
| `dave@acme.test` | 401 | still disabled and `awaitingMove` true |

**6. Reset those who cannot move, then remove the setting.** `POST /api/v1/users/{id}/actions/reset-sign-in` with `{"email":"carol.new@acme.test"}` answered 200 with status `invited`, the new address and the `Viewer` role. `carol.new@acme.test` then signed in (200), the user was `active` with the same id and the role, and could list users. The reset of the disabled `dave@acme.test` answered `409 Identity.Users.ResetDisabled` ("Enable the user first, then reset the sign-in.").

The setting was then removed and the host restarted at the new provider alone: administrator, `user@` and `carol.new@` signed in (200), `dave@` got 401, and `awaitingMove` was false for everybody.

**A person enabled after the rule is off.** `dave@acme.test` was enabled, signed in (401: bound to the former issuer, the rule is off), reset without an address (`invited`, no roles), signed in at once (200), and was disabled again. This is the plan's statement "enabled later, they need the reset".

**Going back once.** The host restarted with the **old** provider's issuer and audience, the new issuer as the former issuer, the same `Until` and the same administrator:

- `admin@acme.test` and `user@acme.test` signed in at the old provider: 200, moved back, same ids and roles;
- `carol@acme.test` (her address at the old provider): 401, because the user was reset to `carol.new@acme.test` and is bound to the new issuer; `awaitingMove` was true for `carol.new@acme.test`;
- the administrator reset her once more with `{"email":"carol@acme.test"}`; she signed in (200) with the role;
- `dave@acme.test` stayed out (disabled).

So a reset is not undone by a token of the old issuer, as the plan says, and moving back needs one more reset for each person who was reset.

## What the data shows

- **Ids, roles and status stayed** for every person who moved; `user@` and `admin@` kept their user ids across both moves.
- **Audit:** every move wrote **two** entries with one trace id: the kernel's automatic one (`/issuer`, `/subject`) and an explicit one that also names the matched address (`/email`, old and new equal). Accepting an invitation writes one. The code says this is on purpose (`SignIn.cs`, the comment above the explicit entry).
- **Events in the outbox** at the end (count by type): `identity.user.moved` 4 (two people, two moves each), `identity.user.sign-in-reset` 3 (`carol` twice, `dave` once), `identity.user.activated` 7.
- **A refused sign-in is silent.** A person who cannot move, and the disabled one, get the same `401 Eolent.Unauthenticated` as an unknown person, and the host's log has no line saying why. An operator who wants to know who is refused has to compare the users list with the people who complain.

## What the plan or the tooling got wrong

1. **Plan sections 3 and 12 say a move writes "an audit entry" and the tests prove "one audit entry"; it writes two** (see above). The behaviour is deliberate and documented in the code, so the plan's wording should say "an automatic entry and an explicit one", and the tests of both stacks should expect that. The Kotlin implementation should be checked for the same.
2. **Plan section 8, step 6, "Remove the setting when nobody is waiting".** A disabled leaver stays `awaitingMove: true` for as long as the rule is on, so with a disabled person in the list "nobody is waiting" never holds. The step should say "nobody **active** is waiting", and the guide could say that the list `filter[awaitingMove]=true&filter[status]=active` is what to look at.
3. **The reference provider cannot run twice on one machine, nor next to a stopped stack of another folder,** without the patch described above: the network name and subnet are fixed, `up.sh` refuses on a stopped stack's network, and Traefik routes by container labels on the whole Docker host. A rehearsal of a change of provider is the first use that needs two stacks, so the scripts could take the network name, the subnet and the ports as settings (with the deny list derived from the subnet). Done afterwards: `EOLENT_IDP_PROJECT`, `EOLENT_IDP_NETWORK`, `EOLENT_IDP_SUBNET` and `EOLENT_IDP_PORT`, see the README of `deploy/reference-idp`, "Two stacks".
4. **`up.sh reset` removes the claim target's image by its fixed name** (`eolent-reference-idp-claims:local`), which every stack on the machine uses; a stack that is down loses its image and rebuilds it at the next `bootstrap.sh`. Harmless but surprising. Fixed with the same change: the image is tagged per stack and `reset` removes only its own.
5. **The pinned SDK:** `global.json` asks for 10.0.405 and the machine had 10.0.401. The rehearsal used an uncommitted local change of that one line (reverted).

## Cleaning up

The host, the application's PostgreSQL container, both provider stacks (`docker compose -p <project> down -v`, their own volumes only) and the extra image tag were removed by name; the template and the tool installed for the application were uninstalled.
