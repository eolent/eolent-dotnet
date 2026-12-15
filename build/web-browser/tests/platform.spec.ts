// The browser proof of the platform screens that every generated web project has (docs/plans/platform-screens.md of eolent-react, P6): the administrator of a tenant invites a user, creates a role, ticks its permissions, gives the
// user the role and finds the audit entries of all that, and a person who holds none of those permissions sees none of the screens and is told so at their addresses. build/web-browser/run.sh starts everything.
import { expect, test } from "@playwright/test";
import type { Page } from "@playwright/test";
import { env, signIn } from "./helpers";

/** Brings a part of the open record on screen: a tab in the earlier kit, a section under the record's fields, always shown, in the later one. */
async function openPart(page: Page, name: string): Promise<void> {
  const tab = page.getByRole("tab", { name, exact: true });
  await expect(tab.or(page.getByRole("region", { name, exact: true }))).toBeVisible();
  if ((await tab.count()) > 0) {
    await tab.click();
  }
}

// Serial on purpose: each test builds on the data of the one before.
test.describe.configure({ mode: "serial" });

test("the administrator's menu has the users, the roles and the audit log, and no tenants", async ({ page }) => {
  await signIn(page, env("ADMIN_EMAIL"), env("ADMIN_PASSWORD"));
  await expect(page.getByRole("link", { name: "Tickets" }).first()).toBeVisible();
  await expect(page.getByRole("link", { name: "Users" }).first()).toBeVisible();
  await expect(page.getByRole("link", { name: "Roles" }).first()).toBeVisible();
  await expect(page.getByRole("link", { name: "Audit log" }).first()).toBeVisible();
  // The tenants are for a host operator: a tenant administrator has no such permission, so there is no entry.
  await expect(page.getByRole("link", { name: "Tenants" })).toHaveCount(0);
  // The groups have headings (a missing text would show the key).
  await expect(page.getByText("shell.group.administration")).toHaveCount(0);
  await expect(page.getByText("Administration").first()).toBeVisible();
});

test("the administrator invites a user and the user is listed as invited", async ({ page }) => {
  await signIn(page, env("ADMIN_EMAIL"), env("ADMIN_PASSWORD"));
  await page.getByRole("link", { name: "Users" }).first().click();
  await expect(page).toHaveURL(/\/users$/);
  await page.getByRole("button", { name: "Invite a user" }).first().click();
  const dialog = page.getByRole("dialog");
  // The rules are checked in the browser first: an empty e-mail address sends nothing and takes the focus.
  await dialog.getByRole("button", { name: "Invite", exact: true }).click();
  await expect(dialog.getByText("This field is required.")).toBeVisible();
  await expect(dialog.getByLabel("E-mail")).toBeFocused();
  await dialog.getByLabel("E-mail").fill("newcomer@acme.test");
  await dialog.getByLabel("Name").fill("Newcomer");
  await dialog.getByRole("button", { name: "Invite", exact: true }).click();
  // The new user is open in the detail, and its address is linkable.
  await expect(page.getByRole("heading", { name: /Newcomer/ })).toBeVisible();
  await expect(page).toHaveURL(/\/users\/[0-9a-f-]{36}$/);
  await expect(page.getByRole("cell", { name: "newcomer@acme.test" })).toBeVisible();
  await expect(page.getByRole("heading", { name: /Newcomer/ }).getByText("Invited")).toBeVisible();
});

