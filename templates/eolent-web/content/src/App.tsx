import { useCallback, useEffect, useMemo, useRef, useState, useSyncExternalStore } from "react";
import type { ReactNode } from "react";
import { ApiError } from "@eolent/api-client";
import type { Client, ClientOptions, Problem } from "@eolent/api-client";
import { AuditClientProvider } from "@eolent/audit";
import { loadAccess } from "@eolent/core";
import type { Access } from "@eolent/core";
//#if (!AuthOwn)
import { createOidcSession } from "@eolent/core/oidc";
//#endif
import { AccessProvider, AuthProvider } from "@eolent/core/react";
import {
  I18nProvider,
  ProblemAlert,
  Shell,
  createTranslator,
  loadTranslator,
  shellMessages,
  shellMessagesCs,
  useT,
} from "@eolent/shell";
import type { NavigateOptions, Translator } from "@eolent/shell";
//#if (AuthOwn)
import { Alert, AlertDescription, AlertTitle, Button, Card, CardContent, CardHeader, CardTitle, FormField, Input, Spinner, applyTheme } from "@eolent/ui";
//#else
import { Alert, AlertDescription, AlertTitle, Button, Card, CardContent, CardHeader, CardTitle, Spinner, applyTheme } from "@eolent/ui";
//#endif
import { createAppClient, createPlatformClient } from "./client.ts";
import type { AppClient } from "./client.ts";
//#if (!AuthOwn)
import { IdentityClientProvider } from "@eolent/identity";
//#endif
import { TenantsClientProvider } from "@eolent/tenants";
import { AppClientProvider } from "./client-context.tsx";
import { catalog, registry } from "./modules/index.ts";
//#if (AuthOwn)
import { session } from "./session.ts";
//#endif

const title = "AppPrefix";

//#if (!AuthOwn)
// Authorization code with PKCE at your identity provider. The tokens live in sessionStorage: any script that runs in the page can read them, so keep injected script out (a Content-Security-Policy is the usual defence).
const session = createOidcSession({
  authority: import.meta.env.VITE_AUTHORITY,
  clientId: import.meta.env.VITE_CLIENT_ID,
  redirectUri: `${window.location.origin}/callback`,
  postLogoutRedirectUri: window.location.origin,
  scope: import.meta.env.VITE_SCOPE,
});
//#endif

// The ended-session notice and the handling of a refused token need these two members of the kit's session; an older @eolent/core has neither, and the application must not run without them silently.
function required<T>(member: T | undefined, name: string): T {
  if (member === undefined) {
    throw new Error(`The @eolent/core in use is too old for this application (no ${name}): update the @eolent packages.`);
  }
  return member;
}
const hasEnded = required(session.hasEnded, "session.hasEnded");
const invalidate = required(session.invalidate, "session.invalidate");

//#if (!AuthOwn)
// The sign-in is completed once per page load: React's StrictMode runs an effect twice in development, and a second exchange of the same code would fail after the first one succeeded.
let callback: Promise<string | undefined> | undefined;
const completeOnce = (): Promise<string | undefined> => (callback ??= session.completeSignIn(window.location.href));
//#endif

/** The path and the query string of the address, and a move that may replace the history entry. */
function usePath(): [string, string, (path: string, options?: NavigateOptions) => void] {
  const [path, setPath] = useState(window.location.pathname);
  const [search, setSearch] = useState(window.location.search);
  useEffect(() => {
    const onPop = (): void => {
      setPath(window.location.pathname);
      setSearch(window.location.search);
    };
    window.addEventListener("popstate", onPop);
    return () => {
      window.removeEventListener("popstate", onPop);
    };
  }, []);
  const navigate = useCallback((next: string, options?: NavigateOptions) => {
    if (options?.replace === true) {
      window.history.replaceState(null, "", next);
    } else {
      window.history.pushState(null, "", next);
    }
    setPath(window.location.pathname);
    setSearch(window.location.search);
  }, []);
  return [path, search, navigate];
}

function problemOf(error: unknown): Problem {
  return error instanceof ApiError
    ? error.problem
    : { type: "urn:eolent:error:Eolent.Unexpected", title: "", status: 0, code: "Eolent.Unexpected", traceId: "" };
}

