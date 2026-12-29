import { randomUUID } from "node:crypto";
import { openCase, startAct } from "./case-workflow";
import { expect, test } from "./fixtures";
import { currentCase } from "./localization-correction-workflow";
import { applyPeople } from "./people-setup";
import { authenticateSteward, openAuthenticated } from "./session-helpers";
import { fillNamedField } from "./typed-entry";
import { configureRole, prepareRoleFixture, setGrant } from "./narrow-role-fixture";
import { operationId } from "../src/operation/operationId";
import { referencePath } from "../src/routing/routes";

test("an authored draft stays through a suspension and its review is asked for again @engine", async ({
  page,
}) => {
  test.setTimeout(90_000);
  const marker = randomUUID().slice(0, 8);
  const fact = `PRIVATE-DRAFT-${marker}`;
  const authored = `AUTHORED-DRAFT-${marker}`;
  await openAuthenticated(page);
  await openCase(page, fact);
  await startAct(page, "case.amendRegistration", "en");
  await fillNamedField(page, "Policy number", authored);
  const dialog = page.getByRole("dialog");
  const editor = dialog.getByRole("textbox", { name: "Policy number", exact: true });
  await expect(editor).toHaveValue(authored);

  const prepared = Promise.withResolvers<void>();
  const release = Promise.withResolvers<void>();
  const served = Promise.withResolvers<void>();
  await page.route(
    "**/api/operation.preview",
    async (route) => {
      try {
        const reply = await route.fetch();
        expect(reply.status()).toBe(200);
        prepared.resolve();
        await release.promise;
        await route.fulfill({ response: reply }).catch(() => undefined);
      } finally {
        served.resolve();
      }
    },
    { times: 1 },
  );

  try {
    await dialog.getByRole("button", { name: "Review changes", exact: true }).click();
    await prepared.promise;
    await page.evaluate(() =>
      window.dispatchEvent(new PageTransitionEvent("pagehide", { persisted: true })),
    );
    await expect(page.locator("body")).not.toContainText(fact);
    await expect(editor).toHaveValue(authored);

    // The held review was prepared before the suspension. Only a review asked for afterwards counts.
    const asked = page.waitForResponse(
      (response) => response.url().endsWith("/api/operation.preview") && response.ok(),
    );
    release.resolve();
    await served.promise;
    // The step stays, without its facts, and cannot be confirmed.
    const confirm = dialog.locator("button[data-confirm-operation]");
    await expect(confirm).toHaveAttribute("aria-disabled", "true");
    await expect(dialog).not.toContainText(authored);
    await expect(page.locator("body")).not.toContainText(fact);
    await page.evaluate(() =>
      window.dispatchEvent(new PageTransitionEvent("pageshow", { persisted: true })),
    );
    await expect(page.locator(".case-workspace")).toContainText(fact);
    await asked;
    await expect(confirm).toBeEnabled();
    await expect(dialog).toContainText(authored);
    await dialog.getByRole("button", { name: "Return to editing", exact: true }).press("Enter");
    await expect(editor).toHaveValue(authored);
  } finally {
    release.resolve();
  }
});

