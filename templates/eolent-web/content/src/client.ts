import { createClientFor } from "@eolent/api-client";
import type { ClientOf, ClientOptions } from "@eolent/api-client";
import type { FilterableProperties } from "./generated/filterable.ts";
import type { paths } from "./generated/schema.d.ts";

/** The client of this application's host: typed from openapi/v1.json (`eolent web sync` refreshes it and `npm run api:generate` regenerates the types). */
export type AppClient = ClientOf<paths, FilterableProperties>;

export function createAppClient(options: ClientOptions): AppClient {
  return createClientFor<paths, FilterableProperties>(options);
}
