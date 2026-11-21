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
// Mixed case, accents and equal names: the order is the database's collation, which JavaScript's sort does not know, so the pages are compared with the unpaged list in the same sort.
for (const name of ["pear", "Apple", "apple", "Éclair", "éclair", "Zebra", "zebra", "fig", "apple"]) {
  const res = await call("/api/v1/widgets", { method: "POST", body: JSON.stringify({ name: `${name} ${run}` }) });
  assert.equal(res.status, 201);
  made.push(res.body);
}

const filter = `filter[name]=${made.map((w) => encodeURIComponent(w.name)).join(",")}`;

for (const sort of ["name", "-name", "createdAt", "-createdAt"]) {
  const whole = await call(`/api/v1/widgets?limit=200&sort=${sort}&${filter}`);
  assert.equal(whole.status, 200);
  assert.equal(whole.body.items.length, made.length, `sort=${sort}: the unpaged list has every widget`);

  const seen = [];
  let cursor;
  for (let page = 0; page < 1000; page++) {
    const res = await call(`/api/v1/widgets?limit=1&sort=${sort}&${filter}${cursor ? `&cursor=${encodeURIComponent(cursor)}` : ""}`);
    assert.equal(res.status, 200, `sort=${sort} page ${page}: ${JSON.stringify(res.body)}`);
    seen.push(...res.body.items);
    cursor = res.body.nextCursor;
    if (!cursor) break;
  }
  assert.deepEqual(seen.map((w) => w.id), whole.body.items.map((w) => w.id), `sort=${sort}: the pages, one item each, are the unpaged list in the same order`);
}

console.log("Paging under name and createdAt, both directions, with mixed-case and accented names: ok");
