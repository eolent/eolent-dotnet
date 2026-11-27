// The browser proof of the web project of a generated application (docs/plans/entity-add-ui.md, GL1d): real sign-ins at the reference identity provider (ZITADEL), a ticket created through the generated screens,
// and a user who may only read. build/web-browser/run.sh starts everything and passes the users in the environment.
import { expect, test } from "@playwright/test";
import type { Page } from "@playwright/test";

const env = (name: string): string => {
  const value = process.env[name];
  if (value === undefined || value === "") {
    throw new Error(`The environment variable ${name} is not set: run these tests with build/web-browser/run.sh.`);
  }
  return value;
};

/**
 * One page of the identity provider's login: fill the field and continue. The provider's pages are server-rendered and then hydrated, and a field that is filled before the hydration is emptied again, which leaves
 * "Continue" disabled; so the field is filled again until the page keeps the value and accepts it.
 */
async function loginStep(page: Page, field: string, value: string): Promise<void> {
  const input = page.locator(`input[name="${field}"]`);
  const next = page.getByRole("button", { name: /continue/i });
  await expect(async () => {
    await input.fill(value);
    await expect(next).toBeEnabled({ timeout: 1_000 });
  }).toPass({ timeout: 20_000 });
  await next.click();
}

/** The sign-in as a person does it: the button of the application, then the login pages of the identity provider (login name, password). */
async function signIn(page: Page, email: string, password: string): Promise<void> {
  await page.goto("/");
  await page.getByRole("button", { name: /sign in/i }).click();
  await loginStep(page, "loginName", email);
  await loginStep(page, "password", password);
}

/** Signs out: the button is in the person's menu (kit 0.1 shows it in the header, later kits behind the "Account menu" button), so the menu is opened when the button is not there. */
async function signOut(page: Page): Promise<void> {
  const signOutButton = page.getByRole("button", { name: "Sign out" });
  const menu = page.getByRole("button", { name: /^Account menu/ });
  // A kit has one of the two (the button in the header, or the menu that holds it), never both, so once either is there the menu tells which kit this is.
  await expect(signOutButton.or(menu)).toBeVisible();
  if (await menu.isVisible()) {
    await menu.click();
  }
  await expect(signOutButton).toBeVisible();
  await signOutButton.click();
}

// Serial on purpose: the reader test reads the ticket that the administrator test creates, so when the administrator test fails the reader test is reported as skipped, not as a reader-side fault.
test.describe.configure({ mode: "serial" });

test("a wrong password does not sign in", async ({ page }) => {
  await page.goto("/");
  await page.getByRole("button", { name: /sign in/i }).click();
  await loginStep(page, "loginName", env("ADMIN_EMAIL"));
  await loginStep(page, "password", "not-the-password");
  // Let the provider answer the wrong password before judging the page: a regression that let it through would redirect to the application's callback, which the settled page would show.
  await page.waitForLoadState("networkidle");
  // The person stays at the provider's password step (no code goes back to the application); the text of its error is its own wording, so it is not matched.
  await expect(page.locator('input[name="password"]')).toBeVisible();
  expect(new URL(page.url()).origin).toBe(new URL(env("IDP_URL")).origin);
});

test("the administrator creates a ticket and finds it again", async ({ page }) => {
  await signIn(page, env("ADMIN_EMAIL"), env("ADMIN_PASSWORD"));
  await expect(page.getByRole("link", { name: "Tickets" }).first()).toBeVisible();
  await page.getByRole("link", { name: "Tickets" }).first().click();
  await expect(page).toHaveURL(/\/tickets$/);
  await page.getByRole("button", { name: "New ticket" }).first().click();
  // The rules of the form are checked in the browser first: an empty required field sends nothing, says so under the field, and takes the focus.
  let creates = 0;
  page.on("request", (request) => {
    if (request.method() === "POST" && new URL(request.url()).pathname === "/api/v1/tickets") {
      creates += 1;
    }
  });
  const dialog = page.getByRole("dialog");
  await dialog.getByRole("button", { name: "Create", exact: true }).click();
  await expect(dialog.getByText("This field is required.")).toBeVisible();
  await expect(page.getByLabel("Name")).toBeFocused();
  // A request the click started may still be on its way: a negative assertion needs a bounded wait, so give it time to be sent before the count is read.
  await page.waitForTimeout(1000);
  expect(creates).toBe(0);
  await page.getByLabel("Name").fill("First ticket");
  await expect(dialog.getByText("This field is required.")).toHaveCount(0);
  await dialog.getByRole("button", { name: "Create", exact: true }).click();
  // The new ticket is open in its detail, and its address is linkable.
  await expect(page.getByRole("heading", { name: "First ticket" })).toBeVisible();
  await expect(page).toHaveURL(/\/tickets\/[0-9a-f-]{36}$/);
  await expect(page.getByRole("cell", { name: "First ticket" })).toBeVisible();
  // A reload keeps the session and the record: the address opens the same ticket.
  await page.reload();
  await expect(page.getByRole("heading", { name: "First ticket" })).toBeVisible();
  expect(creates).toBe(1);
});

