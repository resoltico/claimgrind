import { reviewedPeopleBinding } from "./people-revision";
import { selectedActor, applyPeople, syntheticPrincipals } from "./people-setup";
import { operationId as mintOperationId } from "../src/operation/operationId";
import { startPeopleCreation, chooseChoice, goToView } from "./workspace-navigation";
import { freshLoginWorkflowTimeout } from "./admission-window";
import { approveInWindow, reviewedContent } from "./approvals";
import { recoveryRecords } from "./recovery-storage";
import { randomUUID } from "node:crypto";
import { expect, test, type Page, type BrowserContext } from "./fixtures";

import { openAuthenticated, authenticateSteward, expectAccessible } from "./session-helpers";
import {
  seedPresentation,
  selectLanguage,
  pauseJsonReply,
  noHorizontalOverflow,
  ui,
  reviewFrom,
} from "./localization-support";

let stewardCookies: Awaited<ReturnType<typeof authenticateSteward>>;
test.beforeAll(async ({ browser, baseURL }) => {
  test.setTimeout(freshLoginWorkflowTimeout);
  stewardCookies = await authenticateSteward(browser, baseURL);
});

const ownerGrant = async (page: Page, active: boolean) => {
  const source = await syntheticPrincipals();
  await applyPeople(page, {
    operationId: mintOperationId(),
    task: active ? "people.grant" : "people.revoke",
    binding: await reviewedPeopleBinding(
      page,
      await selectedActor(page, {
        kind: "HUMAN",
        issuer: source.issuer,
        subject: source.stewardSubject,
      }),
    ),
    inputs: { "input:role": "OWNER", "input:scope": { kind: "INSTALLATION" } },
  });
};
const prepareAdmission = async (page: Page, issuer: string, subject: string) => {
  await startPeopleCreation(page, "⟦ÀÀdd ààccööüünt⟧");
  const dialog = page.getByRole("dialog");
  await chooseChoice(page, "input:principal.kind", "SERVICE");
  await expect(dialog.locator('[name="input:principal.issuer"]')).toHaveValue(issuer);
  await expect(dialog.locator('[name="input:principal.issuer"]')).toBeEnabled();
  await dialog.locator('[name="input:principal.subject"]').fill(subject);
  await dialog.locator('[name="input:profile.displayName"]').fill("Authored uncertain service");
  await dialog.locator('input[type="radio"][value="CASE_READER"]').check();
  await dialog.locator('input[type="radio"][value="INSTALLATION"]').check();
  const pending = await pauseJsonReply(page, "operation.preview");
  try {
    await dialog.locator('button[type="submit"]').click();
    const captured = await pending.ready;
    const identity = reviewFrom(captured.reply, captured.bytes);
    expect(JSON.parse(captured.bytes.toString("utf8"))).toEqual({
      operationId: identity.operationId,
      task: "people.admit",
      binding: { kind: "PEOPLE", expectedRevision: 0 },
      inputs: {
        "input:principal.kind": "SERVICE",
        "input:principal.issuer": issuer,
        "input:principal.subject": subject,
        "input:profile.displayName": "Authored uncertain service",
        "input:grants": [{ "input:role": "CASE_READER", "input:scope": { kind: "INSTALLATION" } }],
      },
    });
    return { bytes: captured.bytes, operationId: identity.operationId };
  } finally {
    pending.release();
  }
};
/** Returns the request that was sent, whose ID the approval gave it. */
const uncertainAdmission = async (page: Page, prepared: { bytes: Buffer }) => {
  const pending = await pauseJsonReply(page, "operation.execute", true);
  try {
    await approveInWindow(
      page,
      () => page.getByRole("dialog").locator("button[data-confirm-operation]").click(),
      "synthetic-steward",
    );
    const captured = await pending.ready;
    expect(reviewedContent(captured.bytes.toString("utf8"))).toEqual(
      reviewedContent(prepared.bytes.toString("utf8")),
    );
    expect(captured.reply.outcome.kind).toBe("ACCEPTED");
    pending.release();
    await expect(
      page.getByRole("button", { name: ui("en", "ui.retryExact"), exact: true }),
    ).toBeVisible();
    return { bytes: captured.bytes, operationId: captured.reply.operationId };
  } finally {
    pending.release();
  }
};

const expectNobodysData = async (page: Page) => {
  await expect(page.locator(".people-rows > tr")).toHaveCount(0);
  await expect(page.locator(".people-listing .data-table")).toHaveCount(0);
  await expect(
    page.getByRole("button", { name: ui("en", "ui.continuePeopleRequest"), exact: true }),
  ).toHaveCount(0);
};

const refusedRetry = async (page: Page, bytes: Buffer) => {
  const pending = await pauseJsonReply(page, "operation.execute");
  let windows = 0;
  page.on("popup", () => {
    windows += 1;
  });
  await page.getByRole("button", { name: ui("en", "ui.retryExact"), exact: true }).click();
  const captured = await pending.ready;
  expect(captured.bytes.equals(bytes)).toBe(true);
  // The refusal comes before anybody is asked for an approval.
  expect(windows).toBe(0);
  expect(captured.reply.outcome).toMatchObject({
    kind: "REJECTED",
    rejection: {
      kind: "REFUSED",
      advice: {
        action: "ASK_FOR_ACCESS",
        message: { messageId: "diagnostic.RESOURCE_UNAVAILABLE" },
      },
    },
  });
  // The page is looked at while access is checked and after it, so that no engine sees only one.
  const checking = await pauseJsonReply(page, "context");
  pending.release();
  await checking.ready;
  await expectNobodysData(page);
  checking.release();
  await expect(
    page.locator(
      '.workspace-sidebar nav a[href="/people"], .workspace-mobile-tabs a[href="/people"]',
    ),
  ).toHaveCount(0);
  await expectNobodysData(page);
  // Whether the change was made is still unknown, so the request comes back and can be sent again.
  await expect(
    page.getByRole("dialog").getByRole("button", { name: ui("en", "ui.retryExact"), exact: true }),
  ).toBeVisible();
};

