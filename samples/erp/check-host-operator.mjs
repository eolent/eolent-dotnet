// Checks that the host operator of the fixtures can use the tenants screens of the frontend kit on the running ERP sample: it reads its access within a tenant (X-Eolent-Tenant, spec/permissions.md section 4)
// and gets the permissions of the tenants screens, it lists the tenants, and the host principal without grants is refused. Needs EOLENT_BASE_URL and EOLENT_SAMPLE_TOKENS_FILE (the file the sample writes).

import assert from "node:assert/strict";
import { readFileSync } from "node:fs";

const base = (process.env.EOLENT_BASE_URL ?? "").replace(/\/+$/, "");
const file = process.env.EOLENT_SAMPLE_TOKENS_FILE;
assert.ok(base && file, "EOLENT_BASE_URL and EOLENT_SAMPLE_TOKENS_FILE must be set");
const tokens = Object.fromEntries(
  readFileSync(file, "utf8")
    .split("\n")
    .filter((line) => line.includes("="))
    .map((line) => [line.slice(0, line.indexOf("=")), line.slice(line.indexOf("=") + 1)]),
);
const tenantA = "6b1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e10";

const call = async (token, path, headers = {}) => {
  const res = await fetch(base + path, { headers: { authorization: `Bearer ${token}`, ...headers } });
  return { status: res.status, body: await res.json().catch(() => undefined) };
};

const operator = tokens.EOLENT_TOKEN_HOST_SWITCH;
const nobody = tokens.EOLENT_TOKEN_HOST;
assert.ok(operator && nobody, "the tokens file names EOLENT_TOKEN_HOST_SWITCH and EOLENT_TOKEN_HOST");

// Without a tenant the tenant-scoped access endpoint answers 400 Eolent.TenantRequired, as the specification says.
const without = await call(operator, "/api/v1/me/access");
assert.equal(without.status, 400);
assert.equal(without.body?.code, "Eolent.TenantRequired");

// Within a tenant it answers, with the host permissions of the tenants screens.
const access = await call(operator, "/api/v1/me/access", { "x-eolent-tenant": tenantA });
assert.equal(access.status, 200, `GET /api/v1/me/access within tenant A returned ${access.status}`);
assert.equal(access.body.tenantId, tenantA);
for (const permission of [
  "Identity.TenantAdministrators.Invite",
  "Tenants.Tenants.Create",
  "Tenants.Tenants.Read",
  "Tenants.Tenants.Suspend",
  "Tenants.Tenants.Switch",
  "Tenants.Tenants.Update",
]) {
  assert.ok(access.body.permissions.includes(permission), `me/access lists ${permission}`);
}
assert.ok(!access.body.permissions.some((p) => p.startsWith("Invoicing.") || p.startsWith("Parties.")), "a host operator holds no tenant permission");

// The tenants list is host-level: no tenant needed.
const tenants = await call(operator, "/api/v1/tenants");
assert.equal(tenants.status, 200, `GET /api/v1/tenants returned ${tenants.status}`);
assert.ok(tenants.body.items.some((t) => t.id === tenantA), "the list has tenant A");

// The host principal without grants still holds nothing.
assert.equal((await call(nobody, "/api/v1/tenants")).status, 403);
assert.equal((await call(nobody, "/api/v1/me/access", { "x-eolent-tenant": tenantA })).status, 403);

console.log("The host operator reads its access within a tenant and lists the tenants.");
