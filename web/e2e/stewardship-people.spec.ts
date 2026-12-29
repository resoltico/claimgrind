import { reviewedPeopleBinding } from "./people-revision";
import { observedAccess, acceptedSubject } from "./work-workflow";
import { syntheticPrincipals } from "./people-setup";
import type { ResponseFor, OperationTaskDefinition } from "@contracts/client";
import { expectCaseReadsSettled, openAcceptedReceipt } from "./case-readiness";
import { operationId as mintOperationId } from "../src/operation/operationId";
import { freshLoginWorkflowTimeout } from "./admission-window";
import { type Language, defaults } from "../src/presentation/preferences";

import { createPresenter } from "../src/presentation/presenter";
import {
  startPeopleCreation,
  goToView,
  showExactLookup,
  chooseChoice,
} from "./workspace-navigation";
import { approveInWindow, reviewedContent } from "./approvals";
import { randomUUID } from "node:crypto";
import { expect, test, type Page } from "./fixtures";
import { openCase, startAct, recordReviewed } from "./case-workflow";
import {
  expectAccessible,
  openAuthenticated,
  authenticateSteward,
  browserRequest,
  sessionToken,
} from "./session-helpers";
import { confirmReview } from "./localization-support";

import { recoveryRecords } from "./recovery-storage";
let stewardCookies: Awaited<ReturnType<typeof authenticateSteward>>;
test.beforeAll(async ({ browser, baseURL }) => {
  test.setTimeout(freshLoginWorkflowTimeout);
  stewardCookies = await authenticateSteward(browser, baseURL);
});
const stewardAct = async (
  page: Page,
  reference: string,
  kind: Extract<OperationTaskDefinition, { subject: "CASE" }>["id"],
  reason?: string,
) => {
  const p = createPresenter({
    ...defaults,
    language: "en",
  });
  const label = p.actLabel(kind);
  await startAct(page, kind, "en");
  const dialog = page.getByRole("dialog", {
    name: label,
    exact: true,
  });
  if (reason !== undefined) {
    await dialog
      .getByLabel("Reason", {
        exact: true,
      })
      .fill(reason);
  }
  if (kind === "case.erase") {
    await expect(dialog).toContainText("Copies held elsewhere are not affected.");
  }
  const previewed = page.waitForResponse(
    (reply) => new URL(reply.url()).pathname === "/api/operation.preview",
  );
  await dialog
    .getByRole("button", {
      name: "Review changes",
      exact: true,
    })
    .click();
  const preview = await previewed;
  await confirmReview(page);
  const action = dialog.locator("button[data-confirm-operation]");
  if (kind === "case.erase") {
    await expect(dialog).toContainText(
      "This erases private details, attachments and related-case notes and targets from the live register. The case ID, reference and record of changes remain. Copies held elsewhere are unaffected.",
    );
    const challenge = dialog.getByRole("textbox", {
      name: "Case reference (exact)",
      exact: true,
    });
    await expect(action).toBeDisabled();
    for (const wrong of [reference.toLowerCase(), `${reference}-WRONG`]) {
      await challenge.fill(wrong);
      await challenge.press("Enter");
      await expect(challenge).toHaveAttribute("aria-invalid", "true");
      await expect(challenge).toHaveAccessibleDescription(/The value does not match/u);
      await expect(action).toBeDisabled();
    }
    await challenge.fill(reference);
  }
  await expect(action).toBeEnabled();
  const pending = page.waitForResponse(
    (reply) => new URL(reply.url()).pathname === "/api/operation.execute",
  );
  if (kind === "case.erase") {
    await approveInWindow(page, () => recordReviewed(page), "synthetic-steward");
  } else {
    await recordReviewed(page);
  }
  const reply = await pending;
  expect(reviewedContent(reply.request().postData())).toEqual(
    reviewedContent(preview.request().postData()),
  );
  const operationExecuteReply = (await reply.json()) as ResponseFor<"operation.execute", "HUMAN">;
  if (operationExecuteReply.representation !== "HUMAN") {
    throw new Error("Missing stewardship response.");
  }
  expect(operationExecuteReply.outcome.kind).toBe("ACCEPTED");
  if (operationExecuteReply.outcome.kind === "ACCEPTED") {
    expect(
      (
        await acceptedSubject(
          page,
          operationExecuteReply.operationId,
          observedAccess(reply.request()),
        )
      ).kind,
    ).toBe("CASE");
    const references = operationExecuteReply.outcome.document.screen.regions.flatMap((region) =>
      region.role === "IDENTITY" && region.content.kind === "ENTRIES"
        ? region.content.entries.map((entry) => entry.value)
        : [],
    );
    expect(references).toContainEqual({
      kind: "REFERENCE",
      value: reference,
    });
  }
  await expect(page.locator("#case-detail-title")).toBeVisible();
  await expectCaseReadsSettled(page);
};
test("browser renders void, reinstatement and live payload erasure through authoritative preview", async ({
  page,
  browser,
}) => {
  await openAuthenticated(page);
  const { caseReference: reference } = await openCase(page, `STEWARD-${randomUUID().slice(0, 8)}`);
  const ownerHistory = page.locator(".case-timeline-panel");
  await ownerHistory.getByRole("button", { name: "View details", exact: true }).first().click();
  const ownerDetails = page.getByRole("dialog", { name: "View details", exact: true });
  await expect(
    ownerDetails.locator(".timeline-comparison [data-side=after]").first(),
  ).toBeAttached();
  await ownerDetails.getByRole("button", { name: "Close", exact: true }).first().click();
  const context = await browser.newContext({
    baseURL: new URL(page.url()).origin,
    ignoreHTTPSErrors: true,
  });
  try {
    const steward = await context.newPage();
    await openAuthenticated(steward, "Cases", stewardCookies);
    const lookup = await showExactLookup(steward);
    await lookup.fill(reference);
    await lookup.press("Enter");
    await stewardAct(steward, reference, "case.void", "Synthetic entry error");
    await expect(steward.locator('[data-entry="lifecycle"]')).toContainText("Voided");
    await stewardAct(steward, reference, "case.reinstate", "Synthetic correction");
    await stewardAct(steward, reference, "case.erase");
    await expect(steward.locator('.region-notice[data-tone="FINAL"]')).toContainText(
      "Case erased. The case ID, reference and record of changes remain.",
    );
    await expect(steward.locator(".entries-view [data-entry='policyNumber']")).toHaveCount(0);
    const history = steward.locator(".case-timeline-panel");
    const details = steward.getByRole("dialog", { name: "View details", exact: true });
    for (const viewDetails of await history
      .getByRole("button", { name: "View details", exact: true })
      .all()) {
      await viewDetails.click();
      await expect(details).not.toContainText("Synthetic claimant");
      await expect(details).not.toContainText("Synthetic insurer");
      await expect(details.locator(".timeline-comparison [data-side]")).toHaveCount(0);
      await details.getByRole("button", { name: "Close", exact: true }).first().click();
    }
    await expect(history).not.toContainText("Synthetic claimant");
    await expect(history).not.toContainText("Synthetic insurer");
    await expect(history.locator(".timeline-comparison [data-side]")).toHaveCount(0);
    await expectAccessible(steward);
  } finally {
    await context.close();
  }
});
const peopleTarget = async (page: Page, issuer: string, subject: string) => {
  await chooseChoice(page, "input:principal.kind", "SERVICE");
  await expect(page.locator('[name="input:principal.issuer"]')).toHaveValue(issuer);
  await expect(page.locator('[name="input:principal.issuer"]')).toBeEnabled();
  await page.locator('[name="input:principal.subject"]').fill(subject);
};
const submitPeople = async (page: Page, expected: "ACCEPTED" | "REJECTED", subject?: string) => {
  const dialog = page.getByRole("dialog");
  const previewed = page.waitForResponse(
    (reply) => new URL(reply.url()).pathname === "/api/operation.preview",
  );
  await dialog
    .getByRole("button", {
      name: "Review changes",
      exact: true,
    })
    .click();
  const previewResponse = await previewed;
  const operationPreviewReply = (await previewResponse.json()) as ResponseFor<
    "operation.preview",
    "HUMAN"
  >;
  if (operationPreviewReply.representation !== "HUMAN") {
    throw new Error("Missing people preview.");
  }
  expect(operationPreviewReply.outcome.kind).toBe(
    expected === "ACCEPTED" ? "REVIEWED" : "REJECTED",
  );
  if (expected === "REJECTED") {
    await expect(dialog).toBeVisible();
    await expect(dialog.getByRole("alert")).toBeVisible();
    return null;
  }
  if (
    operationPreviewReply.outcome.kind !== "REVIEWED" ||
    operationPreviewReply.outcome.review.document.actions[0]?.binding.kind !== "PEOPLE"
  ) {
    throw new Error("Expected people review.");
  }
  await confirmReview(page);
  if (subject !== undefined) {
    await dialog.getByRole("textbox", { name: "Enter the exact sign-in ID." }).fill(subject);
  }
  const pending = page.waitForResponse(
    (reply) => new URL(reply.url()).pathname === "/api/operation.execute",
  );
  await approveInWindow(page, () => dialog.locator("button[data-confirm-operation]").click());
  const reply = await pending;
  expect(reviewedContent(reply.request().postData())).toEqual(
    reviewedContent(previewResponse.request().postData()),
  );
  const operationExecuteReply = (await reply.json()) as ResponseFor<"operation.execute", "HUMAN">;
  if (
    operationExecuteReply.representation !== "HUMAN" ||
    operationExecuteReply.outcome.kind !== "ACCEPTED"
  ) {
    throw new Error("Missing accepted people response.");
  }
  const receipt = await openAcceptedReceipt(page);
  const busy = receipt
    .getByRole("alert")
    .filter({ hasText: "ClaimGrind is busy. Try again in a moment." });
  let readRetries = 0;
  await expect(async () => {
    if ((await busy.isVisible()) && readRetries < 3) {
      readRetries += 1;
      await busy.getByRole("button", { name: "Try again", exact: true }).click();
    }
    await expect(receipt.locator('[data-entry="operationId"]')).toContainText(
      operationExecuteReply.operationId,
    );
  }).toPass({ timeout: 15000 });
  expect(
    (
      await acceptedSubject(
        page,
        operationExecuteReply.operationId,
        observedAccess(reply.request()),
      )
    ).kind,
  ).toBe("PEOPLE");
  const technical = receipt.locator('details[data-region="DETAILS"]');
  await technical.locator(":scope > summary").click();
  await expect(technical.locator('[data-entry="operationId"] .identifier-value')).toHaveText(
    operationExecuteReply.operationId,
  );
  await receipt.getByRole("button", { name: "Close", exact: true }).first().click();
  await expect.poll(() => recoveryRecords(page)).toEqual([]);
  await expect(page.getByRole("dialog")).toHaveCount(0);
  return operationExecuteReply.outcome.document;
};
const openAdmission = async (
  page: Page,
  issuer: string,
  subject: string,
  name: string,
  reference: string,
) => {
  await startPeopleCreation(page);
  const dialog = page.getByRole("dialog", {
    name: "Add from access request",
    exact: true,
  });
  await peopleTarget(page, issuer, subject);
  await dialog.locator('[name="input:profile.displayName"]').fill(name);
  const grants = dialog.locator('[id="field-peopleGrants"]');
  await grants
    .getByRole("radio", {
      name: "Case reader",
      exact: true,
    })
    .check();
  await grants
    .getByRole("radio", {
      name: "One case",
      exact: true,
    })
    .check();
  await grants
    .getByRole("textbox", {
      name: "Case reference",
      exact: true,
    })
    .fill(reference);
};
const openActor = async (page: Page, actorId: string, name: string) => {
  await page.goto(`/people/${encodeURIComponent(actorId)}`, {
    waitUntil: "commit",
  });
  const expected = page.getByRole("dialog", {
    name,
    exact: true,
  });
  const dialog = page.getByRole("dialog");
  const pressure = dialog.getByRole("alert").filter({
    hasText: "ClaimGrind is busy. Try again in a moment.",
  });
  for (let attempt = 0; attempt < 3; attempt += 1) {
    await expect
      .poll(async () => (await expected.isVisible()) || (await pressure.isVisible()))
      .toBe(true);
    if (await expected.isVisible()) {
      break;
    }
    await dialog
      .getByRole("button", {
        name: "Reload roles",
        exact: true,
      })
      .click();
  }
  await expect(expected).toBeVisible();
};
const beginActorAct = async (
  page: Page,
  name: string,
  kind: Extract<OperationTaskDefinition, { subject: "PEOPLE" }>["id"],
  language: Language,
) => {
  const p = createPresenter({
    ...defaults,
    language,
  });
  const person = page.getByRole("dialog", {
    name,
    exact: true,
  });
  const label = p.peopleLabel(kind);
  const direct = person.getByRole("button", { name: label, exact: true });
  if (await direct.isVisible()) {
    await direct.click();
  } else {
    await person.getByRole("button", { name: p.text("ui.moreCaseActions"), exact: true }).click();
    await page.getByRole("menuitem", { name: label, exact: true }).click();
  }
  await expect(
    page.getByRole("dialog", {
      name: p.peopleLabel(kind),
      exact: true,
    }),
  ).toBeVisible();
};
const assertHumanOnlyBoundary = async (page: Page, actorId: string) => {
  const response = await browserRequest(page, "/api/operation.preview", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      "X-ClaimGrind-Antiforgery": await sessionToken(page),
    },
    body: JSON.stringify({
      operationId: mintOperationId(),
      task: "people.grant",
      binding: await reviewedPeopleBinding(page, actorId),
      inputs: { "input:role": "OWNER", "input:scope": { kind: "INSTALLATION" } },
    }),
  });
  const value = response.payload;
  expect(value).toMatchObject({
    outcome: {
      kind: "REJECTED",
      rejection: {
        code: "HUMAN_PRINCIPAL_REQUIRED",
      },
    },
  });
};
test("browser admits service accounts, refuses a repeated scoped assignment and changes enablement", async ({
  page,
  browserName,
}, testInfo) => {
  await openAuthenticated(page);
  const source = await syntheticPrincipals();
  const { caseReference: reference } = await openCase(page, `PEOPLE-${randomUUID().slice(0, 8)}`);
  await goToView(page, "people");
  const subject = `browser-service-${randomUUID()}`;
  const name = `Authored browser service ${randomUUID()}`;
  // D2 admission records profile and the original case-only grant atomically; no extra installation access is added.
  await openAdmission(page, source.issuer, subject, name, reference);
  const admitted = await submitPeople(page, "ACCEPTED", subject);
  if (
    admitted === null ||
    admitted.disclosure !== "CURRENT" ||
    admitted.subject.kind !== "RECEIPT"
  ) {
    throw new Error("Missing disclosed admitted service target.");
  }
  const receipt = await openAcceptedReceipt(page);
  await expect(receipt.locator('details[data-region="DETAILS"]')).not.toHaveAttribute("open");
  if (browserName === "chromium") {
    await receipt.screenshot({ path: testInfo.outputPath("people-receipt-en-light.png") });
  }
  await receipt.getByRole("button", { name: "Close", exact: true }).first().click();
  const accepted = await acceptedSubject(page, admitted.subject.operationId);
  if (accepted.kind !== "PEOPLE") {
    throw new Error("People receipt required");
  }
  const actorId =
    accepted.targetActor.kind === "DISCLOSED"
      ? accepted.targetActor.actor.actorId
      : accepted.targetActor.actorId;
  await openActor(page, actorId, name);
  await beginActorAct(page, name, "people.grant", "en");
  await chooseChoice(page, "input:role", "CASE_READER");
  await chooseChoice(page, "input:scope", "CASE");
  await page.locator('[name="field:caseReference"]').fill(reference);
  await submitPeople(page, "REJECTED");
  const editor = page.getByRole("dialog").last();
  await expect(editor.getByRole("alert")).toContainText("Change at least one value.");
  await editor
    .getByRole("button", { name: "Close", exact: true })
    .and(editor.getByText("Close", { exact: true }))
    .click();
  await page.getByRole("button", { name: "Discard and leave", exact: true }).click();
  await openActor(page, actorId, name);
  await beginActorAct(page, name, "people.disable", "en");
  await submitPeople(page, "ACCEPTED");
  await openActor(page, actorId, name);
  await beginActorAct(page, name, "people.grant", "en");
  const owner = page.locator('input[name="input:role"][value="OWNER"]');
  await expect(owner).toHaveCount(0);
  await assertHumanOnlyBoundary(page, actorId);
  // ActorId resolution keeps absent and inaccessible subjects non-disclosing.
  const missing = await browserRequest(page, "/api/operation.preview", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      "X-ClaimGrind-Antiforgery": await sessionToken(page),
    },
    body: JSON.stringify({
      operationId: mintOperationId(),
      task: "people.grant",
      binding: { kind: "PEOPLE", actorId: randomUUID(), expectedRevision: 1 },
      inputs: { "input:role": "CASE_READER", "input:scope": { kind: "INSTALLATION" } },
    }),
  });
  expect(missing.status).toBe(200);
  expect(missing.payload).toMatchObject({
    outcome: {
      kind: "REJECTED",
      rejection: {
        code: "ACTOR_UNKNOWN",
      },
    },
  });
  // Close the untouched grant and person dialogs through their actual controls, then exercise a rendered admission refusal.
  await page
    .getByRole("dialog")
    .getByRole("button", {
      name: "Close",
      exact: true,
    })
    .first()
    .click();
  await page
    .getByRole("dialog", {
      name,
      exact: true,
    })
    .getByRole("button", {
      name: "Close",
      exact: true,
    })
    .first()
    .click();
  await openAdmission(page, source.issuer, subject, name, reference);
  await submitPeople(page, "REJECTED");
  await expect(page.getByRole("dialog").getByRole("alert")).toContainText(
    "This account is already registered.",
  );
  await expectAccessible(page);
});
