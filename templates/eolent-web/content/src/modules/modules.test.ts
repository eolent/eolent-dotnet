import { createAccess } from "@eolent/core";
import { describe, expect, it } from "vitest";
import { catalog, registry } from "./index.ts";

describe("the modules of the application", () => {
  it("register without clashes: every menu entry of a person with no permission is allowed to be empty, and the catalog answers for a culture", () => {
    const access = createAccess({ tenantId: "00000000-0000-0000-0000-000000000000", permissions: [], features: {} });
    expect(() => registry.menu(access)).not.toThrow();
    expect(() => registry.routes(access)).not.toThrow();
    expect(catalog.forCulture("en")).toBeTypeOf("object");
  });
});
