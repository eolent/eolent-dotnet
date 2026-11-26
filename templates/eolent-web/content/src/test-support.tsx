// Helpers of the tests of the generated pages (`eolent entity add --ui`): a fake client that answers from a table and records the calls, and the providers a page needs.
import { createAccess } from "@eolent/core";
import { AccessProvider } from "@eolent/core/react";
import { I18nProvider, createTranslator, shellMessages } from "@eolent/shell";
import type { ReactNode } from "react";
import { beforeAll } from "vitest";
import type { AppClient } from "./client.ts";
import { AppClientProvider } from "./client-context.tsx";

export interface Call {
  readonly method: string;
  readonly path: string;
  readonly options: Record<string, unknown> | undefined;
}

/** A client that answers `METHOD path` from the table (a function of the options, or an error to throw) and records every call. */
export function fakeClient(answers: Record<string, (options: Record<string, unknown> | undefined) => unknown>): {
  readonly client: AppClient;
  readonly calls: Call[];
} {
  const calls: Call[] = [];
  const on =
    (method: string) =>
    (path: string, options?: Record<string, unknown>): Promise<unknown> => {
      calls.push({ method, path, options });
      const answer = answers[`${method} ${path}`];
      if (answer === undefined) {
        return Promise.reject(new Error(`unexpected ${method} ${path}`));
      }
      try {
        return Promise.resolve(answer(options));
      } catch (error) {
        return Promise.reject(error instanceof Error ? error : new Error("failed"));
      }
    };
  return {
    client: { get: on("GET"), post: on("POST"), put: on("PUT"), patch: on("PATCH"), delete: on("DELETE") } as unknown as AppClient,
    calls,
  };
}

/** jsdom has no showModal and close: the stubs set the `open` attribute like a browser and fire the close event. Call it once in a test file. */
export function stubDialogs(): void {
  beforeAll(() => {
    const proto = HTMLDialogElement.prototype as unknown as { showModal: () => void; close: () => void };
    proto.showModal = function (this: HTMLDialogElement) {
      this.setAttribute("open", "");
    };
    proto.close = function (this: HTMLDialogElement) {
      this.removeAttribute("open");
      this.dispatchEvent(new Event("close"));
    };
  });
}

/** The providers of a page: the texts of the module (English), the permissions of the caller, and the client. */
export function Providers(props: {
  readonly client: AppClient;
  readonly permissions: readonly string[];
  readonly messages: Readonly<Record<string, string>>;
  readonly children: ReactNode;
}): ReactNode {
  const translator = createTranslator({ culture: "en", messages: props.messages, fallback: shellMessages });
  return (
    <I18nProvider translator={translator}>
      <AccessProvider
        access={createAccess({ tenantId: "00000000-0000-0000-0000-000000000000", permissions: [...props.permissions], features: {} })}
      >
        <AppClientProvider client={props.client}>{props.children}</AppClientProvider>
      </AccessProvider>
    </I18nProvider>
  );
}
