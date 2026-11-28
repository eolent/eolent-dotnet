import type { ComponentType } from "react";
import { createAccess, createModuleRegistry } from "@eolent/core";
//#if (AuthOwn)
import { auditModule } from "@eolent/audit";
//#else
import { identityModule } from "@eolent/identity";
//#endif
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
    //#if (AuthOwn)
    expect(registry.routes(access([])).filter((route) => /^(audit|tenants)\./.test(route.id))).toEqual([]);
    //#else
    expect(registry.routes(access([])).filter((route) => /^(identity|audit|tenants)\./.test(route.id))).toEqual([]);
    //#endif
  });

  //#if (AuthOwn)
  it("give a person who may read the audit log the audit log, and a host operator the tenants (this host has no identity module, so no users and roles)", () => {
    const auditor = access(["Audit.AuditLogs.Read"]);
    expect(registry.routes(auditor).map((route) => route.path)).toEqual(expect.arrayContaining(["/audit-logs"]));
    expect(registry.routes(auditor).map((route) => route.path)).not.toContain("/tenants");
    expect(registry.routes(access(["Identity.Users.Read"])).map((route) => route.path)).not.toContain("/users");
    const operator = access(["Tenants.Tenants.Read"]);
    expect(registry.routes(operator).map((route) => route.path)).toContain("/tenants");
    // Every menu group of the platform screens has a heading in the shell's texts.
    expect(registry.menu(access(["Audit.AuditLogs.Read", "Tenants.Tenants.Read"])).map((item) => item.group)).toEqual(
      expect.arrayContaining(["administration", "host"]),
    );
  });

  it("have their texts in the catalog, in both languages, and the sign-in form's too", () => {
    for (const culture of ["en", "cs"]) {
      const texts = catalog.forCulture(culture);
      expect(texts["signin.email"]).toBeTruthy();
      expect(texts["signin.password"]).toBeTruthy();
      expect(texts["tenants.title"]).toBeTruthy();
      expect(texts["audit.title"]).toBeTruthy();
    }
  });
  //#else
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
  //#endif

  it("give way to a screen of the application with the same path: the module is skipped with one warning and nothing of it is left", () => {
    const own = createModuleRegistry<ComponentType>();
    const ownCatalog = createMessageCatalog();
    const Own: ComponentType = () => null;
    //#if (AuthOwn)
    own.register({ name: "Mine", routes: [{ id: "mine.audit", path: "/audit-logs", component: Own }] });
    const warnings: string[] = [];
    const registered = registerPlatformModule(own, ownCatalog, auditModule(), "audit", { en: { "audit.x": "x" } }, (message) => {
      warnings.push(message);
    });
    expect(registered).toBe(false);
    expect(warnings).toHaveLength(1);
    expect(warnings[0]).toContain("Audit");
    expect(own.routes().map((route) => route.id)).toEqual(["mine.audit"]);
    expect(own.modules()).toEqual(["Mine"]);
    expect(ownCatalog.forCulture("en")["audit.x"]).toBeUndefined();
    //#else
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
    //#endif
  });
});
