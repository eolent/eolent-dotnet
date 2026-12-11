# Sign in in production, and identity provider gotchas

Part of this application's [AGENTS.md](../../AGENTS.md), kept apart so that the root file stays short.

## Sign in in production

The web project signs in with `oidc-client-ts` (authorization code with PKCE, no client secret). Settings (`web/.env.local` or the build environment): `VITE_AUTHORITY` (the issuer), `VITE_CLIENT_ID`, `VITE_SCOPE`. At your provider the application is a **public client** (a user-agent or SPA application, no secret) with the redirect URI `https://<your host>/callback` and the post-logout redirect URI `https://<your host>` (the origin, without a path: the application sends `window.location.origin`, and a provider that does not know the exact address refuses the sign-out; the reference setup registers the origin of each redirect URI).

- **Scopes:** `openid profile email`, the scope that puts your API's audience into the access token (ZITADEL: `urn:zitadel:iam:org:project:id:<project id>:aud`), and `offline_access`.
- **The session renews itself** with a refresh token (`offline_access`): the provider must allow the refresh token grant for the application. Without it the session ends when the access token expires and the person sees "Your session has ended" and signs in again.
- **Where the tokens live:** in the browser's `sessionStorage`, so a reload keeps the session and a new tab asks to sign in again (a click, while the provider's own session lasts). Any script that runs in the page can read them: keep the page free of injected script (a Content-Security-Policy, no untrusted dependencies).
- **Lifetimes and rotation at your provider:** keep the access token short (an hour), give the refresh token an idle and an absolute lifetime, and switch on **rotation at every use** (the old refresh token then stops working). At ZITADEL v4.20.6 (checked against the reference setup) a refresh token is rotated at every use and a used one is refused, but a refused reuse does **not** end the chain (the newer token keeps working): a stolen token that is used after the person's own renewal is refused, one used first is not detected. A provider without rotation is not a place for a refresh token in a browser: leave `offline_access` out and accept that the session ends with the access token, or put a backend in front that holds the tokens.
- **When the host refuses the token** (revoked, a changed tenant, a removed user) the application drops it and shows "Your session has ended", and the sign-in returns to the page the person was on.
- There is no token picker or test token in the web project: it exists only for the reference provider's scripts (`deploy/reference-idp/login.sh`), never in a browser.

## Known gotchas with identity providers

Items marked (ZITADEL) or (reference setup) are specific to them; the others hold for any provider.

- **The access token must be a JWT.** ZITADEL issues opaque tokens unless the application (and a machine user) is created with the JWT token type; the host cannot validate an opaque one and answers 401.
- **The audience has to be asked for (ZITADEL).** At ZITADEL the project id appears in `aud` only when the client requests the scope `urn:zitadel:iam:org:project:id:<project id>:aud`. A token without it is refused (401).
- **`tenant_id` is a claim that the provider must add** (a multi deployment; a single one needs none). Any provider needs a claim action or token enrichment for it; (ZITADEL) its own organisation claim is a number, not a tenant id. The reference setup adds `tenant_id` from organisation metadata with an action; an organisation without that metadata gets tokens without it, and the host refuses them (a host operator's token has none on purpose).
- **`email` and `email_verified` must be in the access token.** ZITADEL puts them in the id token and userinfo only; the reference setup's action adds them. An unverified address never binds an invitation.
- **`sub` is the provider's id, not a UUID.** The identity module maps `(iss, sub)` to the person; do not use the token's `sub` as an Eolent id.
- **Nobody can sign in without an invitation** while `Identity:AutoProvision` is off (the production default): a valid token of a person with no invitation is 401. Invite first, then sign in.
- **A provider on plain http works in Development only**; elsewhere the authority must be https (`RequireHttpsMetadata`).
- **One tenant claim per organisation (reference setup).** The reference setup binds the first organisation that reports a tenant id and refuses a second one that repeats it (no `tenant_id`, so 401); that is a guard, not a bug.
