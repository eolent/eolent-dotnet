// The browser proof of the web project of a generated application (docs/plans/entity-add-ui.md, GL1d): real sign-ins at the reference identity provider (ZITADEL), a ticket created through the generated screens (its status a select of fixed values, its priority a select of a lookup's starting rows), a comment made by choosing that ticket in the generated picker,
// and a user who may only read. build/web-browser/run.sh starts everything and passes the users in the environment.
import { expect, test } from "@playwright/test";
import { env, expectReference, loginStep, signIn, signOut } from "./helpers";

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
  // The status is a select of its fixed values that starts at the default, Open; the priority is a select of the rows of the Priority lookup, which the module seeded for the tenant.
  await expect(dialog.getByLabel("Status", { exact: true })).toBeVisible();
  await expect(dialog.getByLabel("Priority", { exact: true })).toBeVisible();
  await dialog.getByRole("button", { name: "Create", exact: true }).click();
  await expect(dialog.getByText("This field is required.").first()).toBeVisible();
  await expect(page.getByLabel("Name")).toBeFocused();
  // A request the click started may still be on its way: a negative assertion needs a bounded wait, so give it time to be sent before the count is read.
  await page.waitForTimeout(1000);
  expect(creates).toBe(0);
  await page.getByLabel("Name").fill("First ticket");
  await dialog.getByLabel("Priority", { exact: true }).selectOption({ label: "Very urgent" });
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

test("the administrator creates a comment by choosing its ticket in the picker, and the detail names the ticket", async ({ page }) => {
  await signIn(page, env("ADMIN_EMAIL"), env("ADMIN_PASSWORD"));
  // A second ticket, so that the picker has something to narrow down. (run.sh starts a new PostgreSQL for every run, so the names are unique: "First ticket" is the one the test above created.)
  await page.getByRole("link", { name: "Tickets" }).first().click();
  await page.getByRole("button", { name: "New ticket" }).first().click();
  await page.getByLabel("Name").fill("Another ticket");
  await page.getByRole("dialog").getByLabel("Priority", { exact: true }).selectOption({ label: "Low" });
  await page.getByRole("dialog").getByRole("button", { name: "Create", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Another ticket" })).toBeVisible();
  await page.getByRole("link", { name: "Comments" }).first().click();
  await expect(page).toHaveURL(/\/comments$/);
  await page.getByRole("button", { name: "New comment" }).first().click();
  const dialog = page.getByRole("dialog");
  // The ticket is a picker, not a box for an id: the required rules cover it (text, ticket and e-mail are required) and nothing is sent while they are broken.
  const picker = dialog.getByRole("combobox", { name: "Ticket", exact: true });
  await expect(picker).toBeVisible();
  let creates = 0;
  let body = "";
  page.on("request", (request) => {
    if (request.method() === "POST" && new URL(request.url()).pathname === "/api/v1/comments") {
      creates += 1;
      body = request.postData() ?? "";
    }
  });
  await dialog.getByRole("button", { name: "Create", exact: true }).click();
  await expect(dialog.getByText("This field is required.")).toHaveCount(3);
  await page.waitForTimeout(1000);
  expect(creates).toBe(0);
  await dialog.getByLabel("Text", { exact: true }).fill("First comment");
  await dialog.getByLabel("Email", { exact: true }).fill("reader@acme.test");
  // Typing asks the host for the matches (the list's q): the ticket whose name has the text is offered, the other is not.
  await picker.click();
  // The wait is registered before the typing, so the request is not missed; the matches come from the host's search, not from a list the page already had.
  const search = page.waitForRequest((request) => {
    const url = new URL(request.url());
    return request.method() === "GET" && url.pathname === "/api/v1/tickets" && url.searchParams.get("q") === "First";
  });
  await picker.fill("First");
  await search;
  await expect(page.getByRole("option", { name: "First ticket" })).toBeVisible();
  await expect(page.getByRole("option", { name: "Another ticket" })).toHaveCount(0);
  await page.getByRole("option", { name: "First ticket" }).click();
  // The box names the choice (its id is what is sent), and the rule that was broken is met.
  await expect(picker).toHaveValue("First ticket");
  await expect(dialog.getByText("This field is required.")).toHaveCount(0);
  await dialog.getByRole("button", { name: "Create", exact: true }).click();
  // The new comment is open in its detail, which reads the ticket by its id and shows its name, not the id.
  await expect(page.getByRole("heading", { name: "First comment" })).toBeVisible();
  await expect(page).toHaveURL(/\/comments\/[0-9a-f-]{36}$/);
  expect(creates).toBe(1);
  expect((JSON.parse(body) as { ticketId: string }).ticketId).toMatch(/^[0-9a-f-]{36}$/);
  await expectReference(page, "First comment", "Ticket", "First ticket");
  // A reload reads the record and the ticket again.
  await page.reload();
  await expect(page.getByRole("heading", { name: "First comment" })).toBeVisible();
  await expectReference(page, "First comment", "Ticket", "First ticket");
  // The ticket's page lists its comments (the section @eolent/web writes for an entity that a required reference points at).
  await page.getByRole("link", { name: "Tickets" }).first().click();
  await page.getByRole("link", { name: "First ticket" }).click();
  await expect(page.getByRole("heading", { name: "First ticket" })).toBeVisible();
  await expect(page.getByText("First comment")).toBeVisible();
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
  // Nothing in the open ticket can be typed into: an earlier kit shows a disabled form, a later one text without an Edit button.
  // The region is waited for first: a count of nothing inside a region that is not there would prove nothing.
  const open = page.getByRole("region", { name: "First ticket", exact: true });
  await expect(open).toBeVisible();
  await expect(open.getByRole("textbox", { disabled: false })).toHaveCount(0);
  await expect(open.getByRole("button", { name: "Edit", exact: true })).toHaveCount(0);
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
