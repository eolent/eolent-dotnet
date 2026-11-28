import type { ComponentType } from "react";
import { auditMessages, auditModule } from "@eolent/audit";
import { createModuleRegistry } from "@eolent/core";
//#if (!AuthOwn)
import { identityMessages, identityModule } from "@eolent/identity";
//#endif
import { createMessageCatalog } from "@eolent/shell/data";
import { tenantsMessages, tenantsModule } from "@eolent/tenants";
import { registerPlatformModule } from "./platform.ts";
//#if (AuthOwn)
import { signInMessages } from "../sign-in-messages.ts";
//#endif
// eolent:imports (`eolent entity add --ui` inserts the import of a module above this line)

/** The routes and the menu of the application's frontend modules (the counterpart of the backend manifests). */
export const registry = createModuleRegistry<ComponentType>();

/** The texts of the modules, by culture; the shell takes the rest from the backend's localization resources. */
export const catalog = createMessageCatalog();

//#if (AuthOwn)
catalog.register("signin", signInMessages);

//#endif
// eolent:register (`eolent entity add --ui` inserts `registry.register(...)` and `catalog.register(...)` above this line)

//#if (AuthOwn)
// The screens of the platform modules that this host has (it has no identity module, so no users and roles): the audit log and, for a host operator, the tenants. Each appears only for a person who holds its permission.
// They are registered after your own modules, and one is skipped with a warning when a route of yours has the same path or id; delete a line to leave a module out.
//#else
// The screens of the platform modules that every application has: users and roles, the audit log, and, for a host operator, the tenants. Each appears only for a person who holds its permission. They are registered after your
// own modules, and one is skipped with a warning when a route of yours has the same path or id (a screen of yours at /users wins); delete a line to leave a module out.
//#endif
//#if (!AuthOwn)
registerPlatformModule(registry, catalog, identityModule(), "identity", identityMessages);
//#endif
registerPlatformModule(registry, catalog, auditModule(), "audit", auditMessages);
registerPlatformModule(registry, catalog, tenantsModule(), "tenants", tenantsMessages);
