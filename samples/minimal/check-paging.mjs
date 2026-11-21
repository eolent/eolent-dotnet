// Pages through the widgets of the running sample under every sort the operation declares, one item at a time, and checks the cursor keeps its promises:
// every widget once, in order, in both directions. The hub's conformance suite pages under the default sort only. Needs EOLENT_BASE_URL and EOLENT_TOKEN_TENANT_A.

import assert from "node:assert/strict";

const base = process.env.EOLENT_BASE_URL;
const token = process.env.EOLENT_TOKEN_TENANT_A;
assert.ok(base && token, "EOLENT_BASE_URL and EOLENT_TOKEN_TENANT_A must be set");

const call = async (path, init = {}) => {
  const res = await fetch(base + path, { ...init, headers: { authorization: `Bearer ${token}`, "content-type": "application/json", ...(init.headers ?? {}) } });
  return { status: res.status, body: await res.json() };
};

const run = Date.now().toString(36);
const made = [];
for (const name of ["pear", "apple", "fig", "apple", "cherry"]) {
  const res = await call("/api/v1/widgets", { method: "POST", body: JSON.stringify({ name: `${name} ${run}` }) });
  assert.equal(res.status, 201);
  made.push(res.body);
}

for (const sort of ["name", "-name", "createdAt", "-createdAt"]) {
  const seen = [];
  let cursor;
  for (let page = 0; page < 1000; page++) {
    const res = await call(`/api/v1/widgets?limit=1&sort=${sort}&filter[name]=${made.map((w) => encodeURIComponent(w.name)).join(",")}${cursor ? `&cursor=${encodeURIComponent(cursor)}` : ""}`);
    assert.equal(res.status, 200, `sort=${sort} page ${page}: ${JSON.stringify(res.body)}`);
    seen.push(...res.body.items);
    cursor = res.body.nextCursor;
    if (!cursor) break;
  }
  assert.equal(seen.length, made.length, `sort=${sort}: every widget exactly once`);
  assert.equal(new Set(seen.map((w) => w.id)).size, made.length, `sort=${sort}: no widget twice`);
  const key = sort.replace("-", "");
  const sorted = [...seen].sort((a, b) => (a[key] < b[key] ? -1 : a[key] > b[key] ? 1 : 0));
  if (sort.startsWith("-")) sorted.reverse();
  assert.deepEqual(seen.map((w) => w[key]), sorted.map((w) => w[key]), `sort=${sort}: in order`);
}

console.log("Paging under name and createdAt, both directions: ok");
