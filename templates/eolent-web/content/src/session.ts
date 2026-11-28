import { createPasswordSession } from "@eolent/core/password";
import type { PasswordSession } from "@eolent/core/password";

/** What a person types into the sign-in form. */
export interface Credentials {
  readonly email: string;
  readonly password: string;
}

/**
 * Where the application's own login is: `POST` with `{ "email", "password" }`, answering `{ "token": "<the host's token>", "name"?: "..", "email"?: ".." }` (the person's id is the token's `sub`), or problem details on a failure.
 * The host of this application issues its own tokens and has no login of its own: write the use case that checks a password and calls `IOwnTokenIssuer.Issue(accountId, tenantId)`, and map it at this path (or set VITE_LOGIN_PATH).
 */
// An empty value falls back too: the image build bakes an unset VITE_LOGIN_PATH in as an empty string.
export const loginPath: string = import.meta.env.VITE_LOGIN_PATH || "/api/v1/login";

/** The `sub` claim of a token, the id of the person: what the shell shows as who is signed in when the login does not say. */
function subjectOf(token: string): string {
  try {
    const payload = token.split(".")[1] ?? "";
    const claims = JSON.parse(atob(payload.replace(/-/g, "+").replace(/_/g, "/"))) as { sub?: unknown };
    return typeof claims.sub === "string" ? claims.sub : "";
  } catch {
    return "";
  }
}

/** The message of a refused login: the title or detail of the problem details the host answered, else a plain sentence. */
function messageOf(status: number, body: unknown): string {
  const problem = body as { detail?: unknown; title?: unknown } | undefined;
  for (const text of [problem?.detail, problem?.title]) {
    if (typeof text === "string" && text !== "") {
      return text;
    }
  }
  return status === 401 || status === 400 ? "The e-mail address or the password is not right." : `The sign-in failed (${String(status)}).`;
}

/**
 * The sign-in: the kit's password session over this application's login (`loginPath`). The token lives in sessionStorage, where any script that runs in the page can read it, and there is no renewal: when it expires or the host
 * refuses it the person signs in again. Put `exp` in the token (the host's `IOwnTokenIssuer` does) so that the session ends at its expiry.
 */
export const session: PasswordSession<Credentials> = createPasswordSession<Credentials>({
  login: async (credentials) => {
    const response = await fetch(loginPath, {
      method: "POST",
      headers: { "content-type": "application/json", accept: "application/json, application/problem+json" },
      body: JSON.stringify(credentials),
    });
    const body: unknown = await response.json().catch(() => undefined);
    if (!response.ok) {
      throw new Error(messageOf(response.status, body));
    }
    const answer = body as { token?: unknown; name?: unknown; email?: unknown } | undefined;
    if (typeof answer?.token !== "string" || answer.token === "") {
      throw new Error("The host answered the sign-in without a token.");
    }
    const subject = subjectOf(answer.token);
    return {
      token: answer.token,
      user: {
        subject,
        ...(typeof answer.name === "string" ? { name: answer.name } : {}),
        email: typeof answer.email === "string" ? answer.email : credentials.email,
      },
    };
  },
});
