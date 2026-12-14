import type { ResponseFor } from "@contracts/client";
import { expectCaseReadsSettled, expectReceiptReadSettled } from "./case-readiness";
import { operationId as mintOperationId } from "../src/operation/operationId";
import { fillBusinessField } from "./typed-entry";
import { expectInputRefusal, issueMeanings, humanFormatIssues } from "./input-refusal-expectations";
import { type Page, expect, test } from "./fixtures";
import { randomUUID } from "node:crypto";

import { openCase, startOpen, startAct, startClose } from "./case-workflow";
import { openAuthenticated, browserRequest, sessionToken, installationId } from "./session-helpers";
import {
  confirmReview,
  pauseJsonReply,
  expectBusinessFormatRefusal,
  trackForegroundRequests,
  selectLanguage,
  selectFormat,
  ui,
} from "./localization-support";
const forgedCorrection = async (page: Page, reference: string) => {
  const antiforgery = await sessionToken(page);
  const reply = await browserRequest(page, "/api/operation.execute", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      "X-ClaimGrind-Antiforgery": antiforgery,
      "ClaimGrind-Installation": await installationId(page, antiforgery),
    },
    body: JSON.stringify({
      operationId: mintOperationId(),
      task: "case.correct",
      binding: {
        kind: "CASE",
        target: {
          kind: "REFERENCE",
          caseReference: reference,
        },
        expectedRevision: 2,
      },
      inputs: { "group:decision": "CLEAR" },
    }),
  });
  expect(reply.status).toBe(200);
  const operationExecuteReply = reply.payload as ResponseFor<"operation.execute", "DATA">;
  if (operationExecuteReply.representation !== "DATA") {
    throw new Error("Expected typed correction refusal.");
  }
  const { outcome } = operationExecuteReply;
  expect(outcome.kind).toBe("REJECTED");
  if (outcome.kind === "REJECTED") {
    expect(outcome.rejection.code).toBe("CORRECTION_REQUIRES_EXISTING_VALUE");
  }
};
const reviewDecimal = async (page: Page, language: "en" | "lv" | "ar") => {
  const samples = {
    en: ["en-GB", "0.10"],
    lv: ["lv-LV", "0,10"],
    ar: ["ar-EG", "٠٫١٠"],
  } as const;
  const [locale, amount] = samples[language];
  await selectFormat(page, locale);
  await fillBusinessField(page, "claimedAmount", amount);
  const sent = page.waitForRequest((request) => request.url().endsWith("/api/operation.preview"));
  const pending = page.waitForResponse((response) =>
    response.url().endsWith("/api/operation.preview"),
  );
  await page
    .getByRole("button", {
      name: ui(language, "label.reviewTitle"),
      exact: true,
    })
    .click();
  const draft: unknown = (await sent).postDataJSON();
  expect(draft).toMatchObject({ task: "case.open", inputs: { "field:claimedAmount": "0.10" } });
  const operationPreviewReply = (await (await pending).json()) as ResponseFor<
    "operation.preview",
    "HUMAN"
  >;
  if (operationPreviewReply.representation !== "HUMAN") {
    throw new Error("Expected typed review.");
  }
  expect(operationPreviewReply.outcome.kind).toBe("REVIEWED");
};
for (const language of ["en", "lv", "ar"] as const) {
  test(`normalizes declared locale amounts and refuses malformed syntax in ${language}`, async ({
    page,
  }) => {
    await openAuthenticated(page);
    await startOpen(page, `SYNTAX-${randomUUID().slice(0, 8)}`);
    await selectLanguage(page, language);
    await selectFormat(page, "en-GB");
    const requests = trackForegroundRequests(page);
    for (const [name, value, diagnostic] of [
      ["claimedAmount", "00.10", "DECIMAL_FORMAT"],
      ["incidentDate", "", "CALENDAR_DATE_REQUIRED"],
      ["claimedCurrency", "ĀBC", "CURRENCY_FORMAT"],
    ] as const) {
      await fillBusinessField(page, name, value);
      const field = page.locator(`[data-field-name="${name}"]`);
      const control = name === "incidentDate" ? field.getByRole("spinbutton").first() : field;
      const before = requests.length;
      const submit = () =>
        page.getByRole("button", { name: ui(language, "label.reviewTitle"), exact: true }).click();
      if (diagnostic === "DECIMAL_FORMAT") {
        await submit();
      } else {
        await expectBusinessFormatRefusal(page, name, diagnostic, submit);
      }
      await expectInputRefusal(page, control, language, {
        meaning: issueMeanings[language][name],
        issue: humanFormatIssues[diagnostic][language],
      });
      await expect(page.locator("[data-error-summary]")).toBeFocused();
      await page.locator("[data-error-summary]").getByRole("link").click();
      await expect(control).toBeFocused();
      await expect(control).toHaveAttribute("aria-invalid", "true");
      expect(requests.slice(before)).toEqual(
        diagnostic === "DECIMAL_FORMAT" ? [] : ["POST /api/operation.preview"],
      );
      await expect(
        name === "incidentDate" ? field.locator('input[type="hidden"]') : control,
      ).toHaveValue(value);
      await expect(page.locator(".page > .status-banner[data-tone=success]")).toHaveCount(0);
      await page.locator('input[data-field-name="claimedAmount"]').fill("1200.50");
      await fillBusinessField(page, "incidentDate", "2026-09-01");
      await fillBusinessField(page, "claimedCurrency", "EUR");
    }
    await reviewDecimal(page, language);
  });
  test(`offers KEEP for missing recorded groups and refuses forged correction in ${language}`, async ({
    page,
  }) => {
    await openAuthenticated(page);
    const { caseReference: reference } = await openCase(
      page,
      `MISSING-${randomUUID().slice(0, 8)}`,
    );
    await startClose(page);
    // Close through the existing native workflow, then try to correct an absent decision.
    const first = await pauseJsonReply(page, "operation.preview");
    await page
      .getByRole("button", {
        name: "Review changes",
      })
      .click();
    await first.ready;
    first.release();
    await confirmReview(page);
    await page.getByRole("dialog").locator("button[data-confirm-operation]").click();
    await expect(page.locator("#case-detail-title")).toBeVisible();
    await expect(page.locator('.status-banner[data-tone="success"]')).toBeVisible();
    await expectCaseReadsSettled(page);
    await expectReceiptReadSettled(page);
    await expect(page.locator('.status-banner[data-tone="success"]')).toContainText("Case closed.");
    await startAct(page, "case.correct", "en");
    await expect(page.getByRole("dialog").locator("[data-open-settings]")).toBeVisible();
    await selectLanguage(page, language);
    const mode = page.locator('input[type="radio"][name="group:decision"]');
    await expect(mode).toHaveCount(0);
    await forgedCorrection(page, reference);
    await expect(mode).toHaveCount(0);
  });
}
