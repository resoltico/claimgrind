import { observedAccess, acceptedSubject, workRequest } from "./work-workflow";
import type { ResponseFor, OperationTaskDefinition } from "@contracts/client";

import { type Language, defaults } from "../src/presentation/preferences";

import { createPresenter } from "../src/presentation/presenter";
import {} from "./localization-support";
import { registration } from "../tests/support/inputs";
import { showExactLookup } from "./workspace-navigation";
import { fillBusinessField, fillNamedField } from "./typed-entry";
import { expect, type Page, type Response } from "@playwright/test";
import { isHostFailure } from "../src/protocol/client";
import type { ServiceResponse } from "../src/protocol/types";
import { progress } from "./session-helpers";
import { retainResponseBodies } from "./response-bodies";
import { expectCaseReadsSettled } from "./case-readiness";
export type ReviewIdentity = Readonly<{
  operationId: string;
}>;
const fill = async (page: Page, values: Readonly<Record<string, string>>): Promise<void> => {
  for (const [label, value] of Object.entries(values)) {
    const stage = label
      .toLowerCase()
      .replace(/[^a-z0-9]+/gu, "-")
      .slice(0, 58);
    await progress(`fill-${stage}`);
    await fillNamedField(page, label, value);
  }
};
type SubmitOutcome = ServiceResponse<"operation.execute">["outcome"];
const submitFailureCategory = (outcome: SubmitOutcome): string => outcome.kind;
const responseJson = async (response: Response, phase: "SUBMIT" | "PREVIEW"): Promise<unknown> => {
  let text: string;
  try {
    text = await response.text();
  } catch {
    throw new Error(`E2E_${phase}_HTTP_${response.status()}_BODY_UNAVAILABLE`);
  }
  try {
    return JSON.parse(text) as unknown;
  } catch {
    throw new Error(`E2E_${phase}_HTTP_${response.status()}_INVALID_JSON`);
  }
};
const refuseSubmitHttp = async (response: Response): Promise<never> => {
  const status = response.status();
  const failure = await responseJson(response, "SUBMIT");
  const classification = isHostFailure(failure, status)
    ? `${failure.hostFailure.code}_${failure.hostFailure.phase ?? "NONE"}`
    : "UNCLASSIFIED_NONE";
  throw new Error(`E2E_SUBMIT_HTTP_${status}_${classification}`);
};
type CaseReadback = Extract<
  ResponseFor<"case.get", "DATA">["outcome"],
  { kind: "SUCCEEDED" }
>["data"];
type CaseOrPartyReceipt = Extract<
  Awaited<ReturnType<typeof acceptedSubject>>,
  { kind: "CASE" | "PARTY" }
>;
const expectAcceptedRevision = (current: CaseReadback, subject: CaseOrPartyReceipt) => {
  expect(current.caseId).toBe(subject.caseId);
  if (subject.kind === "CASE") {
    expect(current.revision).toBe(subject.revision);
  } else {
    const party = current.parties.find(({ partyId }) => partyId === subject.partyId);
    expect(party?.revision).toBe(subject.act === "party.remove" ? undefined : subject.revision);
  }
};

