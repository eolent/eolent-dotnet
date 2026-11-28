import { afterEach, describe, expect, it, vi } from "vitest";

// The sign-in of the application: the kit's password session over the application's own login (src/session.ts). The module reads VITE_LOGIN_PATH when it loads, so each test loads it afresh.
const token = (claims: Record<string, unknown>): string => `header.${btoa(JSON.stringify(claims)).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "")}.signature`;

async function load() {
  vi.resetModules();
  window.sessionStorage.clear();
  return await import("./session.ts");
}

function answer(status: number, body: unknown): ReturnType<typeof vi.fn> {
  return vi.fn(() => Promise.resolve(new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } })));
}

afterEach(() => {
  vi.unstubAllEnvs();
  vi.unstubAllGlobals();
});

describe("the sign-in of the application", () => {
  it("posts the credentials to the login and keeps the token and who it is for", async () => {
    const fetched = answer(200, { token: token({ sub: "11111111-1111-4111-8111-111111111111" }), name: "Una" });
    vi.stubGlobal("fetch", fetched);
    const { session } = await load();
    await session.logIn({ email: "una@example.org", password: "pw" });
    const [path, init] = fetched.mock.calls[0] as unknown as [string, RequestInit];
    expect(path).toBe("/api/v1/login");
    expect(init.method).toBe("POST");
    expect(JSON.parse(init.body as string)).toEqual({ email: "una@example.org", password: "pw" });
    expect(session.getUser()).toEqual({ subject: "11111111-1111-4111-8111-111111111111", name: "Una", email: "una@example.org" });
    expect(await session.getToken()).toBeTruthy();
  });

  it("uses the login path of the setting, and the default when the setting is empty (an image built without it has an empty one)", async () => {
    vi.stubEnv("VITE_LOGIN_PATH", "/api/accounts/login");
    const custom = answer(200, { token: token({ sub: "u" }) });
    vi.stubGlobal("fetch", custom);
    await (await load()).session.logIn({ email: "a@b.co", password: "x" });
    expect((custom.mock.calls[0] as unknown as [string])[0]).toBe("/api/accounts/login");

    vi.stubEnv("VITE_LOGIN_PATH", "");
    const empty = answer(200, { token: token({ sub: "u" }) });
    vi.stubGlobal("fetch", empty);
    await (await load()).session.logIn({ email: "a@b.co", password: "x" });
    expect((empty.mock.calls[0] as unknown as [string])[0]).toBe("/api/v1/login");
  });

  it("says what the host said when it refuses, and has no session afterwards", async () => {
    vi.stubGlobal("fetch", answer(401, { title: "Unauthenticated", detail: "The password is not right." }));
    const { session } = await load();
    await expect(session.logIn({ email: "una@example.org", password: "no" })).rejects.toThrow("The password is not right.");
    expect(session.getUser()).toBeUndefined();
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve(new Response("", { status: 400 }))));
    await expect(session.logIn({ email: "una@example.org", password: "no" })).rejects.toThrow("The e-mail address or the password is not right.");
  });

  it("refuses a token that does not say who it is for", async () => {
    vi.stubGlobal("fetch", answer(200, { token: token({ iss: "x" }) }));
    const { session } = await load();
    await expect(session.logIn({ email: "una@example.org", password: "pw" })).rejects.toThrow("no sub claim");
    expect(session.getUser()).toBeUndefined();
  });

  it("refuses an answer that has no token", async () => {
    vi.stubGlobal("fetch", answer(200, { name: "Una" }));
    const { session } = await load();
    await expect(session.logIn({ email: "una@example.org", password: "pw" })).rejects.toThrow("without a token");
    expect(session.getUser()).toBeUndefined();
  });
});
