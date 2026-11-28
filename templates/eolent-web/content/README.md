# AppPrefix (web)

<!--#if (AuthOwn)-->
The web project of an Eolent application whose host issues its own tokens (`eolent new <Name> --auth own`): Vite and React on the Eolent kit (`@eolent/shell`, `core`, `ui`, `api-client`). It signs the person in with a password form (`src/session.ts`: the kit's `createPasswordSession` over **your application's own login**), asks the host what the person may do (`GET /api/v1/me/access`) and shows the modules you register in `src/modules/index.ts`.

**What the host must have for it to work:** a login at `POST /api/v1/login` (or `VITE_LOGIN_PATH`) that takes `{ "email", "password" }`, checks the password against your accounts and answers `{ "token": "<IOwnTokenIssuer.Issue(accountId, tenantId)>", "name"?: "..", "email"?: ".." }` (or problem details on a refusal), and the access endpoint of your first module, `app.MapEolentAccess("<module>")` in the host and in the module's manifest test. Until they exist the form answers with an error and the shell cannot load the person's permissions. The token lives in sessionStorage, where any script that runs in the page can read it, and there is no renewal: when it expires (put `exp` in it) or the host refuses it, the person signs in again.
<!--#else-->
The web project of an Eolent application: Vite and React on the Eolent kit (`@eolent/shell`, `core`, `ui`, `api-client`). It signs the person in at your identity provider (authorization code with PKCE), asks the host what the person may do (`GET /api/v1/me/access`) and shows the modules you register in `src/modules/index.ts`.
<!--#endif-->

```bash
npm install
<!--#if (AuthOwn)-->
cp .env.example .env.local        # only to change the login path
<!--#else-->
cp .env.example .env.local        # the issuer, the client and the scopes of your identity provider
<!--#endif-->
eolent web sync                   # the host's OpenAPI description -> openapi/v1.json -> the typed client (run from the solution folder)
npm run dev                       # http://localhost:5173, proxying /api to the host at http://localhost:5000
```

<!--#if (AuthOwn)-->
The screens of the platform that this host has are in it from the start, each for the people who hold its permission and in English and Czech: the **Audit log** (`@eolent/audit`) and, for a host operator, **Tenants** (`@eolent/tenants`). There are no Users and Roles screens: the accounts and the grants are your application's own (`OwnGrantStore`). They are registered at the end of `src/modules/index.ts` after your own modules; if a screen of yours has one of their paths, theirs is skipped with a warning in the browser's console; delete a registration line to leave one out.
<!--#else-->
The screens of the platform are in it from the start, each for the people who hold its permission and in English and Czech: **Users** and **Roles** (`@eolent/identity`: invite, disable, give a role, decide which permissions a role holds), the **Audit log** (`@eolent/audit`) and, for a host operator, **Tenants** (`@eolent/tenants`). They are registered at the end of `src/modules/index.ts` after your own modules; if a screen of yours has one of their paths, theirs is skipped with a warning in the browser's console. They are typed with the kit's own description of the platform operations, which `npm run typecheck` of the checks that generate this project compare with the host's; delete a registration line to leave one out.
<!--#endif-->

Screens for an entity: `eolent entity add <Entity> --module <Module> --ui` (from the solution folder). Checks: `npm run typecheck`, `npm test`, `npm run build`.

<!--#if (!AuthOwn)-->
With the reference identity provider of eolent-dotnet (`deploy/reference-idp`), `./web-env.sh > <this folder>/.env.local` writes the three settings.
<!--#endif-->