//#if (AuthOwn)
// onSignedIn: the form signed the person in, so the application loads what they may do (the session only changes its user, which the access effect does not wait for while the form is shown).
function SignIn(props: { readonly problem: Problem | undefined; readonly ended: boolean; readonly onSignedIn: () => void }): ReactNode {
  const t = useT();
  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [message, setMessage] = useState<string | undefined>(undefined);
  const [pending, setPending] = useState(false);
  return (
    <div className="mx-auto flex max-w-xl flex-col gap-4 p-8">
      <Card>
        <CardHeader>
          <CardTitle as="h1">{title}</CardTitle>
        </CardHeader>
        <CardContent className="flex flex-col gap-4">
          {props.ended ? (
            <Alert>
              <AlertTitle>{t("shell.session.ended.title")}</AlertTitle>
              <AlertDescription>{t("shell.session.ended.detail")}</AlertDescription>
            </Alert>
          ) : null}
          <form
            noValidate
            className="flex flex-col gap-4"
            onSubmit={(event) => {
              event.preventDefault();
              setPending(true);
              setMessage(undefined);
              session.logIn({ email, password }).then(
                () => {
                  setPending(false);
                  props.onSignedIn();
                },
                (error: unknown) => {
                  setMessage(error instanceof Error ? error.message : "The sign-in failed.");
                  setPending(false);
                },
              );
            }}
          >
            <FormField htmlFor="signin-email" label={t("signin.email")}>
              <Input
                id="signin-email"
                type="email"
                autoComplete="username"
                value={email}
                disabled={pending}
                onChange={(event) => {
                  setEmail(event.target.value);
                }}
              />
            </FormField>
            <FormField htmlFor="signin-password" label={t("signin.password")} error={message}>
              <Input
                id="signin-password"
                type="password"
                autoComplete="current-password"
                value={password}
                disabled={pending}
                aria-invalid={message === undefined ? undefined : true}
                onChange={(event) => {
                  setPassword(event.target.value);
                }}
              />
            </FormField>
            <Button type="submit" disabled={pending}>
              {t("shell.session.signIn")}
            </Button>
          </form>
          {props.problem === undefined ? null : <ProblemAlert problem={props.problem} />}
        </CardContent>
      </Card>
    </div>
  );
}
//#else
function SignIn(props: { readonly problem: Problem | undefined; readonly ended: boolean }): ReactNode {
  const t = useT();
  return (
    <div className="mx-auto flex max-w-xl flex-col gap-4 p-8">
      <Card>
        <CardHeader>
          <CardTitle as="h1">{title}</CardTitle>
        </CardHeader>
        <CardContent className="flex flex-col gap-4">
          {props.ended ? (
            <Alert>
              <AlertTitle>{t("shell.session.ended.title")}</AlertTitle>
              <AlertDescription>{t("shell.session.ended.detail")}</AlertDescription>
            </Alert>
          ) : null}
          {/* The sign-in returns to this address: the page the person was on when the session ended. */}
          <Button
            onClick={() => {
              void session.signIn(window.location.pathname + window.location.search);
            }}
          >
            {t("shell.session.signIn")}
          </Button>
          {props.problem === undefined ? null : <ProblemAlert problem={props.problem} />}
        </CardContent>
      </Card>
    </div>
  );
}
//#endif

type Phase =
  | { readonly kind: "starting" }
  | { readonly kind: "signedOut"; readonly problem?: Problem | undefined; readonly ended?: boolean }
  | { readonly kind: "loading" }
  | { readonly kind: "ready"; readonly access: Access; readonly client: AppClient; readonly platform: Client };

