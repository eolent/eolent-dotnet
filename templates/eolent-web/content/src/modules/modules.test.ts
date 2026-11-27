import type { ComponentType } from "react";
import { createAccess, createModuleRegistry } from "@eolent/core";
import { identityModule } from "@eolent/identity";
import { createMessageCatalog } from "@eolent/shell/data";
import { describe, expect, it } from "vitest";
import { catalog, registry } from "./index.ts";
import { registerPlatformModule } from "./platform.ts";

const access = (permissions: readonly string[]) =>
  createAccess({ tenantId: "00000000-0000-0000-0000-000000000000", permissions, features: {} });

describe("the modules of the application", () => {
  it("register without clashes: every menu entry of a person with no permission is allowed to be empty, and the catalog answers for a culture", () => {
    expect(() => registry.menu(access([]))).not.toThrow();
    expect(() => registry.routes(access([]))).not.toThrow();
    expect(catalog.forCulture("en")).toBeTypeOf("object");
  });
});

describe("the platform screens of the kit", () => {
  it("show nothing to a person who holds none of their permissions", () => {
    expect(registry.routes(access([])).filter((route) => /^(identity|audit|tenants)\./.test(route.id))).toEqual([]);
  });

  it("give an administrator the users, the roles and the audit log, and a host operator the tenants", () => {
    const administrator = access(["Identity.Users.Read", "Identity.Roles.Read", "Audit.AuditLogs.Read"]);
    expect(registry.routes(administrator).map((route) => route.path)).toEqual(
      expect.arrayContaining(["/users", "/roles", "/audit-logs"]),
    );
    expect(registry.routes(administrator).map((route) => route.path)).not.toContain("/tenants");
    const operator = access(["Tenants.Tenants.Read"]);
    expect(registry.routes(operator).map((route) => route.path)).toContain("/tenants");
    // Every menu group of the platform screens has a heading in the shell's texts.
    expect(registry.menu(access(["Identity.Users.Read", "Tenants.Tenants.Read"])).map((item) => item.group)).toEqual(
      expect.arrayContaining(["administration", "host"]),
    );
  });

  it("have their texts in the catalog, in both languages", () => {
    for (const culture of ["en", "cs"]) {
      const texts = catalog.forCulture(culture);
      expect(texts["identity.users.title"]).toBeTruthy();
      expect(texts["tenants.title"]).toBeTruthy();
      expect(texts["audit.title"]).toBeTruthy();
    }
  });

  it("give way to a screen of the application with the same path: the module is skipped with one warning and nothing of it is left", () => {
    const own = createModuleRegistry<ComponentType>();
    const ownCatalog = createMessageCatalog();
    const Own: ComponentType = () => null;
    own.register({ name: "Mine", routes: [{ id: "mine.users", path: "/users", component: Own }] });
    const warnings: string[] = [];
    const registered = registerPlatformModule(own, ownCatalog, identityModule(), "identity", { en: { "identity.x": "x" } }, (message) => {
      warnings.push(message);
    });
    expect(registered).toBe(false);
    expect(warnings).toHaveLength(1);
    expect(warnings[0]).toContain("Identity");
    expect(own.routes().map((route) => route.id)).toEqual(["mine.users"]);
    expect(own.modules()).toEqual(["Mine"]);
    expect(ownCatalog.forCulture("en")["identity.x"]).toBeUndefined();
  });
});
