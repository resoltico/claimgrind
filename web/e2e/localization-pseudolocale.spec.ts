import { acceptedSubject, workRequest } from "./work-workflow";
import type { ResponseFor } from "@contracts/client";
import { acceptanceBanner, expectCaseReadsSettled, openAcceptedReceipt } from "./case-readiness";

import { fillBusinessField } from "./typed-entry";
import { registration } from "../tests/support/inputs";
import { expect, test, type Page } from "./fixtures";
import { openAuthenticated, expectAccessible } from "./session-helpers";
import {
  seedPresentation,
  selectLanguage,
  pauseJsonReply,
  reviewFrom,
  confirmReview,
  noHorizontalOverflow,
  trackForegroundRequests,
  ui,
} from "./localization-support";
const startPseudo = async (page: Page) => {
  await seedPresentation(page, "en-XA", "ar-EG");
  await openAuthenticated(page, "⟦Cààsëës⟧");
  await page.locator("#open-case").click();
  const values = {
    ...registration({
      policyNumber: "A\u0308 العربية\u200D",
      claimedAmount: "١٫٠٠",
    }),
  };
  for (const [name, value] of Object.entries(values)) {
    if (value !== null) {
      await fillBusinessField(page, name, value);
    }
  }
  const pending = await pauseJsonReply(page, "operation.preview");
  await page.getByRole("dialog").locator('button[type="submit"]').click();
  const captured = await pending.ready;
  const identity = reviewFrom(captured.reply, captured.bytes);
  pending.release();
  await confirmReview(page);
  return {
    values,
    identity,
    bytes: captured.bytes,
  };
};
test("authors and prepares in seeded pseudolocale then restores the frozen review and exact draft through Settings", async ({
  page,
}) => {
  const { values, identity, bytes } = await startPseudo(page);
  const requests = trackForegroundRequests(page);
  await page.setViewportSize({
    width: 320,
    height: 720,
  });
  // The shell mounts its compact controls when the media-query change reaches React.
  await expect(page.locator(".phone-app-bar")).toBeAttached();
  await noHorizontalOverflow(page, "narrow");
  await expectAccessible(page);
  await selectLanguage(page, "ar");
  // Settings parks the same operation model while the modal portal closes; restoring it creates a visible dialog node.
  const dialog = page.getByRole("dialog", {
    name: ui("ar", "task.case.open.label"),
    exact: true,
  });
  await expect(dialog).toBeVisible();
  await expect(dialog.locator("button[data-confirm-operation]")).toBeEnabled();
  await expect(dialog.getByRole("checkbox")).toHaveCount(0);
  await dialog.locator(".screen-details > summary").click();
  await expect(dialog.locator(".screen-details")).toContainText(identity.operationId);
  expect(requests).toHaveLength(0);
  await dialog
    .getByRole("button", {
      name: ui("ar", "ui.returnToEdit"),
      exact: true,
    })
    .click();
  for (const [name, value] of Object.entries(values)) {
    if (value === null) {
      continue;
    }
    const field = dialog.locator(`[data-field-name="${name}"]`);
    const segments = field.getByRole("spinbutton");
    await expect(
      (await segments.count()) > 0 ? field.locator('input[type="hidden"]') : field,
    ).toHaveValue(value);
  }
  expect(requests).toHaveLength(0);
  // A deliberate new preview independently checks unchanged authored bytes after the route detour.
  const pending = await pauseJsonReply(page, "operation.preview");
  try {
    await dialog
      .getByRole("button", {
        name: ui("ar", "label.reviewTitle"),
        exact: true,
      })
      .click();
    const repeated = await pending.ready;
    const next = reviewFrom(repeated.reply, repeated.bytes);
    expect(next.operationId).not.toBe(identity.operationId);
    expect(JSON.parse(repeated.bytes.toString())).toEqual({
      ...JSON.parse(bytes.toString()),
      operationId: next.operationId,
    });
  } finally {
    pending.release();
  }
  expect(requests).toEqual(["POST /api/operation.preview"]);
  await page.locator('[role="dialog"] [data-open-settings]').click();
  await expect(page.locator(".settings-panel")).toBeVisible();
  await expect(page.locator('.settings-panel input[value="en-XA"]')).toHaveCount(0);
});
test("keeps expanded accepted-value layout and canonical clipboard on the normal published bytes", async ({
  page,
}) => {
  const { bytes } = await startPseudo(page);
  const accepted = page.waitForResponse(
    (response) => new URL(response.url()).pathname === "/api/operation.execute",
  );
  await page.getByRole("dialog").locator("button[data-confirm-operation]").click();
  const response = await accepted;
  expect(response.request().postDataBuffer()?.equals(bytes)).toBe(true);
  const operationExecuteReply = (await response.json()) as ResponseFor<
    "operation.execute",
    "HUMAN"
  >;
  if (
    operationExecuteReply.representation !== "HUMAN" ||
    operationExecuteReply.outcome.kind !== "ACCEPTED" ||
    operationExecuteReply.outcome.document.disclosure !== "CURRENT"
  ) {
    throw new Error("E2E_PSEUDO_ACCEPTED_CASE_MISSING");
  }
  await expectCaseReadsSettled(page);
  const subject = await acceptedSubject(page, operationExecuteReply.operationId);
  if (subject.kind !== "CASE") {
    throw new Error("Case receipt required");
  }
  const current = await workRequest(page, "case.get", {
    target: {
      kind: "ID",
      caseId: subject.caseId,
    },
  });
  if (current.outcome.kind !== "SUCCEEDED" || current.outcome.data.state.kind === "ERASED") {
    throw new Error("Expected authorized financial readback.");
  }
  expect(current.outcome.data.state.fields.registration.claimedAmount).toBe("1");
  await expect(page.locator("section.case-detail")).toBeVisible();
  await expect(acceptanceBanner(page)).toBeVisible();
  await page.setViewportSize({
    width: 320,
    height: 720,
  });
  await expect(page.locator(".phone-app-bar")).toBeAttached();
  await noHorizontalOverflow(page, "narrow");
  await expectAccessible(page);
  await page.setViewportSize({
    width: 320,
    height: 450,
  });
  await noHorizontalOverflow(page, "zoom");
  await page.evaluate(() =>
    Object.defineProperty(navigator, "clipboard", {
      configurable: true,
      value: {
        writeText: () => Promise.reject(new Error("Synthetic clipboard denial")),
      },
    }),
  );
  const receipt = await openAcceptedReceipt(page);
  await receipt.locator('[data-region="DETAILS"] > summary').click();
  const operation = receipt.locator("[data-entry=operationId]");
  await operation.getByRole("button").focus();
  await operation.getByRole("button").click();
  await expect(operation.getByRole("textbox")).toHaveValue(operationExecuteReply.operationId);
  await page.keyboard.press("Escape");
  await expect(receipt).toHaveCount(0);
  const toast = await acceptanceBanner(page).textContent();
  await selectLanguage(page, "en");
  await expect(page.locator("#case-detail-title")).toHaveText(subject.caseReference);
  expect(toast).not.toBeNull();
  await expect(page.locator('.entries-view [data-entry="claimedAmount"] bdi').first()).toHaveText(
    "١٫٠٠ EUR",
  );
});
