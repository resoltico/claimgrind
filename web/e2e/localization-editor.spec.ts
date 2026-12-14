import { prefixedInputs } from "../tests/support/submission-inputs";
import { type ResponseFor } from "@contracts/client";
import { operationId as mintOperationId } from "../src/operation/operationId";
import { registration } from "../tests/support/inputs";
import { fillBusinessField } from "./typed-entry";
import { expectInputRefusal, humanFormatIssues } from "./input-refusal-expectations";
import { randomUUID } from "node:crypto";
import { expect, test, type Page } from "./fixtures";
import { startOpen } from "./case-workflow";
import {
  expectAccessible,
  openAuthenticated,
  browserRequest,
  sessionToken,
} from "./session-helpers";
import {
  expectKeyboardContained,
  confirmReview,
  pauseJsonReply,
  expectBusinessFormatRefusal,
  reviewFrom,
  selectFormat,
  requestLanguage,
  selectLanguage,
  trackForegroundRequests,
  ui,
} from "./localization-support";

// Literal GUI-copy oracles distinguish widget hints, optional wire rules and diagnostic registers.
const widgetHints = {
  en: {
    incidentDate: "When the incident happened.",
    policyNumber: "The policy number used by the insurer.",
  },
  lv: {
    incidentDate: "Kad notika notikums.",
    policyNumber: "Apdrošinātāja izmantotais polises numurs.",
  },
  ar: {
    incidentDate: "متى وقعت الواقعة.",
    policyNumber: "رقم وثيقة التأمين الذي تستخدمه شركة التأمين.",
  },
} as const;
const unacceptedCase = async (page: Page) => {
  const reply = await browserRequest(page, "/api/case.get", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      "X-ClaimGrind-Antiforgery": await sessionToken(page),
    },
    body: JSON.stringify({
      target: {
        kind: "REFERENCE",
        caseReference: "CC-7K3M-Q8T2-PW6D-X9HR-49",
      },
    }),
  });
  const caseGetReply = reply.payload as ResponseFor<"case.get", "DATA">;
  if (reply.status !== 200 || caseGetReply.representation !== "DATA") {
    throw new Error("E2E_UNACCEPTED_CASE_READ_INVALID");
  }
  expect(caseGetReply.outcome.kind).toBe("REJECTED");
  if (caseGetReply.outcome.kind === "REJECTED") {
    expect(caseGetReply.outcome.rejection.code).toBe("RESOURCE_UNAVAILABLE");
  }
};
// Segmented dates cannot author malformed text; the API still has to reject it.
const malformedCalendarBoundary = async (page: Page, reference: string) => {
  for (const incidentDate of ["2026-02-30", "٢٠٢٦-٠٩-٠١"]) {
    const reply = await browserRequest(page, "/api/operation.preview", {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        "X-ClaimGrind-Antiforgery": await sessionToken(page),
      },
      body: JSON.stringify({
        operationId: mintOperationId(),
        task: "case.open",
        binding: { kind: "CASE", expectedRevision: 0 },
        inputs: {
          ...prefixedInputs(
            "field:",
            registration({
              incidentDate,
              policyNumber: reference,
            }),
            true,
          ),
        },
      }),
    });
    expect(reply.status).toBe(200);
    const operationPreviewReply = reply.payload as ResponseFor<"operation.preview", "DATA">;
    if (
      operationPreviewReply.representation !== "DATA" ||
      operationPreviewReply.outcome.kind !== "REJECTED"
    ) {
      throw new Error("Expected malformed calendar refusal.");
    }
    expect(operationPreviewReply.outcome.rejection).toEqual({
      code: "INVALID_INPUT",
      action: "CORRECT_INPUT",
      issues: [
        {
          input: "field:incidentDate",
          code: "CALENDAR_DATE_REQUIRED",
          row: null,
        },
      ],
    });
  }
};
const invalidCalendar = async (page: Page, requests: string[], language: "en" | "lv" | "ar") => {
  await expectBusinessFormatRefusal(page, "incidentDate", "CALENDAR_DATE_REQUIRED", () =>
    page
      .getByRole("button", {
        name: ui(language, "label.reviewTitle"),
        exact: true,
      })
      .click(),
  );
  await expect(page.locator("[data-error-summary]")).toBeFocused();
  await page.locator("[data-error-summary]").getByRole("link").click();
  await expect(
    page.locator('[data-field-name="incidentDate"]').getByRole("spinbutton").first(),
  ).toBeFocused();
  await expect(
    page.locator('[data-field-name="incidentDate"]').getByRole("spinbutton").first(),
  ).toHaveAttribute("aria-invalid", "true");
  await expectInputRefusal(
    page,
    page.locator('[data-field-name="incidentDate"]').getByRole("spinbutton").first(),
    language,
    {
      meaning: widgetHints[language].incidentDate,
      issue: humanFormatIssues.CALENDAR_DATE_REQUIRED[language],
    },
  );
  const date = page.locator('[data-field-name="incidentDate"]');
  await expect(date.getByRole("spinbutton").first()).not.toHaveAccessibleDescription(/YYYY/u);
  await expect(date.locator(".field-rule")).toHaveCount(0);
  await expect(date.locator(".field-help")).toHaveCount(0);
  await expect(date.locator('input[type="hidden"]')).toHaveValue("");
  await expect(page.locator('input[data-field-name="policyNumber"]')).toHaveValue(
    "A\u0308 / العربية",
  );
  expect(requests).toEqual(["POST /api/operation.preview"]);
  await expect(page.locator(".page > .status-banner[data-tone=success]")).toHaveCount(0);
  await expectAccessible(page);
};
const policyRefusal = async (page: Page, requests: string[], language: "en" | "lv" | "ar") => {
  const name = page.locator('input[data-field-name="policyNumber"]');
  const authored = `A\u0308 / العربية${"x".repeat(81)}`;
  await fillBusinessField(page, "incidentDate", "2026-09-01");
  await name.fill(authored);
  const pending = await pauseJsonReply(page, "operation.preview");
  try {
    await page
      .getByRole("button", {
        name: ui(language, "label.reviewTitle"),
        exact: true,
      })
      .click();
    const { outcome } = (await pending.ready).reply;
    expect(outcome.kind).toBe("REJECTED");
    if (outcome.kind === "REJECTED") {
      if (outcome.rejection.kind !== "INPUT") {
        throw new Error("Expected semantic input issues.");
      }
      expect(outcome.rejection.advice.action).toBe("CORRECT_INPUT");
      expect(outcome.rejection.issues).toHaveLength(1);
      expect(outcome.rejection.issues[0]).toMatchObject({
        input: "field:policyNumber",
        row: null,
        message: {
          messageId: "diagnostic.TOO_LONG",
          arguments: [
            {
              key: "maximumCharacters",
              value: {
                kind: "COUNT",
                value: 80,
              },
            },
          ],
        },
      });
    }
    pending.release();
    await expect(page.locator("[data-error-summary]")).toBeFocused();
    await page.locator("[data-error-summary]").getByRole("link").click();
    await expect(name).toBeFocused();
    await expect(name).toHaveAttribute("aria-invalid", "true");
    const policyText = {
      lv: "Izmantojiet ne vairāk kā 80 rakstzīmes.",
      ar: "استخدم \u206880\u2069 حرفًا كحد أقصى.",
      en: "Use at most 80 characters.",
    };
    await expectInputRefusal(page, name, language, {
      meaning: widgetHints[language].policyNumber,
      issue: policyText[language],
    });
    await expect(name).toHaveAttribute("aria-invalid", "true");
    await expect(name).toHaveValue(authored);
    expect(requests).toEqual(["POST /api/operation.preview", "POST /api/operation.preview"]);
  } finally {
    pending.release();
  }
};
for (const language of ["en", "lv", "ar"] as const) {
  test(`preserves authored Unicode and cleared calendar input with real ${language} policy refusals`, async ({
    page,
  }) => {
    const reference = `LOCALE-VALIDATE-${randomUUID().slice(0, 8)}`;
    await openAuthenticated(page);
    await selectLanguage(page, language);
    await startOpen(page, reference, ui(language, "task.case.open.label"));
    await malformedCalendarBoundary(page, reference);
    const name = page.locator('input[data-field-name="policyNumber"]');
    await name.fill("A\u0308 / العربية");
    await fillBusinessField(page, "incidentDate", "");
    await name.evaluate((element: HTMLInputElement) => {
      element.setSelectionRange(1, 3);
    });
    const originalNode = await name.elementHandle();
    const requests = trackForegroundRequests(page);
    await invalidCalendar(page, requests, language);
    expect(await name.evaluate((element, prior) => element === prior, originalNode)).toBe(true);
    await policyRefusal(page, requests, language);
    await expectAccessible(page);
    await unacceptedCase(page);
    expect(requests.filter((request) => request === "POST /api/operation.execute")).toEqual([]);
  });
}
test("an in-flight language activation preserves an open review awaiting explicit consent and frozen bytes", async ({
  page,
}) => {
  await openAuthenticated(page);
  await selectFormat(page, "ar-EG");
  const languageReady = Promise.withResolvers<void>();
  const languageRelease = Promise.withResolvers<void>();
  const languageAsset = "**/assets/catalogs/lv.*.json";
  await page.route(languageAsset, async (route) => {
    languageReady.resolve();
    await languageRelease.promise;
    await route.continue();
  });
  let releasePreview: (() => void) | null = null;
  try {
    await requestLanguage(page, "lv");
    await languageReady.promise;
    await startOpen(page, `LOCALE-REVIEW-${randomUUID().slice(0, 8)}`);
    await fillBusinessField(page, "claimedAmount", "١٬٢٠٠٫٥٠");
    const requests = trackForegroundRequests(page);
    const pending = await pauseJsonReply(page, "operation.preview");
    releasePreview = pending.release;
    const review = page.getByRole("button", {
      name: "Review changes",
      exact: true,
    });
    await review.click();
    const captured = await pending.ready;
    const identity = reviewFrom(captured.reply, captured.bytes);
    pending.release();
    const dialog = page.getByRole("dialog");
    await expect(dialog).toBeVisible();
    const originalDialog = await dialog.elementHandle();
    const confirmation = dialog.locator("button[data-confirm-operation]");
    await expect(confirmation).toHaveAccessibleName("Open a case");
    await expect(dialog.getByRole("checkbox")).toHaveCount(0);
    await confirmReview(page);
    await expectKeyboardContained(page, dialog);
    await expect(dialog.locator(".settings-panel")).toHaveCount(0);
    languageRelease.resolve();
    await expect(page.locator("html")).toHaveAttribute("lang", "lv");
    expect(await dialog.evaluate((element, prior) => element === prior, originalDialog)).toBe(true);
    await expect(confirmation).toBeEnabled();
    await expect(confirmation).toHaveAccessibleName(ui("lv", "task.case.open.label"));
    await expect(dialog).toContainText(identity.operationId);
    expect(requests).toEqual(["POST /api/operation.preview"]);
    await expectAccessible(page);
    await dialog
      .getByRole("button", {
        name: ui("lv", "ui.returnToEdit"),
        exact: true,
      })
      .click();
    await expect(dialog.locator('button[type="submit"]')).toBeFocused();
  } finally {
    languageRelease.resolve();
    releasePreview?.();
    await page.unroute(languageAsset);
  }
});
