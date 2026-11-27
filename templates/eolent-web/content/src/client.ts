import { createClient, createClientFor } from "@eolent/api-client";
import type { Client, ClientOf, ClientOptions } from "@eolent/api-client";
import type { FilterableProperties } from "./generated/filterable.ts";
import type { paths } from "./generated/schema.d.ts";

/** The client of this application's host: typed from openapi/v1.json (`eolent web sync` refreshes it and `npm run api:generate` regenerates the types). */
export type AppClient = ClientOf<paths, FilterableProperties>;

export function createAppClient(options: ClientOptions): AppClient {
  return createClientFor<paths, FilterableProperties>(options);
}

/**
 * The client of the platform screens (`@eolent/identity`, `@eolent/tenants`, `@eolent/audit`): typed by the kit's own description of the platform operations (users, roles, permissions, tenants, the audit log), which every host
 * has and which are the same in every one. It takes the same options as the application's client; the checks that generate this application compare the two descriptions of those operations, so a drift is found there.
 */
export function createPlatformClient(options: ClientOptions): Client {
  return createClient(options);
}
