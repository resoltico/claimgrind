import { randomUUID } from "node:crypto";
import type { RequestByEndpoint } from "@contracts/client";
import { openCase, recordReviewed, reviewDraft, startAct, startOpen } from "./case-workflow";
import { expect, test, type Page } from "./fixtures";
import { currentCase } from "./localization-correction-workflow";
import { applyPeople } from "./people-setup";
import { authenticateSteward, login, openAuthenticated } from "./session-helpers";
import { workRequest } from "./work-workflow";
import { operationId } from "../src/operation/operationId";

// The secondary principal's provider navigation carries credentials and identity tokens.
test.use({ trace: "off" });

const openWithoutPolicy = async (page: Page, marker: string) => {
  await startOpen(page, marker);
  await page.getByRole("textbox", { name: "Policy number", exact: true }).clear();
  await reviewDraft(page);
  await recordReviewed(page);
  const title = page.locator("#case-detail-title");
  await expect(title).toBeVisible();
  return title.innerText();
};

const scenarios = [
  {
    next: "erase",
    open: async (page: Page, marker: string) => (await openCase(page, marker)).caseReference,
    openingPolicy: "Synthetic claimant",
    comparison: ["Colleague's policy number", "Synthetic claimant"],
    colleagueInputs: { "field:policyNumber": "Colleague's policy number" },
    colleagueValue: "Colleague's policy number",
    refreshes: 3,
  },
  {
    next: "review and save",
    open: openWithoutPolicy,
    openingPolicy: "",
    comparison: ["Not recorded", "Not recorded"],
    colleagueInputs: { "field:incidentDescription": "Colleague's incident description" },
    colleagueValue: "Colleague's incident description",
    refreshes: 1,
  },
] as const;

for (const scenario of scenarios) {
  const { next } = scenario;
  test(`compares a stale draft after a colleague's change, then can ${next}`, async ({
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
      const marker = `EDITOR-${randomUUID().slice(0, 8)}`;
      const caseReference = await scenario.open(page, marker);
      const { caseId, revision } = await currentCase(page, caseReference);
      await startAct(page, "case.amendRegistration", "en");
      const dialog = page.getByRole("dialog");
      const policy = dialog.getByRole("textbox", { name: "Policy number", exact: true });
      await expect(policy).toHaveValue(scenario.openingPolicy);
      await policy.fill("My proposed policy number");

      await applyPeople(other, {
        operationId: operationId(),
        task: "case.amendRegistration",
        binding: { kind: "CASE", target: { kind: "ID", caseId }, expectedRevision: revision },
        inputs: scenario.colleagueInputs,
      });
      for (let refresh = 0; refresh < scenario.refreshes; refresh += 1) {
        await page.waitForResponse((reply) => reply.ok() && reply.url().endsWith("/api/case.get"), {
          timeout: 22_000,
        });
        await expect(page.locator(".case-workspace")).toContainText(scenario.colleagueValue);
        await expect(policy).toHaveValue("My proposed policy number");
        await expect(
          dialog.getByText("This case changed after you opened the form."),
        ).toBeVisible();
      }

      const previews: RequestByEndpoint["operation.preview"][] = [];
      const executes: RequestByEndpoint["operation.execute"][] = [];
      page.on("request", (request) => {
        switch (new URL(request.url()).pathname) {
          case "/api/operation.preview":
            previews.push(request.postDataJSON() as RequestByEndpoint["operation.preview"]);
            break;
          case "/api/operation.execute":
            executes.push(request.postDataJSON() as RequestByEndpoint["operation.execute"]);
            break;
        }
      });
      const compareLatest = dialog.getByRole("button", {
        name: "Compare with latest",
        exact: true,
      });
      const noticeGap = await compareLatest.evaluate((button) => {
        const after = button.closest("section")?.nextElementSibling;
        return after === null || after === undefined
          ? 0
          : after.getBoundingClientRect().top - button.getBoundingClientRect().bottom;
      });
      expect(noticeGap, "Space below the draft notice action").toBeGreaterThanOrEqual(8);
      await compareLatest.click();
      await expect(
        dialog.getByRole("columnheader", { name: "Value your draft was based on", exact: true }),
      ).toBeVisible();
      const row = dialog.getByRole("row").filter({ hasText: "Policy number" });
      await expect(row.getByRole("cell")).toHaveText([
        ...scenario.comparison,
        "My proposed policy number",
      ]);
      await expect(dialog.getByText("You do not have access to these changes.")).toHaveCount(0);
      expect(previews).toHaveLength(0);
      expect(executes).toHaveLength(0);

      if (next === "review and save") {
        await policy.fill("Edited while comparing");
        await expect(row.getByRole("cell")).toHaveText([
          "Not recorded",
          "Not recorded",
          "Edited while comparing",
        ]);
        expect(previews).toHaveLength(0);
        expect(executes).toHaveLength(0);
        await dialog.getByRole("button", { name: "Review against latest", exact: true }).click();
        await expect(
          page.getByRole("dialog").locator("button[data-confirm-operation]"),
        ).toBeEnabled();
        expect(previews).toHaveLength(1);
        expect(previews[0]).toMatchObject({
          task: "case.amendRegistration",
          binding: { kind: "CASE", target: { kind: "ID", caseId }, expectedRevision: revision + 1 },
          inputs: { "field:policyNumber": "Edited while comparing" },
        });
        expect(executes).toHaveLength(0);
        await recordReviewed(page);
        expect(executes).toHaveLength(1);
        expect(executes[0]).toEqual(previews[0]);
        const saved = await currentCase(page, caseReference);
        expect(saved.revision).toBe(revision + 2);
        expect(saved.fields.registration.policyNumber).toBe("Edited while comparing");
        expect(saved.fields.registration.incidentDescription).toBe(
          "Colleague's incident description",
        );
        return;
      }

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
        await applyPeople(
          steward,
          {
            operationId: operationId(),
            task: "case.erase",
            binding: {
              kind: "CASE",
              target,
              expectedRevision: reviewed.outcome.data.revision,
              erasureReviewToken: reviewed.outcome.data.erasureReviewToken,
            },
            inputs: {},
          },
          "synthetic-steward",
        );
        await page.bringToFront();
        await expect(page.locator("body")).not.toContainText("Colleague's policy number", {
          timeout: 22_000,
        });
        await expect(page.locator("body")).not.toContainText("My proposed policy number");
        await expect(policy).toHaveCount(0);
        await expect(page.getByRole("button", { name: "Compare with latest" })).toHaveCount(0);
        await expect(page.getByRole("button", { name: "Review against latest" })).toHaveCount(0);
      } finally {
        await stewardContext.close();
      }
    } finally {
      await colleague.close();
    }
  });
}
