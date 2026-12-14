import { type ResponseFor, type RequestByEndpoint } from "@contracts/client";
import { operationId as mintOperationId } from "../src/operation/operationId";
import { startPeopleCreation, goToView } from "./workspace-navigation";
import { inputMessage } from "./input-accessibility-messages";
import { expectInputRefusal } from "./input-refusal-expectations";
import { randomUUID } from "node:crypto";
import { expect, test } from "./fixtures";
import {
  openAuthenticated,
  expectAccessible,
  browserRequest,
  sessionToken,
} from "./session-helpers";
import { syntheticPrincipals } from "./people-setup";
import { trackForegroundRequests } from "./localization-support";
import { recoveryRecords } from "./recovery-storage";
const operationId = (value: unknown): string => {
  const operationPreviewRequest = value as RequestByEndpoint["operation.preview"];
  return operationPreviewRequest.operationId;
};
test("context interruption recovers through an explicit in-page read retry", async ({ page }) => {
  await openAuthenticated(page);
  await page.route("**/api/context", (route) => route.abort("connectionfailed"));
  await page.reload();
  await expect(
    page.getByRole("button", {
      name: "Try again",
      exact: true,
    }),
  ).toBeVisible();
  await expect(
    page.getByRole("link", {
      name: "Cases",
      exact: true,
    }),
  ).toHaveCount(0);
  await page.unroute("**/api/context");
  await page
    .getByRole("button", {
      name: "Try again",
      exact: true,
    })
    .click();
  await expect(
    page.getByRole("heading", {
      name: "Cases",
      exact: true,
      level: 1,
    }),
  ).toBeVisible();
  await expectAccessible(page);
});
test("keyboard navigation focuses the editor and restores its invoking control on return", async ({
  page,
}) => {
  await openAuthenticated(page);
  const open = page.getByRole("link", {
    name: "Open a case",
    exact: true,
  });
  await open.focus();
  await page.keyboard.press("Enter");
  const editor = page.getByRole("dialog", {
    name: "Open a case",
    exact: true,
  });
  await expect(editor).toBeVisible();
  expect(await editor.evaluate((element) => element.contains(document.activeElement))).toBe(true);
  await editor
    .getByRole("button", {
      name: "Close",
      exact: true,
    })
    .first()
    .focus();
  await page.keyboard.press("Enter");
  await expect(editor).toHaveCount(0);
  await expect(
    page.getByRole("heading", {
      name: "Cases",
      exact: true,
      level: 1,
    }),
  ).toBeVisible();
  await expect(open).toBeFocused();
});
test("people refusal preserves authored input through Settings and needs a fresh review and explicit consent", async ({
  page,
}) => {
  await openAuthenticated(page);
  await goToView(page, "people");
  await expect(page.locator("#people-title")).toBeVisible();
  // This raw fixture is a separate client; let the app's bounded People/bootstrap reads settle.
  await page.waitForLoadState("networkidle");
  const source = await syntheticPrincipals();
  const subjectValue = `repair-${randomUUID()}`;
  const profileName = "Authored repair candidate";
  const executions: string[] = [];
  page.on("request", (request) => {
    if (new URL(request.url()).pathname === "/api/operation.execute") {
      executions.push(request.postData() ?? "");
    }
  });
  // The sole issuer is fixed in the UI. Preserve the original empty-issuer boundary through a real API preview.
  const rawIssuer = await browserRequest(page, "/api/operation.preview", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      "X-ClaimGrind-Antiforgery": await sessionToken(page),
    },
    body: JSON.stringify({
      operationId: mintOperationId(),
      task: "people.admit",
      binding: { kind: "PEOPLE", expectedRevision: 0 },
      inputs: {
        "input:principal.kind": "HUMAN",
        "input:principal.issuer": "",
        "input:principal.subject": subjectValue,
        "input:profile.displayName": profileName,
        "input:grants": [{ "input:role": "CASE_READER", "input:scope": { kind: "INSTALLATION" } }],
      },
    }),
  });
  if (rawIssuer.status !== 200) {
    throw new Error(`E2E_WORK_READBACK_HTTP_${rawIssuer.status}_RAW_ISSUER_PREVIEW`);
  }
  expect(rawIssuer.status).toBe(200);
  expect(rawIssuer.payload).toMatchObject({
    outcome: {
      kind: "REJECTED",
      rejection: {
        code: "INVALID_INPUT",
        action: "CORRECT_INPUT",
        issues: [
          {
            input: "input:principal.issuer",
            code: "TEXT_REQUIRED",
            row: null,
          },
        ],
      },
    },
  });
  const requests = trackForegroundRequests(page);
  await startPeopleCreation(page);
  const editor = page.getByRole("dialog", {
    name: "Add from access request",
    exact: true,
  });
  const issuer = editor.locator('[name="input:principal.issuer"]');
  const subject = editor.locator('[name="input:principal.subject"]');
  const profile = editor.locator('[name="input:profile.displayName"]');
  await expect(issuer).toHaveValue(source.issuer);
  await expect(issuer).toBeEnabled();
  await profile.fill(profileName);
  await subject.fill(subjectValue);
  await editor
    .getByRole("radio", {
      name: "Case reader",
      exact: true,
    })
    .check();
  await editor.getByRole("radio", { name: "All cases", exact: true }).check();
  await subject.fill("");
  const first = page.waitForResponse((reply) => reply.url().endsWith("/api/operation.preview"));
  await editor
    .getByRole("button", {
      name: "Review changes",
      exact: true,
    })
    .click();
  const response = await first;
  expect(response.status()).toBe(200);
  const operationPreviewReply = (await response.json()) as ResponseFor<
    "operation.preview",
    "HUMAN"
  >;
  if (
    operationPreviewReply.representation !== "HUMAN" ||
    operationPreviewReply.outcome.kind !== "REJECTED"
  ) {
    throw new Error("Expected an Application subject refusal.");
  }
  if (operationPreviewReply.outcome.rejection.kind !== "INPUT") {
    throw new Error("Expected semantic principal input issues.");
  }
  expect(operationPreviewReply.outcome.rejection.advice.action).toBe("CORRECT_INPUT");
  expect(
    operationPreviewReply.outcome.rejection.issues.map((issue) => ({
      input: issue.input,
      row: issue.row,
      messageId: issue.message.messageId,
    })),
  ).toEqual([
    {
      input: "input:principal.subject",
      row: null,
      messageId: "diagnostic.TEXT_REQUIRED",
    },
  ]);
  await expectInputRefusal(page, subject, "en", {
    meaning: inputMessage("en", "field.principal.subject.hint"),
    issue: "A non-blank value is required.",
  });
  await expect(editor.locator("[data-error-summary]")).toBeFocused();
  await editor.locator("[data-error-summary]").getByRole("link").click();
  await expect(subject).toBeFocused();
  await expect(profile).toHaveValue(profileName);
  await expect(editor.locator("button[data-confirm-operation]")).toHaveCount(0);
  const refused: unknown = response.request().postDataJSON();
  expect(refused).toEqual({
    operationId: operationId(refused),
    task: "people.admit",
    binding: { kind: "PEOPLE", expectedRevision: 0 },
    inputs: {
      "input:principal.kind": "HUMAN",
      "input:principal.issuer": source.issuer,
      "input:principal.subject": "",
      "input:profile.displayName": profileName,
      "input:grants": [{ "input:role": "CASE_READER", "input:scope": { kind: "INSTALLATION" } }],
    },
  });
  await subject.fill(subjectValue);
  await expect(subject).not.toHaveAttribute("aria-invalid");
  await expect(editor.locator("button[data-confirm-operation]")).toHaveCount(0);
  await editor.locator("[data-open-settings]").click();
  await expect(page).toHaveURL((url) => url.pathname === "/settings");
  await expect(page.locator(".settings-panel")).toBeVisible();
  await page.locator("[data-return-workspace]").click();
  await expect(editor).toBeVisible();
  await expect(subject).toHaveValue(subjectValue);
  await expect(profile).toHaveValue(profileName);
  expect(requests).toEqual(["POST /api/operation.preview"]);
  const next = page.waitForResponse((value) => value.url().endsWith("/api/operation.preview"));
  await editor
    .getByRole("button", {
      name: "Review changes",
      exact: true,
    })
    .click();
  const reviewedResponse = await next;
  const operationPreviewReply2 = (await reviewedResponse.json()) as ResponseFor<
    "operation.preview",
    "HUMAN"
  >;
  if (
    operationPreviewReply2.representation !== "HUMAN" ||
    operationPreviewReply2.outcome.kind !== "REVIEWED"
  ) {
    throw new Error("Expected a fresh people review after correction.");
  }
  const corrected: unknown = reviewedResponse.request().postDataJSON();
  expect(corrected).toEqual({
    operationId: operationId(corrected),
    task: "people.admit",
    binding: { kind: "PEOPLE", expectedRevision: 0 },
    inputs: {
      "input:principal.kind": "HUMAN",
      "input:principal.issuer": source.issuer,
      "input:principal.subject": subjectValue,
      "input:profile.displayName": profileName,
      "input:grants": [{ "input:role": "CASE_READER", "input:scope": { kind: "INSTALLATION" } }],
    },
  });
  const correctedId = operationId(corrected);
  expect(correctedId).not.toBe(operationId(refused));
  const consent = editor.locator("button[data-confirm-operation]");
  await expect(consent).toHaveAccessibleName("Add from access request");
  await expect(consent).toBeDisabled();
  const challenge = editor.getByRole("textbox", { name: "Enter the exact sign-in ID." });
  await challenge.fill("different-subject");
  await expect(consent).toBeDisabled();
  await challenge.fill(subjectValue);
  await expect(consent).toBeEnabled();
  await expect(editor.getByRole("checkbox")).toHaveCount(0);
  await expect.poll(() => recoveryRecords(page)).toEqual([]);
  expect(executions).toEqual([]);
  // A reviewed draft survives the Settings detour without an automatic read or write.
  await editor.locator("[data-open-settings]").click();
  await expect(page.locator(".settings-panel")).toBeVisible();
  await page.locator("[data-return-workspace]").click();
  await expect(consent).toBeVisible();
  await expect(editor.locator(".screen-details")).toContainText(correctedId);
  expect(requests).toEqual(["POST /api/operation.preview", "POST /api/operation.preview"]);
  await editor
    .getByRole("button", {
      name: "Return to editing",
      exact: true,
    })
    .click();
  const repeated = page.waitForResponse((value) => value.url().endsWith("/api/operation.preview"));
  await editor
    .getByRole("button", {
      name: "Review changes",
      exact: true,
    })
    .click();
  const repeatedResponse = await repeated;
  const repeatedReply: unknown = await repeatedResponse.json();
  const reviewedBytes = repeatedResponse.request().postDataBuffer();
  expect(reviewedBytes).not.toBeNull();
  const operationPreviewRequest = repeatedResponse
    .request()
    .postDataJSON() as RequestByEndpoint["operation.preview"];
  const operationPreviewRequest2 = corrected as RequestByEndpoint["operation.preview"];
  expect(operationPreviewRequest.operationId).not.toBe(operationPreviewRequest2.operationId);
  expect({
    ...operationPreviewRequest,
    operationId: operationPreviewRequest2.operationId,
  }).toEqual(operationPreviewRequest2);
  const operationPreviewReply3 = repeatedReply as ResponseFor<"operation.preview", "HUMAN">;
  if (operationPreviewReply3.representation !== "HUMAN") {
    throw new Error("Expected a typed repeated review.");
  }
  expect(operationPreviewReply3.outcome.kind).toBe("REVIEWED");
  expect(requests).toEqual([
    "POST /api/operation.preview",
    "POST /api/operation.preview",
    "POST /api/operation.preview",
  ]);
  expect(executions).toEqual([]);
  await expect.poll(() => recoveryRecords(page)).toEqual([]);
  await expectAccessible(page);
});
