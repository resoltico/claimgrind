import { randomUUID } from "node:crypto";
import type { BrowserContext, Page } from "@playwright/test";
import type { RequestByEndpoint } from "@contracts/client";
import { freshLoginWorkflowTimeout } from "./admission-window";
import { openCase, reviewDraft, startClose } from "./case-workflow";
import { expect, test } from "./fixtures";
import { recoveryRecords } from "./recovery-storage";
import { openAuthenticated } from "./session-helpers";
import { goToView } from "./workspace-navigation";

/** Longer than a tab waits between two listings of unconfirmed changes. */
const afterSomeListings = 3_000;

/** The first page leads recovery. Another one has sent a change whose reply is still on its way. */
const sendBesideLeader = async (leader: Page, context: BrowserContext) => {
  await openAuthenticated(leader);
  await goToView(leader, "recovery");
  const checks: string[] = [];
  leader.on("request", (request) => {
    if (new URL(request.url()).pathname === "/api/operation.get") {
      checks.push((request.postDataJSON() as RequestByEndpoint["operation.get"]).operationId);
    }
  });
  const sender = await context.newPage();
  await openAuthenticated(sender);
  await openCase(sender, `TWO-TABS-${randomUUID().slice(0, 8)}`);
  await startClose(sender);
  const { operationId } = await reviewDraft(sender);
  const recorded = Promise.withResolvers<void>();
  const release = Promise.withResolvers<void>();
  await sender.route("**/api/operation.execute", async (route) => {
    const response = await route.fetch({ maxRedirects: 0 });
    recorded.resolve();
    await release.promise;
    // The page may have closed meanwhile.
    await route.fulfill({ response }).catch(() => undefined);
  });
  await sender.getByRole("dialog").locator("button[data-confirm-operation]").click();
  await recorded.promise;
  expect(await recoveryRecords(sender)).toMatchObject([{ operationId }]);
  await leader.waitForTimeout(afterSomeListings);
  const own = () => checks.filter((id) => id === operationId);
  expect(own()).toEqual([]);
  await expect(leader.locator(".recovery-attempt, .recovery-state")).toHaveCount(0);
  return { sender, own, release: release.resolve };
};

test("another tab leaves a change alone that its page is still sending @engine", async ({
  page,
  context,
}) => {
  test.setTimeout(freshLoginWorkflowTimeout);
  const { sender, own, release } = await sendBesideLeader(page, context);
  release();
  await expect(sender.getByRole("dialog")).toHaveCount(0);
  await expect.poll(() => recoveryRecords(page)).toEqual([]);
  await page.waitForTimeout(afterSomeListings);
  expect(own()).toEqual([]);
  await expect(page.locator(".recovery-attempt, .recovery-state")).toHaveCount(0);
});

test("another tab takes over a change whose page closed while sending it @engine", async ({
  page,
  context,
}) => {
  test.setTimeout(freshLoginWorkflowTimeout);
  const { sender, own, release } = await sendBesideLeader(page, context);
  await sender.close();
  release();
  await expect(page.locator('.recovery-state[data-state="RECORDED"]')).toBeVisible();
  expect(own().length).toBeGreaterThan(0);
  await expect.poll(() => recoveryRecords(page)).toEqual([]);
});