export function App(): ReactNode {
  const user = useSyncExternalStore(session.subscribe, session.getUser);
  const [phase, setPhase] = useState<Phase>({ kind: "starting" });
  const [path, search, navigate] = usePath();
  const culture = useMemo(() => (window.navigator.languages.some((l) => l.startsWith("cs")) ? "cs" : "en"), []);
  const [translator, setTranslator] = useState<Translator | undefined>();
  // Whether the person is in the application: the host's 401 on the first call is an error to show, a later one ends the session.
  const ready = useRef(false);
  ready.current = phase.kind === "ready";

  useEffect(() => {
    applyTheme(document.documentElement, "system", window.matchMedia("(prefers-color-scheme: dark)").matches);
  }, []);

  // The texts: the backend's localization resources, over the texts of the modules.
  const fallback = useMemo(
    () => ({ ...shellMessages, ...(culture === "cs" ? shellMessagesCs : {}), ...catalog.forCulture(culture) }),
    [culture],
  );
  useEffect(() => {
    let current = true;
    loadTranslator(async (c) => (await fetch(`/api/v1/localization/resources/${c}`)).json(), culture, fallback).then(
      (loaded) => {
        if (current) {
          setTranslator(loaded);
        }
      },
      () => {
        if (current) {
          setTranslator(createTranslator({ culture, messages: {}, fallback }));
        }
      },
    );
    return () => {
      current = false;
    };
  }, [culture, fallback]);

  //#if (AuthOwn)
  // Read the stored session (a reload keeps it in sessionStorage), then ask the host what the person may do.
  useEffect(() => {
    let current = true;
    const start = async (): Promise<void> => {
      try {
        await session.getToken();
      } catch {
        // No usable stored session (the kit's session does not reject, but a session of your own may): the sign-in form is shown.
      }
      if (current) {
        setPhase({ kind: "loading" });
      }
    };
    void start();
    return () => {
      current = false;
    };
  }, []);
  //#else
  // Back from the provider: finish the sign-in and return to where the user was; otherwise read the stored user.
  useEffect(() => {
    let current = true;
    const start = async (): Promise<void> => {
      if (window.location.pathname === "/callback") {
        try {
          const returnTo = await completeOnce();
          navigate(returnTo ?? "/", { replace: true });
        } catch (error) {
          navigate("/", { replace: true });
          if (current) {
            setPhase({ kind: "signedOut", problem: problemOf(error) });
          }
          return;
        }
      } else {
        await session.getToken();
      }
      if (current) {
        setPhase({ kind: "loading" });
      }
    };
    void start();
    return () => {
      current = false;
    };
  }, [navigate]);
  //#endif

  // Signed in: the host says what the person may do (GET /api/v1/me/access).
  useEffect(() => {
    if (phase.kind !== "loading" && phase.kind !== "ready") {
      return;
    }
    if (user === undefined) {
      // A session lost without a sign-out (expired, not renewed, refused by the host) says so; a sign-out by the person does not.
      setPhase({ kind: "signedOut", ended: hasEnded() });
      return;
    }
    if (phase.kind === "ready") {
      return;
    }
    let current = true;
    const options: ClientOptions = {
      baseUrl: "",
      getToken: session.getToken,
      getLanguage: () => culture,
      // The host refused the token (revoked, or the session is over): drop it so that the person sees "Your session has ended" and not an error on every page. Not while the access is loaded: that 401 is shown as it is.
      onUnauthorized: ({ sentToken }) => {
        if (sentToken && ready.current) {
          void invalidate();
        }
      },
    };
    const client = createAppClient(options);
    // The screens of the platform modules (users, roles, tenants, the audit log) have a client of their own with the same options.
    const platform = createPlatformClient(options);
    //#if (AuthOwn)
    // The host has no identity module, so the application's own module serves the access endpoint (app.MapEolentAccess("<module>")); the kit's description of it types the call whatever the host's description says.
    loadAccess(() => platform.get("/api/v1/me/access", {})).then(
    //#else
    loadAccess(() => client.get("/api/v1/me/access", {})).then(
    //#endif
      (access) => {
        if (current) {
          setPhase({ kind: "ready", access, client, platform });
        }
      },
      (error: unknown) => {
        if (current) {
          setPhase({ kind: "signedOut", problem: problemOf(error) });
        }
      },
    );
    return () => {
      current = false;
    };
  }, [phase, user, culture]);

  // The first page the person may open, when the address is the root.
  useEffect(() => {
    if (phase.kind === "ready" && (path === "/" || path === "")) {
      const first = registry.menu(phase.access)[0];
      const route = registry.routes(phase.access).find((r) => r.id === first?.route);
      if (route !== undefined) {
        navigate(route.path, { replace: true });
      }
    }
  }, [phase, path, navigate]);

  if (translator === undefined || phase.kind === "starting" || phase.kind === "loading") {
    return (
      <div className="p-8">
        <Spinner label="Loading…" />
      </div>
    );
  }
  return (
    <I18nProvider translator={translator}>
      {phase.kind === "signedOut" ? (
        //#if (AuthOwn)
        <SignIn
          problem={phase.problem}
          ended={phase.ended === true}
          onSignedIn={() => {
            setPhase({ kind: "loading" });
          }}
        />
        //#else
        <SignIn problem={phase.problem} ended={phase.ended === true} />
        //#endif
      ) : (
        <AuthProvider session={session}>
          <AccessProvider access={phase.access}>
            <AppClientProvider client={phase.client}>
              //#if (!AuthOwn)
              <IdentityClientProvider client={phase.platform}>
              //#endif
                <TenantsClientProvider client={phase.platform}>
                  <AuditClientProvider client={phase.platform}>
              <Shell
                registry={registry}
                access={phase.access}
                path={path}
                search={search}
                onNavigate={navigate}
                title={title}
                user={user}
                onSignOut={() => {
                  void session.signOut();
                }}
              />
                  </AuditClientProvider>
                </TenantsClientProvider>
              //#if (!AuthOwn)
              </IdentityClientProvider>
              //#endif
            </AppClientProvider>
          </AccessProvider>
        </AuthProvider>
      )}
    </I18nProvider>
  );
}