export const recordReviewed = async (page: Page): Promise<void> => {
  // Callers can supply an authenticated page without using openApplication's setup.
  await retainResponseBodies(page);
  const confirmed = page.getByRole("dialog").locator("button[data-confirm-operation]");
  await expect(confirmed).toHaveCount(1);
  await expect(confirmed).toBeVisible();
  await expect(confirmed).toBeEnabled();
  const responseEvent = page.waitForResponse(
    (response) => new URL(response.url()).pathname === "/api/operation.execute",
    {
      timeout: 10_000,
    },
  );
  await progress("submit-dispatch");
  await confirmed.click();
  const response = await responseEvent;
  if (response.status() !== 200) {
    await refuseSubmitHttp(response);
  }
  const operationExecuteReply = (await responseJson(response, "SUBMIT")) as ResponseFor<
    "operation.execute",
    "HUMAN"
  >;
  if (operationExecuteReply.representation !== "HUMAN") {
    throw new Error("E2E_SUBMIT_PROTOCOL_FAILURE");
  }
  const { outcome } = operationExecuteReply;
  if (outcome.kind !== "ALREADY_ACCEPTED" && outcome.kind !== "ACCEPTED") {
    throw new Error(`E2E_SUBMIT_${submitFailureCategory(outcome)}`);
  }
  await expect(page.locator("#case-detail-title")).toBeVisible();
  await expectCaseReadsSettled(page);
  const receipt = outcome.document;
  if (receipt.subject.kind !== "RECEIPT") {
    throw new Error("Receipt subject required");
  }
  const subject = await acceptedSubject(
    page,
    receipt.subject.operationId,
    observedAccess(response.request()),
  );
  if (subject.kind !== "CASE" && subject.kind !== "PARTY") {
    throw new Error("Expected a case or party receipt.");
  }
  // An access refresh may mask transient feedback; independently verify the accepted revision.
  const current = await workRequest(page, "case.get", {
    target: {
      kind: "ID",
      caseId: subject.caseId,
    },
  });
  if (current.outcome.kind !== "SUCCEEDED") {
    throw new Error("Expected authorized case readback.");
  }
  expectAcceptedRevision(current.outcome.data, subject);
  const { state } = current.outcome.data;
  const policyRecorded = state.kind !== "ERASED" && Boolean(state.fields.registration.policyNumber);
  await expect(
    page.locator(".case-workspace .entries-view [data-entry='policyNumber']"),
  ).toHaveCount(receipt.disclosure === "CURRENT" && policyRecorded ? 1 : 0);
  await expectCaseReadsSettled(page);
  await progress("accepted-receipt");
};
export const startOpen = async (
  page: Page,
  incidentMarker?: string,
  title = "Open a case",
): Promise<void> => {
  await retainResponseBodies(page);
  await progress("start-open");
  const failures: string[] = [];
  const bodies: Promise<void>[] = [];
  const failedAsset = (response: Response) => {
    const path = new URL(response.url()).pathname;
    if (path.startsWith("/assets/") && response.status() >= 400) {
      failures.push(`${path}: ${response.status()}, ${response.headers()["content-type"]}`);
      bodies.push(
        response
          .text()
          .then((body) => {
            failures.push(body.slice(0, 512));
          })
          .catch(() => {
            failures.push("Response body unavailable");
          }),
      );
    }
  };
  page.on("response", failedAsset);
  await page
    .getByRole("link", { name: title, exact: true })
    .or(page.locator(".phone-app-bar").getByRole("button", { name: title, exact: true }))
    .filter({ visible: true })
    .click();
  await progress("open-editor");
  await page
    .getByRole("heading", {
      name: title,
      exact: true,
    })
    .or(
      page.getByRole("button", {
        name: "Retry loading",
        exact: true,
      }),
    )
    .first()
    .waitFor({
      state: "visible",
    });
  page.off("response", failedAsset);
  await Promise.all(bodies);
  if (
    await page
      .getByRole("button", {
        name: "Retry loading",
        exact: true,
      })
      .isVisible()
  ) {
    throw new Error(`E2E_EDITOR_LOAD_FAILURE ${failures.join("; ")}`);
  }
  const authored = registration({
    incidentDate: "2026-09-01",
    policyNumber: "Synthetic claimant",
    claimedAmount: "1200.50",
  });
  for (const [name, value] of Object.entries(authored)) {
    if (value !== null) {
      await fillBusinessField(page, name, value);
    }
  }
  if (incidentMarker !== undefined) {
    await fillBusinessField(page, "incidentDescription", incidentMarker);
  }
  await progress("open-filled");
};

/** Reveal the offered global actions without opening an operation or sending a mutation. */
const caseActionMenuTrigger = (page: Page) =>
  page.locator(".subject-header-actions button[aria-haspopup]").filter({ visible: true });

export const showCaseActionMenu = async (page: Page): Promise<void> => {
  const more = caseActionMenuTrigger(page);
  if ((await more.count()) > 0 && (await more.getAttribute("aria-expanded")) !== "true") {
    await more.click();
  }
};

