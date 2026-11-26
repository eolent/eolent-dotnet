# AppPrefix (web)

The web project of an Eolent application: Vite and React on the Eolent kit (`@eolent/shell`, `core`, `ui`, `api-client`). It signs the person in at your identity provider (authorization code with PKCE), asks the host what the person may do (`GET /api/v1/me/access`) and shows the modules you register in `src/modules/index.ts`.

```bash
npm install
cp .env.example .env.local        # the issuer, the client and the scopes of your identity provider
eolent web sync                   # the host's OpenAPI description -> openapi/v1.json -> the typed client (run from the solution folder)
npm run dev                       # http://localhost:5173, proxying /api to the host at http://localhost:5000
```

Screens for an entity will come from `eolent entity add <Entity> --module <Module> --ui` (GL1b, not built yet); until then write the pages in `src/modules/` by hand. Checks: `npm run typecheck`, `npm test`, `npm run build`.

With the reference identity provider of eolent-dotnet (`deploy/reference-idp`), `./web-env.sh > <this folder>/.env.local` writes the three settings.
