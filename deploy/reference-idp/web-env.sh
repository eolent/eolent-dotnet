#!/usr/bin/env bash
# The settings of the web project of an application (web/, written by @eolent/web) for this reference identity provider, as the lines of its .env.local. LOCAL USE ONLY.
#   ./web-env.sh > <your application>/web/.env.local
# The client is the one bootstrap.sh created (authorization code with PKCE, redirect URI http://localhost:5173/callback by default; set EOLENT_IDP_REDIRECT_URIS before bootstrap.sh for another one).
# shellcheck source=lib.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
refuse_unless_local
[ -f "$SECRETS/project-id" ] && [ -f "$SECRETS/client-id" ] || die "run ./bootstrap.sh first"
cat <<VARS
VITE_AUTHORITY=$(base_url)
VITE_CLIENT_ID=$(cat "$SECRETS/client-id")
VITE_SCOPE="openid profile email urn:zitadel:iam:org:project:id:$(cat "$SECRETS/project-id"):aud offline_access"
VARS
