import type { ResponseFor } from "@contracts/client";
import { reminderRows, recordWorkReview, workRequest } from "./work-workflow";
import { randomUUID } from "node:crypto";
import { expect, test } from "./fixtures";
import { openCase, recordReviewed, reviewDraft, startAct } from "./case-workflow";
import {
  browserRequest,
  expectAccessible,
  openAuthenticated,
  sessionToken,
} from "./session-helpers";
import { goToView } from "./workspace-navigation";
import { fillBusinessField } from "./typed-entry";
import { currentCase } from "./localization-correction-workflow";
import { pauseJsonReply, selectFormat, settingsNavigation, ui } from "./localization-support";
test("records future planned work and scoped responsibility, then finds the case in Mine", async ({
  page,
  browserName,
}, testInfo) => {
  await openAuthenticated(page);
  const { caseReference: reference } = await openCase(page, `WORK-${randomUUID().slice(0, 8)}`);
  const context = await browserRequest(page, "/api/context", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      "X-ClaimGrind-Antiforgery": await sessionToken(page),
    },
    body: "{}",
  });
  const contextReply = context.payload as ResponseFor<"context", "DATA">;
  if (
    contextReply.representation !== "DATA" ||
    contextReply.outcome.kind !== "SUCCEEDED" ||
    contextReply.outcome.data.requester.kind !== "ACTIVE"
  ) {
    throw new Error("Work context unavailable");
  }
  const { actorId, businessDate } = contextReply.outcome.data.requester;
  const tomorrow = new Date(`${businessDate}T12:00:00Z`);
  tomorrow.setUTCDate(tomorrow.getUTCDate() + 1);
  const planned = tomorrow.toISOString().slice(0, 10);
  await page.locator("#case-work-assignee").click();
  const roster = page.locator(".lookup-input");
  const assignee = roster.getByRole("combobox");
  await expect(assignee).toBeEnabled();
  const ownerOption = page
    .getByRole("option")
    .and(page.locator(`[data-option-value="${actorId}"]`));
  await expect(async () => {
    if ((await assignee.getAttribute("aria-expanded")) !== "true") {
      await assignee.click();
    }
    await ownerOption.click({ timeout: 500 });
    await expect(assignee).toHaveAttribute("value", actorId, { timeout: 500 });
  }).toPass({ timeout: 5000 });
  await expect(assignee).toHaveAttribute("value", actorId);
  if (browserName === "chromium") {
    await page.setViewportSize({
      width: 1440,
      height: 1000,
    });
    await roster.scrollIntoViewIfNeeded();
    await page.screenshot({
      path: testInfo.outputPath("assignee-choice-en-light.png"),
    });
  }

  await fillBusinessField(
    page,
    "handlingSummary",
    "Waiting for the requested documents.\nContact the claimant next week.",
  );
  await reviewDraft(page);
  await recordWorkReview(page, "WORK");
  await page
    .getByRole("button", {
      name: ui("en", "task.reminder.create.label"),
      exact: true,
    })
    .click();
  await fillBusinessField(page, "reminderAction", "Request the remaining documents");
  await fillBusinessField(page, "reminderDueDate", planned);
  await reviewDraft(page);
  await recordWorkReview(page, "REMINDER");
  const accepted = await workRequest(page, "case.get", {
    target: {
      kind: "REFERENCE",
      caseReference: reference,
    },
  });
  if (accepted.outcome.kind !== "SUCCEEDED") {
    throw new Error("Expected current case");
  }
  expect(accepted.outcome.data.revision).toBe(1);
  expect(accepted.outcome.data.work.revision).toBe(1);
  expect(accepted.outcome.data.work.responsible?.actorId).toBe(actorId);
  expect(accepted.outcome.data.work.nextReminderDate).toBe(planned);
  await expect(
    reminderRows(page)
      .filter({
        hasText: "Request the remaining documents",
      })
      .locator("[data-column='timing']"),
  ).toHaveText("Upcoming");
  await expectAccessible(page);
  await goToView(page, "cases");
  const mine = page.getByRole("tab", {
    name: /^Mine(?:\s|$)/u,
  });
  const refused = page.locator("main > [role=alert]");
  await mine.or(refused).waitFor({
    state: "visible",
  });
  if (await refused.isVisible()) {
    await expect(refused).toContainText("ClaimGrind is busy. Try again in a moment.");
    await refused
      .getByRole("button", {
        name: "Try again",
        exact: true,
      })
      .click();
  }
  await mine.click();
  await expect(page).toHaveURL((url) => url.searchParams.get("view") === "MINE");
  await expect(
    page.getByRole("link", {
      name: reference,
      exact: true,
    }),
  ).toBeVisible();
});
for (const [entered, input, expected] of [
  ["en-GB", "1,234", "1234"],
  ["lv-LV", "1,23", "1.23"],
] as const) {
  test(`preserves the Settings detour and ${entered} amount meaning in a partial editor`, async ({
    page,
  }) => {
    await openAuthenticated(page);
    const { caseReference: reference } = await openCase(page, `ENTRY-${randomUUID().slice(0, 8)}`);
    await selectFormat(page, entered);
    await startAct(page, "case.amendRegistration", "en");

    await fillBusinessField(page, "claimedAmount", input);
    const editorUrl = page.url();
    await (await settingsNavigation(page)).click();
    await expect(page).toHaveURL((url) => url.pathname === "/settings");
    await expect(page.locator(".settings-panel")).toBeVisible();
    await expect(
      page.getByRole("dialog", {
        name: "Discard these draft changes?",
        exact: true,
      }),
    ).toHaveCount(0);
    await page.locator("[data-return-workspace]").click();
    await expect(page).toHaveURL(editorUrl);
    await expect(page.locator(".settings-panel")).toHaveCount(0);
    await expect(
      page.getByRole("dialog").locator('input[data-field-name="claimedAmount"]'),
    ).toHaveValue(input);
    const preview = await pauseJsonReply(page, "operation.preview");
    await page
      .getByRole("button", {
        name: "Review changes",
        exact: true,
      })
      .click();
    const captured = await preview.ready;
    expect(JSON.parse(captured.bytes.toString("utf8"))).toMatchObject({
      task: "case.amendRegistration",
      inputs: { "field:claimedAmount": expected, "field:claimedCurrency": "EUR" },
    });
    expect(captured.reply.outcome.kind).toBe("REVIEWED");
    preview.release();
    await recordReviewed(page);
    const accepted = await currentCase(page, reference);
    expect(accepted.fields.registration.claimedAmount).toBe(expected);
    expect(accepted.fields.registration.insurerClaimReference).toBe("Synthetic insurer");
  });
}

test("an untouched case amendment shows its seeds and receives NO_CHANGES", async ({ page }) => {
  await openAuthenticated(page);
  await openCase(page, `UNCHANGED-${randomUUID().slice(0, 8)}`);
  await startAct(page, "case.amendRegistration", "en");
  const dialog = page.getByRole("dialog");
  await expect(dialog.getByRole("textbox", { name: "Policy number" })).toHaveValue(
    "Synthetic claimant",
  );
  await expect(dialog.getByRole("checkbox")).toHaveCount(0);
  const pending = await pauseJsonReply(page, "operation.preview");
  await dialog.getByRole("button", { name: "Review changes", exact: true }).click();
  const observed = await pending.ready;
  const input = JSON.parse(observed.bytes.toString("utf8")) as { inputs: unknown };
  expect(input.inputs).toEqual({});
  expect(observed.reply.outcome).toMatchObject({
    kind: "REJECTED",
    rejection: { advice: { message: { messageId: "diagnostic.NO_CHANGES" } } },
  });
  pending.release();
  await expect(dialog.getByRole("alert")).toContainText("Change at least one value.");
});
