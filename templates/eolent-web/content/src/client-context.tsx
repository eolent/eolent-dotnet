import { createContext, useContext } from "react";
import type { ReactNode } from "react";
import type { AppClient } from "./client.ts";

const Context = createContext<AppClient | undefined>(undefined);

/** Gives the pages of the application the typed client (the pages are rendered inside the shell, under this provider). */
export function AppClientProvider(props: { readonly client: AppClient; readonly children?: ReactNode }): ReactNode {
  return <Context.Provider value={props.client}>{props.children}</Context.Provider>;
}

/** The typed client of the application's host. Throws outside the provider: a missing provider is a wiring mistake, not "no data". */
export function useAppClient(): AppClient {
  const client = useContext(Context);
  if (client === undefined) {
    throw new Error("useAppClient needs an AppClientProvider above it.");
  }
  return client;
}