test("the header names the tenant and the person's menu says who is signed in", async ({ page }) => {
  await signIn(page, env("ADMIN_EMAIL"), env("ADMIN_PASSWORD"));
  await expect(page.getByRole("link", { name: "Tickets" }).first()).toBeVisible();
  // The tenant's name comes from GET /api/v1/me/access (tenantName).
  await expect(page.getByRole("banner")).toContainText("Acme");
  const menu = page.getByRole("button", { name: /^Account menu/ });
  await menu.click();
  const panel = page.getByRole("group", { name: /^Account menu/ });
  await expect(panel).toContainText(env("ADMIN_EMAIL"));
  await expect(panel).toContainText("Tenant: Acme");
  await page.keyboard.press("Escape");
  await expect(panel).toHaveCount(0);
  await expect(menu).toBeFocused();
});

test("the user with the read permission sees the ticket and cannot create or change", async ({ page }) => {
  await signIn(page, env("READER_EMAIL"), env("READER_PASSWORD"));
  await page.getByRole("link", { name: "Tickets" }).first().click();
  await expect(page.getByRole("cell", { name: "First ticket" })).toBeVisible();
  await expect(page.getByRole("button", { name: "New ticket" })).toHaveCount(0);
  await page.getByRole("link", { name: "First ticket" }).click();
  await expect(page.getByRole("heading", { name: "First ticket" })).toBeVisible();
  await expect(page.getByLabel("Name")).toBeDisabled();
  await expect(page.getByRole("button", { name: "Save" })).toHaveCount(0);
});

test("signing out returns to the application's sign-in page", async ({ page }) => {
  await signIn(page, env("ADMIN_EMAIL"), env("ADMIN_PASSWORD"));
  await expect(page.getByRole("link", { name: "Tickets" }).first()).toBeVisible();
  await signOut(page);
  await expect(page.getByRole("button", { name: /sign in/i })).toBeVisible();
  expect(new URL(page.url()).origin).toBe(new URL(env("WEB_URL")).origin);
  // The session is gone: a reload stays at the sign-in page.
  await page.reload();
  await expect(page.getByRole("button", { name: /sign in/i })).toBeVisible();
});

test("a token that the host refuses ends the session with a notice, and the sign-in returns to the page", async ({ page }) => {
  await signIn(page, env("ADMIN_EMAIL"), env("ADMIN_PASSWORD"));
  await expect(page.getByRole("link", { name: "Tickets" }).first()).toBeVisible();
  const refused = { type: "urn:eolent:error:Eolent.Unauthenticated", title: "Authentication is required", status: 401, code: "Eolent.Unauthenticated", traceId: "browser-test" };
  await page.route("**/api/v1/tickets*", (route) => route.fulfill({ status: 401, contentType: "application/problem+json", body: JSON.stringify(refused) }));
  await page.getByRole("link", { name: "Tickets" }).first().click();
  await expect(page.getByText("Your session has ended")).toBeVisible();
  await page.unroute("**/api/v1/tickets*");
  // The sign-in comes back to the page the person was on (the provider still has its own session, so this may need no password).
  await page.getByRole("button", { name: /sign in/i }).click();
  // Wait for an observable state: the provider's login field (it may ask again) or the signed-in shell's Tickets link, which the sign-in page does not have.
  const loginName = page.locator('input[name="loginName"]');
  const password = page.locator('input[name="password"]');
  await expect(loginName.or(password).or(page.getByRole("link", { name: "Tickets" }).first())).toBeVisible({ timeout: 30_000 });
  if (await loginName.isVisible()) {
    await loginStep(page, "loginName", env("ADMIN_EMAIL"));
    // The next page settles before it is looked at: the password page, or the application when the provider needs no password.
    await expect(password.or(page.getByRole("link", { name: "Tickets" }).first())).toBeVisible({ timeout: 30_000 });
  }
  if (await password.isVisible()) {
    await loginStep(page, "password", env("ADMIN_PASSWORD"));
  }
  await expect(page.getByRole("link", { name: "Tickets" }).first()).toBeVisible({ timeout: 30_000 });
  await expect(page).toHaveURL(/\/tickets$/);
});