/** Reveal a supplied case action and verify that its visible caption is its accessible name. */
export const caseActionButton = async (
  page: Page,
  kind: Extract<OperationTaskDefinition, { subject: "CASE" }>["id"],
  language: Language,
) => {
  await expect(page.getByRole("dialog")).toHaveCount(0);
  const p = createPresenter({ ...defaults, language });
  const primary = page
    .locator(
      `.case-detail button[data-act="${kind}"], .phone-primary-action button[data-act="${kind}"]`,
    )
    .filter({ visible: true });
  const more = caseActionMenuTrigger(page);
  await primary.or(more).first().waitFor({ state: "visible", timeout: 10_000 });
  let control = primary;
  if (!(await primary.isVisible())) {
    await expect(more).toHaveAccessibleName(p.text("ui.moreCaseActions"));
    await showCaseActionMenu(page);
    control = page.getByRole("menuitem").and(page.locator(`[data-menu-item="${kind}"]`));
  }
  await expect(control).toHaveCount(1);
  await expect(control).toBeEnabled();
  expect(
    await control.evaluate((element) => element.closest("[inert], [aria-hidden=true]") === null),
  ).toBe(true);
  const label = (await control.getAttribute("aria-label")) ?? (await control.textContent())?.trim();
  expect(label).toBeTruthy();
  await expect(control).toHaveAccessibleName(label!);
  return control;
};
export const startAct = async (
  page: Page,
  kind: Extract<OperationTaskDefinition, { subject: "CASE" }>["id"],
  language: Language,
): Promise<void> => {
  await (
    await caseActionButton(page, kind, language)
  ).click({
    timeout: 10_000,
  });
};
export const startClose = async (page: Page): Promise<void> => {
  await startAct(page, "case.close", "en");
  await page.getByRole("radio", { name: "Other", exact: true }).check();
};

export const reviewDraft = async (
  page: Page,
  values: Readonly<Record<string, string>> = {},
): Promise<ReviewIdentity> => {
  await retainResponseBodies(page);
  await fill(page, values);
  await progress("preview-dispatch");
  const event = page.waitForResponse((response) =>
    response.url().endsWith("/api/operation.preview"),
  );
  await page
    .getByRole("button", {
      name: "Review changes",
    })
    .click();
  const response = await event;
  const operationPreviewReply = (await responseJson(response, "PREVIEW")) as ResponseFor<
    "operation.preview",
    "HUMAN"
  >;
  if (response.status() !== 200 || operationPreviewReply.representation !== "HUMAN") {
    throw new Error("E2E_PREVIEW_PROTOCOL_FAILURE");
  }
  const { outcome } = operationPreviewReply;
  if (outcome.kind !== "REVIEWED") {
    throw new Error("E2E_REVIEW_UNAVAILABLE");
  }
  const posted: unknown = response.request().postDataJSON();
  if (
    typeof posted !== "object" ||
    posted === null ||
    !("operationId" in posted) ||
    typeof posted.operationId !== "string"
  ) {
    throw new Error("Missing request identity.");
  }
  const { operationId } = posted;
  const identity = {
    operationId,
  };
  const dialog = page.getByRole("dialog").filter({
    has: page.locator("button[data-confirm-operation]"),
  });
  await expect(dialog).toContainText(operationId);
  await progress("review-visible");
  return identity;
};
const submit = async (page: Page): Promise<void> => {
  await recordReviewed(page);
  await progress("returned-to-case");
};

/** Complete an English case form; localized action-only callers use startAct with their language. */
export const completeAct = async (
  page: Page,
  kind: Extract<OperationTaskDefinition, { subject: "CASE" }>["id"],
  values: Readonly<Record<string, string>> = {},
): Promise<ReviewIdentity> => {
  await startAct(page, kind, "en");
  const identity = await reviewDraft(page, values);
  await submit(page);
  await expect(page.locator("#case-detail-title")).toBeVisible();
  return identity;
};
export const openCase = async (
  page: Page,
  incidentMarker: string,
): Promise<ReviewIdentity & { caseReference: string }> => {
  await startOpen(page, incidentMarker);
  const identity = await reviewDraft(page);
  await submit(page);
  await expect(page.locator("#case-detail-title")).toBeVisible();
  await progress("open-detail");
  await expect(
    page.locator(".case-workspace .entries-view [data-entry='policyNumber']"),
  ).toBeVisible();
  return { ...identity, caseReference: await page.locator("#case-detail-title").innerText() };
};
export const lookupCase = async (page: Page, reference: string): Promise<void> => {
  const input = await showExactLookup(page);
  await input.fill(reference);
  await input.press("Enter");
};
