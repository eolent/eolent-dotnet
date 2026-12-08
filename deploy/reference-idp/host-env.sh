#!/usr/bin/env bash
# The settings an Eolent host needs to sign people in with this reference identity provider, as KEY=VALUE lines (ASP.NET Core environment variable names). LOCAL USE ONLY.
#   export $(./host-env.sh)        then start the host (dotnet run) in the same shell. The variables stay in that shell (first-tenant bootstrap on, the host operator, AutoProvision off): use a
#                                  subshell, `( export $(./host-env.sh); dotnet run ... )`, or a new terminal for anything else
# They set: the issuer and audience of the tokens; the first tenant (Acme, with the id the claim target puts into its tokens) and the invitation of its first administrator (admin@acme.test: the first sign-in binds
# that invitation by the verified e-mail); the host operator (the user of the host organisation); and Identity:AutoProvision off, so only invited people can sign in.
#   export $(./host-env.sh --single)   the same for an application of one organisation (`eolent new --tenancy single`, the default): its built-in tenant is Acme (Eolent:Tenancy:BuiltInTenantId set to the
#                                  id the claim target puts into Acme's tokens, so they match), admin@acme.test is invited as its first administrator (Identity:Bootstrap:TenantAdministrators), and there is no host operator
#                                  and no tenant bootstrap. A single host needs no tenant claim at all: a token without one is a user of the built-in tenant.
# Every value is free of whitespace, because `export $(./host-env.sh)` splits on it.
# shellcheck source=lib.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
refuse_unless_local
mode=multi
case "${1:-}" in
  "") ;;
  --single) mode=single ;;
  *) die "usage: ./host-env.sh [--single]" ;;
esac
[ -f "$SECRETS/project-id" ] && [ -f "$SECRETS/first-tenant-id" ] || die "run ./bootstrap.sh first"
if [ "$mode" = single ]; then
  cat <<VARS
Authentication__Authority=$(base_url)
Authentication__Audience=$(cat "$SECRETS/project-id")
Identity__AutoProvision=false
Eolent__Tenancy__BuiltInTenantId=$(cat "$SECRETS/first-tenant-id")
Identity__Bootstrap__TenantAdministrators__0=admin@acme.test
VARS
  exit 0
fi
ADMIN="$(admin_token)"
OPERATOR="$(api "$ADMIN" POST /v2/users '{"queries":[{"userNameQuery":{"userName":"zitadel-admin@eolent-host.localhost","method":"TEXT_QUERY_METHOD_EQUALS"}}]}' | jq -r '.result[0].userId // empty')"
[ -n "$OPERATOR" ] || die "cannot find the host operator in ZITADEL"
cat <<VARS
Authentication__Authority=$(base_url)
Authentication__Audience=$(cat "$SECRETS/project-id")
Identity__AutoProvision=false
Identity__Bootstrap__HostOperators__0__Issuer=$(base_url)
Identity__Bootstrap__HostOperators__0__Subject=$OPERATOR
Identity__Bootstrap__HostOperators__0__DisplayName=HostOperator
Tenants__Bootstrap__Enabled=true
Tenants__Bootstrap__Id=$(cat "$SECRETS/first-tenant-id")
Tenants__Bootstrap__Slug=acme
Tenants__Bootstrap__Name=Acme
Tenants__Bootstrap__AdministratorEmail=admin@acme.test
VARS