test("revoking and restoring case-scoped access masks and restores the same draft", async ({
  page: owner,
  browser,
  baseURL,
}) => {
  test.setTimeout(150_000);
  if (baseURL === undefined) {
    throw Error("Expected the published workspace origin.");
  }
  const fixture = await prepareRoleFixture(owner);
  const otherCase = { ...fixture, reference: fixture.unrelated };
  const cookies = await authenticateSteward(browser, baseURL);
  const context = await browser.newContext({ baseURL, ignoreHTTPSErrors: true });
  let restore: (() => Promise<void>) | undefined;
  let anchor = false;
  let revoked = false;
  try {
    await setGrant(owner, otherCase, "CASE_READER", true, true);
    anchor = true;
    await configureRole(owner, fixture, "CASE_HANDLER", true, (cleanup) => {
      restore = cleanup;
    });
    const page = await context.newPage();
    await openAuthenticated(page, "Cases", cookies);
    await page.goto(referencePath(fixture.reference));
    await startAct(page, "case.amendRegistration", "en");
    const editor = page
      .getByRole("dialog")
      .getByRole("textbox", { name: "Policy number", exact: true });
    const draft = "Case-scoped private draft";
    await editor.fill(draft);
    await setGrant(owner, fixture, "CASE_HANDLER", true, false);
    revoked = true;
    await page.bringToFront();
    await expect(page.locator(".operation-form")).toHaveCount(0, { timeout: 22_000 });
    await expect(page.getByRole("button", { name: "Review changes", exact: true })).toHaveCount(0);
    await setGrant(owner, fixture, "CASE_HANDLER", true, true);
    revoked = false;
    await page.bringToFront();
    await expect(editor).toHaveValue(draft, { timeout: 22_000 });
  } finally {
    await context.close();
    try {
      if (revoked) {
        await setGrant(owner, fixture, "CASE_HANDLER", true, true);
      }
      await restore?.();
    } finally {
      if (anchor) {
        await setGrant(owner, otherCase, "CASE_READER", true, false);
      }
    }
  }
});

test("a change made to the edited field while access was revoked is not saved over unnoticed", async ({
  page: owner,
  browser,
  baseURL,
}) => {
  test.setTimeout(150_000);
  if (baseURL === undefined) {
    throw Error("Expected the published workspace origin.");
  }
  const fixture = await prepareRoleFixture(owner);
  const otherCase = { ...fixture, reference: fixture.unrelated };
  const cookies = await authenticateSteward(browser, baseURL);
  const context = await browser.newContext({ baseURL, ignoreHTTPSErrors: true });
  let restore: (() => Promise<void>) | undefined;
  let anchor = false;
  let revoked = false;
  try {
    await setGrant(owner, otherCase, "CASE_READER", true, true);
    anchor = true;
    await configureRole(owner, fixture, "CASE_HANDLER", true, (cleanup) => {
      restore = cleanup;
    });
    const page = await context.newPage();
    await openAuthenticated(page, "Cases", cookies);
    await page.goto(referencePath(fixture.reference));
    await startAct(page, "case.amendRegistration", "en");
    const editor = page
      .getByRole("dialog")
      .getByRole("textbox", { name: "Policy number", exact: true });
    const draft = "Case-scoped private draft";
    await editor.fill(draft);
    await setGrant(owner, fixture, "CASE_HANDLER", true, false);
    revoked = true;
    await page.bringToFront();
    await expect(page.locator(".operation-form")).toHaveCount(0, { timeout: 22_000 });
    await expect(page.getByRole("button", { name: "Review changes", exact: true })).toHaveCount(0);
    const { caseId, revision } = await currentCase(owner, fixture.reference);
    await applyPeople(owner, {
      operationId: operationId(),
      task: "case.amendRegistration",
      binding: { kind: "CASE", target: { kind: "ID", caseId }, expectedRevision: revision },
      inputs: { "field:policyNumber": "Colleague's policy number" },
    });
    await setGrant(owner, fixture, "CASE_HANDLER", true, true);
    revoked = false;
    await page.bringToFront();
    await expect(editor).toHaveValue(draft, { timeout: 22_000 });
    const dialog = page.getByRole("dialog");
    await expect(dialog.getByText("This case changed after you opened the form.")).toBeVisible();
    const executes: string[] = [];
    page.on("request", (request) => {
      if (request.url().endsWith("/api/operation.execute")) {
        executes.push(request.url());
      }
    });
    await dialog.getByRole("button", { name: "Review changes", exact: true }).click();
    // The server refuses the old revision, so the person sees both values before anything is saved.
    const row = dialog.getByRole("row").filter({ hasText: "Policy number" });
    await expect(row).toContainText("Colleague's policy number");
    await expect(row).toContainText(draft);
    expect(executes).toEqual([]);
  } finally {
    await context.close();
    try {
      if (revoked) {
        await setGrant(owner, fixture, "CASE_HANDLER", true, true);
      }
      await restore?.();
    } finally {
      if (anchor) {
        await setGrant(owner, otherCase, "CASE_READER", true, false);
      }
    }
  }
});
