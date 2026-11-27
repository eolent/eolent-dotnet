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
  await page.getByLabel("Name").fill("First ticket");
  await page.getByRole("dialog").getByRole("button", { name: "Create", exact: true }).click();
  // The new ticket is open in its detail, and its address is linkable.
  await expect(page.getByRole("heading", { name: "First ticket" })).toBeVisible();
  await expect(page).toHaveURL(/\/tickets\/[0-9a-f-]{36}$/);
  await expect(page.getByRole("cell", { name: "First ticket" })).toBeVisible();
  // A reload keeps the session and the record: the address opens the same ticket.
  await page.reload();
  await expect(page.getByRole("heading", { name: "First ticket" })).toBeVisible();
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
