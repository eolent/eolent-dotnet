import type { ComponentType } from "react";
import { createModuleRegistry } from "@eolent/core";
import { createMessageCatalog } from "@eolent/shell/data";
// eolent:imports (`eolent entity add --ui` inserts the import of a module above this line)

/** The routes and the menu of the application's frontend modules (the counterpart of the backend manifests). */
export const registry = createModuleRegistry<ComponentType>();

/** The texts of the modules, by culture; the shell takes the rest from the backend's localization resources. */
export const catalog = createMessageCatalog();

// eolent:register (`eolent entity add --ui` inserts `registry.register(...)` and `catalog.register(...)` above this line)
