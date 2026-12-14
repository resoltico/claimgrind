import { randomUUID } from "node:crypto";
import { openCase, startAct } from "./case-workflow";
import { expect, test } from "./fixtures";
import { currentCase } from "./localization-correction-workflow";
import { applyPeople } from "./people-setup";
import { authenticateSteward, login, openAuthenticated } from "./session-helpers";
import { workRequest } from "./work-workflow";
import { operationId } from "../src/operation/operationId";

// The secondary principal's provider navigation carries credentials and identity tokens.
test.use({ trace: "off" });

test("keeps an open editor and its original values across a colleague's change and refreshes", async ({
  page,
  browser,
  baseURL,
}) => {
  test.setTimeout(150_000);
  if (baseURL === undefined) {
    throw new Error("Expected the published workspace origin.");
  }
  const colleague = await browser.newContext({ baseURL, ignoreHTTPSErrors: true });
  try {
    const other = await colleague.newPage();
    await other.goto("/", { waitUntil: "commit" });
    await login(other, "Cases", "Sign in", "synthetic-editor");
    await page.bringToFront();
    await openAuthenticated(page);
    const { caseReference } = await openCase(page, `EDITOR-${randomUUID().slice(0, 8)}`);
    const { caseId, revision } = await currentCase(page, caseReference);
    await startAct(page, "case.amendRegistration", "en");
    const dialog = page.getByRole("dialog");
    const policy = dialog.getByRole("textbox", { name: "Policy number", exact: true });
    await expect(policy).toHaveValue("Synthetic claimant");
    await policy.fill("My proposed policy number");

    await applyPeople(other, {
      operationId: operationId(),
      task: "case.amendRegistration",
      binding: { kind: "CASE", target: { kind: "ID", caseId }, expectedRevision: revision },
      inputs: { "field:policyNumber": "Colleague's policy number" },
    });
    for (let refresh = 0; refresh < 3; refresh += 1) {
      await page.waitForResponse((reply) => reply.ok() && reply.url().endsWith("/api/case.get"), {
        timeout: 22_000,
      });
      await expect(page.locator(".case-workspace")).toContainText("Colleague's policy number");
      await expect(policy).toHaveValue("My proposed policy number");
      await expect(dialog.getByText("This case changed after you opened the form.")).toBeVisible();
    }

    const reviewLatest = dialog.getByRole("button", { name: "Review against latest", exact: true });
    const noticeGap = await reviewLatest.evaluate((button) => {
      const after = button.closest("section")?.nextElementSibling;
      return after === null || after === undefined
        ? 0
        : after.getBoundingClientRect().top - button.getBoundingClientRect().bottom;
    });
    expect(noticeGap, "Space below the draft notice action").toBeGreaterThanOrEqual(8);
    await reviewLatest.click();
    const row = dialog.getByRole("row").filter({ hasText: "Policy number" });
    await expect(row.getByRole("cell")).toHaveText([
      "Colleague's policy number",
      "Synthetic claimant",
      "My proposed policy number",
    ]);
    await expect(dialog.getByText("You do not have access to these changes.")).toHaveCount(0);

    const stewardContext = await browser.newContext({ baseURL, ignoreHTTPSErrors: true });
    try {
      const steward = await stewardContext.newPage();
      await openAuthenticated(steward, "Cases", await authenticateSteward(browser, baseURL));
      const target = { kind: "ID" as const, caseId };
      const reviewed = await workRequest(steward, "case.get", { target });
      if (
        reviewed.outcome.kind !== "SUCCEEDED" ||
        reviewed.outcome.data.erasureReviewToken === undefined
      ) {
        throw new Error("Expected an authorized erasure review.");
      }
      await applyPeople(steward, {
        operationId: operationId(),
        task: "case.erase",
        binding: {
          kind: "CASE",
          target,
          expectedRevision: reviewed.outcome.data.revision,
          erasureReviewToken: reviewed.outcome.data.erasureReviewToken,
        },
        inputs: {},
      });
      await page.bringToFront();
      await expect(page.locator("body")).not.toContainText("Colleague's policy number", {
        timeout: 22_000,
      });
      await expect(page.locator("body")).not.toContainText("My proposed policy number");
      await expect(policy).toHaveCount(0);
      await expect(page.getByRole("button", { name: "Review against latest" })).toHaveCount(0);
    } finally {
      await stewardContext.close();
    }
  } finally {
    await colleague.close();
  }
});
