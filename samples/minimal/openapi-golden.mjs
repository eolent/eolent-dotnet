// Keeps the sample's OpenAPI description in the repository as a golden file (samples/minimal/openapi.v1.json), so a change of the API shows in the diff of the pull request that makes it, and the frontend
// kit (eolent-react, @eolent/api-client) can take its copy from here.
//
//   node samples/minimal/openapi-golden.mjs check    fails when the running sample's description differs from the golden file (CI)
//   node samples/minimal/openapi-golden.mjs update   rewrites the golden file from the running sample
//
// EOLENT_BASE_URL is the base URL of the running sample (default http://localhost:8080).

import { readFileSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import assert from "node:assert/strict";

// "bench" as the second argument takes the golden file of the host with EOLENT_SAMPLE_BENCH=1 (the gadgets module); without it, the published description.
const golden = join(dirname(fileURLToPath(import.meta.url)), process.argv[3] === "bench" ? "openapi.bench.v1.json" : "openapi.v1.json");
const base = (process.env.EOLENT_BASE_URL ?? "http://localhost:8080").replace(/\/+$/, "");
const res = await fetch(`${base}/openapi/v1.json`);
assert.equal(res.status, 200, `GET /openapi/v1.json returned ${res.status}`);
const current = `${JSON.stringify(await res.json(), null, 2)}\n`;

if (process.argv[2] === "update") {
  writeFileSync(golden, current);
  console.log(`${golden} rewritten`);
} else if (process.argv[2] === "check") {
  if (readFileSync(golden, "utf8") !== current) {
    console.error(`The OpenAPI description of the sample differs from ${golden}. Run: node samples/minimal/openapi-golden.mjs update${process.argv[3] === "bench" ? " bench" : ""}, and commit the file.`);
    process.exit(1);
  }
  console.log("The OpenAPI description matches the golden file.");
} else {
  console.error("Usage: node samples/minimal/openapi-golden.mjs check|update [bench]");
  process.exit(2);
}
