#if (AuthOwn)
# The public image of the application (docs/plans/deployment-kit.md of eolent-dotnet, K3): the web project built to static files, served by Caddy, which also gets the TLS certificate and sends /api and /openapi to the host
# (the service `host` of deploy/compose.yaml). Build it from this folder: the sign-in is the application's own login and needs no setting at build time (VITE_LOGIN_PATH, if you set it, is a build argument).
#   docker build -t web .
#else
# The public image of the application (docs/plans/deployment-kit.md of eolent-dotnet, K3): the web project built to static files, served by Caddy, which also gets the TLS certificate and sends /api and /openapi to the host
# (the service `host` of deploy/compose.yaml). Build it from this folder; the sign-in settings are build arguments because Vite puts them into the files:
#   docker build --build-arg VITE_AUTHORITY=https://idp.example.com --build-arg VITE_CLIENT_ID=... --build-arg VITE_SCOPE="openid profile email ..." -t web .
#endif

# What decides the install (package.json, the lock file, and a folder kit/ of tarballs, only if you install the kit from files you built yourself) is picked out first, so that an edit of code does not install the packages again.
FROM node:24-alpine AS inputs
WORKDIR /ctx
COPY . .
RUN mkdir /inputs && cp package.json /inputs/ && { [ ! -f package-lock.json ] || cp package-lock.json /inputs/; } && { [ ! -d kit ] || cp -r kit /inputs/; }

FROM node:24-alpine AS build
WORKDIR /web
COPY --from=inputs /inputs ./
RUN npm ci --no-audit --no-fund
COPY . .
#if (AuthOwn)
ARG VITE_LOGIN_PATH
ENV VITE_LOGIN_PATH=$VITE_LOGIN_PATH
#else
ARG VITE_AUTHORITY
ARG VITE_CLIENT_ID
ARG VITE_SCOPE
ENV VITE_AUTHORITY=$VITE_AUTHORITY VITE_CLIENT_ID=$VITE_CLIENT_ID VITE_SCOPE=$VITE_SCOPE
# The sign-in settings are in the files the browser gets: a build without them would give a page that cannot sign in.
RUN [ -n "$VITE_AUTHORITY" ] && [ -n "$VITE_CLIENT_ID" ] && [ -n "$VITE_SCOPE" ] || { echo 'Set VITE_AUTHORITY, VITE_CLIENT_ID and VITE_SCOPE (WEB_CLIENT_ID and WEB_SCOPE in deploy/.env): the web project cannot sign in without them.' >&2; exit 1; }
#endif
RUN npm run build

FROM caddy:2-alpine
COPY Caddyfile /etc/caddy/Caddyfile
COPY --from=build /web/dist /srv