const cleanupPeople = async (
  page: Page,
  context: BrowserContext | null,
  primary: Error | undefined,
  ownsTemporaryGrant: boolean,
) => {
  const outcomes = await Promise.allSettled([
    ...(ownsTemporaryGrant ? [ownerGrant(page, false)] : []),
    ...(context === null ? [] : [context.close()]),
  ]);
  const failures = outcomes.flatMap((outcome) => {
    if (outcome.status === "fulfilled") {
      return [];
    }
    const reason: unknown = outcome.reason;
    return [reason];
  });
  if (failures.length > 0) {
    test.info().annotations.push({
      type: "cleanup-failure",
      description: `${failures.length} people cleanup actions failed.`,
    });
    await test.info().attach("people-cleanup-failures", {
      body: Buffer.from(
        failures
          .map((failure) =>
            failure instanceof Error ? (failure.stack ?? failure.message) : String(failure),
          )
          .join("\n\n"),
      ),
      contentType: "text/plain",
    });
  }
  if (primary !== undefined) {
    throw primary;
  }
  if (failures.length > 0) {
    throw new AggregateError(failures, "People cleanup failed.");
  }
};

test("people review and uncertainty survive locale changes while refusal clears prior actor disclosures", async ({
  page,
  browser,
}) => {
  await openAuthenticated(page);
  const source = await syntheticPrincipals();
  let context: BrowserContext | null = null;
  let primary: Error | undefined;
  let ownsTemporaryGrant = false;
  try {
    await ownerGrant(page, true);
    ownsTemporaryGrant = true;
    context = await browser.newContext({
      baseURL: new URL(page.url()).origin,
      ignoreHTTPSErrors: true,
    });
    const steward = await context.newPage();
    await seedPresentation(steward, "en-XA", "ar-EG");
    await openAuthenticated(steward, "⟦Cààsëës⟧", stewardCookies);
    const subject = `people-uncertain-${randomUUID()}`;
    await goToView(steward, "people");
    const priorActor = steward.locator(".table-view tbody .actor-identity").first();
    await expect(priorActor).toBeVisible();
    const priorName = (await priorActor.innerText()).trim();
    expect(priorName.length).toBeGreaterThan(0);
    const prepared = await prepareAdmission(steward, source.issuer, subject);
    const writes: string[] = [];
    steward.on("request", (request) => {
      if (new URL(request.url()).pathname === "/api/operation.execute") {
        writes.push(request.postData() ?? "");
      }
    });
    await steward.setViewportSize({ width: 320, height: 720 });
    await noHorizontalOverflow(steward, "narrow");
    for (const language of ["ar", "lv", "en"] as const) {
      await selectLanguage(steward, language);
      const review = steward.getByRole("dialog", {
        name: ui(language, "task.people.admit.label"),
        exact: true,
      });
      await expect(review.locator("button[data-confirm-operation]")).toBeDisabled();
      await expect(review.getByRole("checkbox")).toHaveCount(0);
      await expect(review.locator('.ui-dialog-body [data-region="IDENTITY"]')).toContainText(
        subject,
      );
      await expect(review.locator(".screen-details")).toContainText(prepared.operationId);
      expect(writes).toEqual([]);
      await noHorizontalOverflow(steward, "narrow");
    }
    const challenge = steward.getByRole("textbox", { name: ui("en", "ui.exactPrincipalSubject") });
    await challenge.fill("different-subject");
    await expect(steward.locator("button[data-confirm-operation]")).toBeDisabled();
    expect(writes).toEqual([]);
    await challenge.fill(subject);
    // Keep this delivery uncertain so the test can exercise the exact retry after revocation.
    await steward.route("**/api/operation.get", (route) => {
      const lookup = route.request().postDataJSON() as { operationId?: string };
      return writes.some((sent) => sent.includes(`"${lookup.operationId}"`))
        ? route.abort("connectionfailed")
        : route.continue();
    });
    const sent = await uncertainAdmission(steward, prepared);
    await expect
      .poll(() => recoveryRecords(steward))
      .toEqual([expect.objectContaining({ operationId: sent.operationId, act: "people.admit" })]);
    expect(JSON.stringify(await recoveryRecords(steward))).not.toContain(subject);
    expect(writes).toEqual([sent.bytes.toString("utf8")]);
    await ownerGrant(page, false);
    ownsTemporaryGrant = false;
    await refusedRetry(steward, sent.bytes);
    expect(writes).toEqual([sent.bytes.toString("utf8"), sent.bytes.toString("utf8")]);
    // The page stays behind the unfinished request, without anyone's data.
    await expect(
      steward.locator('section[aria-labelledby="people-title"] .actor-identity'),
    ).toHaveCount(0);
    await expect(steward.locator("body")).not.toContainText(priorName);
    await expect(steward.locator("body")).not.toContainText(subject);
    await expectAccessible(steward);
  } catch (error) {
    primary =
      error instanceof Error ? error : new Error("People workflow failed.", { cause: error });
  } finally {
    await cleanupPeople(page, context, primary, ownsTemporaryGrant);
  }
});