test("the administrator creates a role and decides which permissions it holds", async ({ page }) => {
  await signIn(page, env("ADMIN_EMAIL"), env("ADMIN_PASSWORD"));
  await page.getByRole("link", { name: "Roles" }).first().click();
  await expect(page).toHaveURL(/\/roles$/);
  await page.getByRole("button", { name: "New role" }).first().click();
  const dialog = page.getByRole("dialog");
  await dialog.getByLabel("Name").fill("Support");
  await dialog.getByLabel("Description").fill("Reads tickets");
  await dialog.getByRole("button", { name: "Create", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Support" })).toBeVisible();
  await expect(page).toHaveURL(/\/roles\/[0-9a-f-]{36}$/);
  await openPart(page, "Permissions");
  // The grid is the catalogue of the installed modules: a tick is a grant, applied at once.
  const read = page.getByLabel("Tracker.Tickets.Read", { exact: true });
  await expect(read).not.toBeChecked();
  const granted = page.waitForResponse((response) => response.request().method() === "POST" && response.url().includes("/grants"));
  await read.check();
  await expect(read).toBeChecked();
  // The tick is shown at once; the host's answer is waited for before the page is reloaded, or the reload would cancel the call.
  expect((await granted).ok()).toBe(true);
  // A tick that stays after a reload was saved by the host, not only shown.
  await page.reload();
  await openPart(page, "Permissions");
  await expect(page.getByLabel("Tracker.Tickets.Read", { exact: true })).toBeChecked();
  await expect(page.getByLabel("Tracker.Tickets.Create", { exact: true })).not.toBeChecked();
  // The administrator role holds everything and cannot be changed.
  await page.getByRole("link", { name: "Roles" }).first().click();
  await page.getByRole("link", { name: "Tenant administrator" }).click();
  await openPart(page, "Permissions");
  await expect(page.getByLabel("Tracker.Tickets.Create", { exact: true })).toBeChecked();
  await expect(page.getByLabel("Tracker.Tickets.Create", { exact: true })).toBeDisabled();
});

test("the administrator gives the user the role, and it is still there after a reload", async ({ page }) => {
  await signIn(page, env("ADMIN_EMAIL"), env("ADMIN_PASSWORD"));
  await page.getByRole("link", { name: "Users" }).first().click();
  await page.getByRole("link", { name: "Newcomer" }).click();
  await openPart(page, "Roles");
  const support = page.getByLabel("Support", { exact: true });
  await expect(support).not.toBeChecked();
  const assigned = page.waitForResponse((response) => response.request().method() === "PUT" && response.url().includes("/roles/"));
  await support.check();
  await expect(support).toBeChecked();
  expect((await assigned).ok()).toBe(true);
  await page.reload();
  await openPart(page, "Roles");
  await expect(page.getByLabel("Support", { exact: true })).toBeChecked();
});

test("the audit log has the entries of all that, with the change of each", async ({ page }) => {
  await signIn(page, env("ADMIN_EMAIL"), env("ADMIN_PASSWORD"));
  await page.getByRole("link", { name: "Audit log" }).first().click();
  await expect(page).toHaveURL(/\/audit-logs$/);
  // The operation filter is a labelled field of the list: "Operation" in the filter bar of the earlier kit, "Filter by Operation" in the header of the grid column of the later one (the audit log is a data grid since @eolent/audit 0.3).
  const operationName = /^(Filter by )?Operation$/;
  // A text field: a textbox in the filter bar, a search box in the grid (whose columns menu has a checkbox of the same name).
  const operation = page.getByRole("searchbox", { name: operationName }).or(page.getByRole("textbox", { name: operationName }));
  // The classes of the platform screens are in the application's stylesheet (its @source lines): without them a filter field spreads over the whole width of the card.
  const box = await operation.boundingBox();
  expect(box?.width ?? Number.POSITIVE_INFINITY).toBeLessThan(400);
  for (const name of ["identityUsersInvite", "identityRolesCreate", "identityRolesGrantsAdd", "identityUsersRolesAssign"]) {
    await operation.fill(name);
    // A filtered list: the table holds the header row and the entries of that operation, newest first.
    await expect(page.getByRole("cell", { name })).not.toHaveCount(0);
  }
  // The invitation's entry, opened: who, the outcome and the property that was set.
  await operation.fill("identityUsersInvite");
  // A text filter of the grid reaches the address a moment after the last key: the list is filtered when it does.
  await expect(page).toHaveURL(/identityUsersInvite/);
  await expect(page.getByRole("cell", { name: "identityUsersInvite" }).first()).toBeVisible();
  await page.getByRole("table").getByRole("link").first().click();
  await expect(page.getByRole("heading", { name: /Audit entry/ })).toBeVisible();
  // The filters stay in the address beside the entry: the page can be linked as it is.
  await expect(page).toHaveURL(/\/audit-logs\/[0-9a-f-]{36}\?(operation|filter(\[|%5B)operation(\]|%5D))=identityUsersInvite$/);
  // The property that was set, with its value or, for a value the backend does not record, the note that it changed.
  await expect(page.getByRole("cell", { name: "/email" })).toBeVisible();
  await expect(page.getByRole("cell", { name: "newcomer@acme.test" }).or(page.getByText("changed (value not recorded)"))).toBeVisible();
  // The filters are in the address: a reload keeps them.
  await page.goBack();
  await page.reload();
  await expect(operation).toHaveValue("identityUsersInvite");
});

test("a person who holds none of those permissions sees none of the screens, and is told so at their addresses", async ({ page }) => {
  await signIn(page, env("READER_EMAIL"), env("READER_PASSWORD"));
  await expect(page.getByRole("link", { name: "Tickets" }).first()).toBeVisible();
  for (const name of ["Users", "Roles", "Audit log", "Tenants"]) {
    await expect(page.getByRole("link", { name })).toHaveCount(0);
  }
  for (const path of ["/users", "/roles", "/audit-logs", "/tenants"]) {
    await page.goto(path);
    await expect(page.getByText("No access")).toBeVisible();
    await expect(page.getByRole("button", { name: /Invite a user|New role|New tenant/ })).toHaveCount(0);
  }
});
