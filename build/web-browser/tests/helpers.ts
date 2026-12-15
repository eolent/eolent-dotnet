// What the browser proofs share: the environment run.sh passes, and the sign-in and sign-out as a person does them at the reference identity provider.
import { expect } from "@playwright/test";
import type { Page } from "@playwright/test";

export const env = (name: string): string => {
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
export async function loginStep(page: Page, field: string, value: string): Promise<void> {
  const input = page.locator(`input[name="${field}"]`);
  const next = page.getByRole("button", { name: /continue/i });
  await expect(async () => {
    await input.fill(value);
    await expect(next).toBeEnabled({ timeout: 1_000 });
  }).toPass({ timeout: 20_000 });
  await next.click();
}

/** The sign-in as a person does it: the button of the application, then the login pages of the identity provider (login name, password). */
export async function signIn(page: Page, email: string, password: string): Promise<void> {
  await page.goto("/");
  await page.getByRole("button", { name: /sign in/i }).click();
  await loginStep(page, "loginName", email);
  await loginStep(page, "password", password);
}

/** Signs out: the button is in the person's menu (kit 0.1 shows it in the header, later kits behind the "Account menu" button), so the menu is opened when the button is not there. */
export async function signOut(page: Page): Promise<void> {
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

/** The open record names the record it refers to: by the value of its picker (an earlier kit, where the detail is a form) or by a link to that record (a later kit, where the detail is text until Edit). */
export async function expectReference(page: Page, record: string, field: string, name: string): Promise<void> {
  const open = page.getByRole("region", { name: record, exact: true });
  const picker = open.getByRole("combobox", { name: field, exact: true });
  const link = open.getByRole("link", { name, exact: true });
  await expect(picker.or(link)).toBeVisible();
  if (await picker.isVisible()) {
    await expect(picker).toHaveValue(name);
  }
}
