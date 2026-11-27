# AppPrefix (web)

The web project of an Eolent application: Vite and React on the Eolent kit (`@eolent/shell`, `core`, `ui`, `api-client`). It signs the person in at your identity provider (authorization code with PKCE), asks the host what the person may do (`GET /api/v1/me/access`) and shows the modules you register in `src/modules/index.ts`.

```bash
npm install
cp .env.example .env.local        # the issuer, the client and the scopes of your identity provider
eolent web sync                   # the host's OpenAPI description -> openapi/v1.json -> the typed client (run from the solution folder)
npm run dev                       # http://localhost:5173, proxying /api to the host at http://localhost:5000
```

The screens of the platform are in it from the start, each for the people who hold its permission and in English and Czech: **Users** and **Roles** (`@eolent/identity`: invite, disable, give a role, decide which permissions a role holds), the **Audit log** (`@eolent/audit`) and, for a host operator, **Tenants** (`@eolent/tenants`). They are registered at the end of `src/modules/index.ts` after your own modules; if a screen of yours has one of their paths, theirs is skipped with a warning in the browser's console. They are typed with the kit's own description of the platform operations, which `npm run typecheck` of the checks that generate this project compare with the host's; delete a registration line to leave one out.

Screens for an entity: `eolent entity add <Entity> --module <Module> --ui` (from the solution folder). Checks: `npm run typecheck`, `npm test`, `npm run build`.

With the reference identity provider of eolent-dotnet (`deploy/reference-idp`), `./web-env.sh > <this folder>/.env.local` writes the three settings.
