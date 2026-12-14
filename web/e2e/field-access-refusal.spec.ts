import { expect, test } from "./fixtures";
import { login, openAuthenticated } from "./session-helpers";

// The reader's provider navigation carries authorization credentials.
test.use({ trace: "off" });

test("an Owner without Auditor sees the required role on the published audit route", async ({
  page,
}) => {
  await openAuthenticated(page);
  const reads: string[] = [];
  page.on("request", (request) => {
    if (new URL(request.url()).pathname === "/api/disclosure.trail") {
      reads.push(request.url());
    }
  });
  await page.goto("/disclosure-trail");
  await expect(page.getByRole("alert")).toHaveText(
    "You need the Auditor role to use this feature. Ask an owner for access.",
  );
  await expect(page.locator("main table")).toHaveCount(0);
  expect(reads).toEqual([]);
});

test.describe("case creation deep links", () => {
  test("a Case Reader gets creation guidance and unknown routes remain missing", async ({
    page,
  }) => {
    await page.context().clearCookies();
    await page.goto("/");
    await login(page, "Cases", "Sign in", "synthetic-reader");
    const mutations: string[] = [];
    page.on("request", (request) => {
      const path = new URL(request.url()).pathname;
      if (path === "/api/operation.preview" || path === "/api/operation.execute") {
        mutations.push(path);
      }
    });
    await page.goto("/cases/new");
    const refusal = page.getByRole("alert");
    await expect(refusal).toContainText("Case registrar");
    await expect(refusal).toContainText("Case handler");
    await expect(refusal).toContainText("Ask an owner for access.");
    await expect(page.getByText("Page not found", { exact: true })).toHaveCount(0);
    await expect(page.getByRole("dialog")).toHaveCount(0);
    await page.goto("/unknown-field-follow-up-route");
    await expect(page.getByRole("heading", { name: "Page not found" })).toBeVisible();
    expect(mutations).toEqual([]);
  });

  test("an authorized requester opens the creation editor", async ({ page }) => {
    await openAuthenticated(page);
    await page.goto("/cases/new");
    await expect(page.getByRole("dialog", { name: "Open a case" })).toBeVisible();
  });
});

test("the 375px Cases menu and exposed date controls are operable", async ({ page }) => {
  await page.setViewportSize({ width: 375, height: 812 });
  await openAuthenticated(page);
  const more = page.getByRole("button", { name: "More views", exact: true });
  await more.focus();
  await expect(more).toBeFocused();
  await expect(page.getByRole("menu")).toHaveCount(0);
  await page.keyboard.press("Enter");
  await expect(page.getByRole("menu")).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(375);
  await page.goto("/cases/new");
  const dialog = page.getByRole("dialog");
  for (const name of ["Incident date", "Received date"]) {
    const control = dialog.getByRole("group", { name, exact: true });
    await expect(control.getByRole("spinbutton")).toHaveCount(3);
    for (const part of ["day", "month", "year"]) {
      await expect(control.getByRole("spinbutton", { name: `${part}, ${name}` })).toBeVisible();
    }
  }
  const mirrors = dialog.locator('input[type="date"]');
  await expect(mirrors).toHaveCount(2);
  expect(
    await mirrors.evaluateAll((inputs) =>
      inputs.map((input) => ({
        hidden: input.closest('[aria-hidden="true"]') !== null,
        tabIndex: (input as HTMLInputElement).tabIndex,
      })),
    ),
  ).toEqual([
    { hidden: true, tabIndex: -1 },
    { hidden: true, tabIndex: -1 },
  ]);
});

test("field routes produce no stylesheet CSP violations @engine", async ({ page }) => {
  type CspWindow = Window & { fieldCsp?: Record<string, string | number>[] };
  const stylesheetWarnings: string[] = [];
  page.on("console", (message) => {
    const text = message.text();
    if (/stylesheet|style-src/iu.test(text) && /content security policy/iu.test(text)) {
      stylesheetWarnings.push(text);
    }
  });
  await page.addInitScript(() => {
    const violations: Record<string, string | number>[] = [];
    (window as CspWindow).fieldCsp = violations;
    document.addEventListener("securitypolicyviolation", (event) => {
      if (event.effectiveDirective.startsWith("style-src")) {
        violations.push({
          directive: event.effectiveDirective,
          blocked: event.blockedURI,
          source: event.sourceFile,
          line: event.lineNumber,
        });
      }
    });
  });
  await openAuthenticated(page);
  for (const [path, ready] of [
    ["/cases", "#case-list-title"],
    ["/cases/new", '[role="dialog"]'],
    ["/cases/report", "#case-report-title"],
  ] as const) {
    await page.goto(path);
    await expect(page.locator(ready)).toBeVisible();
    await page.evaluate(() => new Promise(requestAnimationFrame));
    expect(await page.evaluate(() => (window as CspWindow).fieldCsp), path).toEqual([]);
  }
  expect(stylesheetWarnings).toEqual([]);
});
