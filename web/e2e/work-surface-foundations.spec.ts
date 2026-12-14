import { expectCaseRevision } from "./work-workflow";
import { type ResponseFor } from "@contracts/client";
import { expectCaseReadsSettled, acceptanceBanner } from "./case-readiness";
import { randomUUID } from "node:crypto";
import { expect, test, type Page } from "./fixtures";
import { openCase, reviewDraft, startClose } from "./case-workflow";
import {
  browserRequest,
  login,
  openAuthenticated,
  expectAccessible,
  sessionToken,
} from "./session-helpers";
import { noHorizontalOverflow } from "./layout-support";
import { casePath, referencePath } from "../src/routing/routes";
import { freshLoginWorkflowTimeout } from "./admission-window";
import { pauseJsonReply, selectMode } from "./localization-support";
import { recoveryRecords } from "./recovery-storage";
const recoverAcceptedClose = async (page: Page, operationId: string) => {
  const accepted = page.locator("#case-detail-title");
  const check = page.getByRole("button", {
    name: "Check status",
    exact: true,
  });
  // A canceled document navigation may also cancel Firefox's outstanding fetch.
  await accepted.or(check).waitFor({
    state: "visible",
  });
  if (await check.isVisible()) {
    await expect(
      page.getByRole("heading", {
        name: "We could not confirm whether this change was recorded. Send it again; it cannot be recorded twice.",
        exact: true,
      }),
    ).toBeVisible();
    const saved = await recoveryRecords(page);
    expect(saved).toHaveLength(1);
    expect(saved[0]).toMatchObject({
      operationId,
      subject: "CASE",
      act: "case.close",
    });
    const resolved = page.waitForResponse((response) =>
      response.url().endsWith("/api/operation.get"),
    );
    await check.click();
    const response = await resolved;
    const operationGetReply = (await response.json()) as ResponseFor<"operation.get", "HUMAN">;
    if (
      operationGetReply.representation !== "HUMAN" ||
      operationGetReply.outcome.kind !== "ACCEPTED"
    ) {
      throw new Error("E2E_UNLOAD_FINAL_ACCEPTANCE_UNAVAILABLE");
    }
    expect(response.status()).toBe(200);
    expect(operationGetReply.operationId).toBe(operationId);
    await expect.poll(() => recoveryRecords(page)).toEqual([]);
  }
  await expect(accepted).toBeVisible();
  await expect(acceptanceBanner(page)).toContainText("Case closed.");
  await expectCaseReadsSettled(page);
  await expectCaseRevision(page, 2);
};
test("native beforeunload blocks document navigation only while execution is in flight", async ({
  page,
}) => {
  await openAuthenticated(page);
  await openCase(page, `UNLOAD-${randomUUID().slice(0, 8)}`);
  await startClose(page);
  const identity = await reviewDraft(page);
  const execution = await pauseJsonReply(page, "operation.execute");
  const dialogs: string[] = [];
  const dismissed = Promise.withResolvers<void>();
  page.on("dialog", async (dialog) => {
    dialogs.push(dialog.type());
    await dialog.dismiss();
    dismissed.resolve();
  });
  try {
    await page.getByRole("dialog").locator("button[data-confirm-operation]").click();
    const { reply } = await execution.ready;
    expect(reply.outcome.kind).toBe("ACCEPTED");
    expect(reply.operationId).toBe(identity.operationId);
    await expect(
      page.getByRole("button", {
        name: "Recording…",
        exact: true,
      }),
    ).toBeDisabled();
    // Trigger a real document navigation without awaiting a canceled navigation promise.
    await Promise.all([
      page.waitForEvent("dialog", {
        timeout: 5_000,
      }),
      page.evaluate(() => {
        window.location.assign("/recovery");
      }),
    ]);
    await dismissed.promise;
    expect(dialogs).toEqual(["beforeunload"]);
    await expect(page).toHaveURL(
      (url) => url.pathname.endsWith("/acts/case.close") && url.pathname.startsWith("/cases/id/"),
    );
    execution.release();
    await recoverAcceptedClose(page, identity.operationId);
    await page.goto("/recovery", {
      waitUntil: "commit",
    });
    await expect(
      page.getByRole("heading", {
        name: "Unconfirmed changes",
        exact: true,
      }),
    ).toBeVisible();
    expect(dialogs).toEqual(["beforeunload"]);
  } finally {
    execution.release();
  }
});
test("an unauthenticated case deep link survives actual OIDC sign-in", async ({
  page,
  browser,
}) => {
  test.setTimeout(freshLoginWorkflowTimeout);
  await openAuthenticated(page);
  const { caseReference: reference, operationId: caseId } = await openCase(
    page,
    `LOGIN-${randomUUID().slice(0, 8)}`,
  );
  const destination = new URL(referencePath(reference), page.url());
  const anonymous = await browser.newContext({
    ignoreHTTPSErrors: true,
  });
  try {
    const signedOutPage = await anonymous.newPage();
    const redirect = signedOutPage.waitForResponse(
      (response) => new URL(response.url()).pathname === "/auth/login" && response.status() === 302,
      { timeout: freshLoginWorkflowTimeout },
    );
    await signedOutPage.goto(destination.href, { waitUntil: "commit" });
    await redirect;
    await expect(signedOutPage.locator('input[name="username"]')).toBeVisible();
    await Promise.all([
      signedOutPage.waitForResponse(
        (response) =>
          new URL(response.url()).pathname === "/signin-oidc" && response.status() === 302,
        { timeout: freshLoginWorkflowTimeout },
      ),
      login(signedOutPage, null),
    ]);
    await expect(signedOutPage).toHaveURL(new URL(casePath(caseId), destination.origin).href);
    await expect(signedOutPage.locator("#case-detail-title")).toBeVisible();
    await expect(signedOutPage.locator("#case-detail-title")).toHaveText(reference);
  } finally {
    await anonymous.close();
  }
});
test("canonical case links reload and browser back and forward preserve the case identity", async ({
  page,
}) => {
  await openAuthenticated(page);
  const { caseReference: reference } = await openCase(page, `ROUTE-${randomUUID().slice(0, 8)}`);
  const response = await browserRequest(page, "/api/case.get", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      "X-ClaimGrind-Antiforgery": await sessionToken(page),
    },
    body: JSON.stringify({
      target: {
        kind: "REFERENCE",
        caseReference: reference,
      },
    }),
  });
  const caseGetReply = response.payload as ResponseFor<"case.get", "DATA">;
  if (
    response.status !== 200 ||
    caseGetReply.representation !== "DATA" ||
    caseGetReply.outcome.kind !== "SUCCEEDED"
  ) {
    throw new Error("E2E_RELOAD_CASE_ID_UNAVAILABLE");
  }
  const destination = casePath(caseGetReply.outcome.data.caseId);
  await expect(page).toHaveURL((url) => url.pathname === destination);
  await page.reload();
  await expect(page.locator("#case-detail-title")).toBeVisible();
  await page
    .getByRole("navigation", { name: "Breadcrumb" })
    .getByRole("link", { name: "Cases", exact: true })
    .click();
  await expect(page).toHaveURL(
    (url) => url.pathname === "/cases" && url.searchParams.get("view") === "NEEDS_ATTENTION",
  );
  await page.goBack();
  await expect(page).toHaveURL((url) => url.pathname === destination);
  await page.goForward();
  await expect(page).toHaveURL(
    (url) => url.pathname === "/cases" && url.searchParams.get("view") === "NEEDS_ATTENTION",
  );
  await expect(
    page.getByRole("heading", {
      name: "Cases",
      exact: true,
      level: 1,
    }),
  ).toBeVisible();
});
for (const theme of ["light", "dark"] as const) {
  test(`theme ${theme} passes axe and reflows at 320px`, async ({ page }) => {
    await openAuthenticated(page);
    await selectMode(page, theme);
    await expect(page.locator("html")).toHaveAttribute("data-mode", theme.toLowerCase());
    await expectAccessible(page);
    await page.setViewportSize({
      width: 320,
      height: 900,
    });
    await noHorizontalOverflow(page, "narrow");
    await expectAccessible(page);
    await page.reload();
    await expect(page.locator("html")).toHaveAttribute("data-mode", theme.toLowerCase());
  });
}
