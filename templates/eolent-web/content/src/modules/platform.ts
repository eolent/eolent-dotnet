import type { ComponentType } from "react";
import { RegistryError } from "@eolent/core";
import type { ModuleRegistry, ModuleRegistration } from "@eolent/core";
import type { MessageCatalog } from "@eolent/shell/data";

/**
 * Registers the screens of a platform module of the kit (users and roles, tenants, the audit log) unless something of the application already has one of its routes or ids: then the whole module is skipped with one warning
 * and the application's own screen stays. The registry refuses a clash as a whole (nothing of the module is stored), so a skipped module leaves no half of itself behind. Register the platform modules after your own.
 * Returns whether the module was registered.
 */
export function registerPlatformModule(
  registry: ModuleRegistry<ComponentType>,
  catalog: MessageCatalog,
  registration: ModuleRegistration<ComponentType>,
  prefix: string,
  messages: Readonly<Record<string, Readonly<Record<string, string>>>>,
  warn: (message: string) => void = (message) => {
    console.warn(message);
  },
): boolean {
  try {
    registry.register(registration);
  } catch (error) {
    if (error instanceof RegistryError) {
      warn(`The ${registration.name} screens of the Eolent kit are not registered: ${error.message} Your own screen is used.`);
      return false;
    }
    throw error;
  }
  catalog.register(prefix, messages);
  return true;
}
