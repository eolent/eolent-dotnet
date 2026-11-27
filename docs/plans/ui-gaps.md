# Plan: the UI gaps that lose work (GL2)

Status: proposed 2026-11-27. Item GL2 of the go-live plan (`GO-LIVE-PLAN.md` in the strategy repository, blocker B3, gate IA): "the P0 and P1 UI findings of strategy PR #1". Builds on GL1 (`docs/plans/entity-add-ui.md`: generated screens, the web project, the browser proof GL1d) and on the UI review of 2026-11-25 (`briefs/sales-invoicing-ui-review-2026-11-25.md` and its implementation brief in the strategy repository).

## Where things stand

The review was made on the sample sales invoicing app. Its react-only items were built in eolent-react on 2026-11-25 and 2026-11-26 (#28 to #51): the session survives a reload, every record has its address, menu groups, toasts, "Go to" palette, unsaved-changes guard, focus to the first refused field, phone layout. What the review left open or partial, **for the P0 and P1 findings**, and what the generated web project of GL1 changes about it:

| Finding | State now | What GL2 does |
|---|---|---|
| A1 (P0) a reload signs the user out | Fixed for a reload and proved in a browser for the generated project (GL1d: reload keeps the session and the record). **Not fixed**: the session does not renew (the template asks for no `offline_access`, so the token expires and the user is signed out in the middle of work, with no message), and a new tab starts signed out (sessionStorage) | GL2a |
| A2 (P1) no tenant name, no user menu | The header shows "Signed in as `<name or sub>`" and the language and theme buttons. The tenant name waits for the backend (the access response has only `tenantId`) | GL2b (spec and backend), GL2c (kit) |
| B1 (P0) record URLs | Done for the generated screens (`/tickets/<id>`, proved by GL1d) and for the kit's modules | none |
| C1 (P0) validation only on the server | Open: the review's "client-side validation" was parked on a question (decision 2 of the implementation brief) | GL2d |
| A7 (P1) the token picker | The sample hides it outside development builds; the generated web project has no picker (it signs in by the authorization code flow). What is missing is the **production** path: the settings, the renewal and the sign-out, written down and tested | GL2a, GL2e |

The other P1 findings (list paging and sorting needing backend totals, payment status, the invoice document view, the company registry lookup) need backend features that are not GL2; they stay in the lists of the implementation brief, and the P2 findings stay in the backlog.

## Decisions (made here, change by editing this file)

1. **Client-side validation comes from the same declaration as the backend's.** `eolent entity add` writes the backend validators from the `--field` declarations (`NotEmpty`, `MaximumLength`, a number range, a required guid); the generator of the screens writes the client rules from the same declarations, so the two cannot drift. No schema is read from OpenAPI (the host's description carries no validators, and adding them is a larger change that the generated screens do not need). The backend stays the authority: a client rule only avoids a round trip and says what is wrong earlier, and every refusal by the backend is still shown as before.
2. **The rules are few and typed**: required, maximum length of a string, an integer, a decimal, a guid, an e-mail for a field called `email`. Each has an English and a Czech text. Anything else is the backend's (a country code that is not ISO, a business rule).
3. **The user menu shows the name from the identity provider's token** (`name`, else `email`, else the subject) and the tenant's name from the access response. The tenant name is a new optional property `tenantName` of `GET /api/v1/me/access` (an additive change of the specification: a client that does not know it ignores it, and a host whose tenant directory has no names omits it); the user's display name is not added (the token has it).
4. **The session stays in sessionStorage** (a script in the page can read it either way, and localStorage would add a copy that outlives the tab); a new tab asks to sign in, which the identity provider's own session makes a click. The renewal is by refresh token: the template asks for `offline_access`, and the reference client is created with the refresh-token grant. A session that cannot be renewed ends with a visible notice and returns to the same address after the sign-in (the kit already keeps the return address).
5. **No tenant switcher** in this item (a user of the generated application has one tenant; a host operator's switching is the platform screens of R7 to R11).

## Steps (one pull request each, merged before the next)

**GL2a, eolent-react and the template: the session.** The kit's session notices that the token cannot be renewed or was refused (`401`) and shows "Your session has ended" with a sign-in button that returns to the same address; unit tests with the fake manager. The `eolent-web` template asks for `offline_access`; the reference provider's client gets the refresh-token grant (`bootstrap.sh`, with `check.sh` asserting it). A section "Sign in in production" in the template `AGENTS.md`: issuer, client id, redirect and post-logout URIs, scopes with the audience, the refresh token, what sessionStorage means. GL1d's browser test gains: sign out returns to the application's sign-in page.

**GL2b, hub and eolent-dotnet: the tenant name.** One small pull request in the hub (`spec/permissions.md` section 4 and the conformance note: optional `tenantName`), then eolent-dotnet: `TenantInfo` gains an optional `Name`, the tenants module fills it, `MapEolentAccess` returns `tenantName` when it is known, the golden OpenAPI files and the tests follow; the hub reference in `build/hub-ref.txt` moves to the commit with the specification change.

**GL2c, eolent-react: the user menu.** `AccessResponse` gains optional `tenantName` (parsed, never required, so an older backend keeps working); the shell header shows the tenant's name beside the title and a user menu (initials, name, the tenant, Sign out, language, theme: the controls that floated or sat in the header move into it); small screens show it in the drawer; keyboard and screen-reader behaviour as the existing dialogs and the palette; the generated App uses it. The browser test checks the name and the tenant in the menu.

**GL2d, eolent-react and the generator: validation.** `@eolent/shell/forms`: `FieldSpec` gains `maxLength` and a rule `kind` (the types it already has), a function `validate(specs, values, t)` that returns the field errors, and the forms call it on submit (and on blur of a field that has been touched): nothing is sent while a rule is broken, the first invalid field takes the focus and the error is under it with `aria-invalid` and `aria-describedby` (the existing first-refused-field behaviour). Texts `shell.validation.*` in English and Czech. The generator writes `required` and `maxLength` into the field specs of the generated page (the lengths of the backend's validators: the CLI knows them), and the generated tests gain "a required field left empty sends nothing and shows the message". The browser test checks one client-side message (no request is made).

**GL2e, close.** The sample and the generated project's documentation list what is done and what waits; the strategy plan and the implementation brief are updated; GL1d's browser test covers the whole path (sign in, tenant and name in the menu, validation message, create, reload, sign out).

## What this does not do

- Server paging with counts, sorting, payment status, the invoice document view, the registry lookup, bulk actions (they need backend features; they are in the implementation brief's lists).
- The P2 findings: toasts exist already; shortcuts beyond the palette, favicon and titles exist; the rest stays in the backlog.
- A tenant switcher, single sign-out across applications, an inactivity timeout (a policy for GL4 and the deployment kit).
- axe in CI (a new development dependency: question 13 of the implementation brief; decided in GL2e if it is cheap).

## Order of the other repositories

The hub change (GL2b, first half) is one line of specification and merges first; eolent-dotnet follows; eolent-react's GL2c reads `tenantName` as optional, so it does not depend on the backend being released. The browser test of GL1d runs in eolent-react's job, so a kit change is proved with the template and the reference provider together.
