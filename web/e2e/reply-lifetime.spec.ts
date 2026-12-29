import { approveInWindow, reviewedContent } from "./approvals";
import { randomUUID } from "node:crypto";
import { readFile } from "node:fs/promises";
import {
  attachmentMenu,
  chooseAttachmentAction,
  holdAttachmentTransferResponse,
  uploadAttachment,
} from "./attachment-workflow";
import { lookupCase, openCase, startAct } from "./case-workflow";
import { expect, test, type Locator, type Page } from "./fixtures";
import { currentCase } from "./localization-correction-workflow";
import { applyPeople } from "./people-setup";
import { authenticateSteward, login, openAuthenticated } from "./session-helpers";
import { operationId } from "../src/operation/operationId";

// The other principals' provider navigation carries credentials and identity tokens.
test.use({ trace: "off" });

const lifetime = 40_000;

/** Collects what live regions say, and the requests for one endpoint, from now on. */
const watch = async (page: Page, endpoint: string) => {
  const requests: unknown[] = [];
  page.on("request", (request) => {
    if (new URL(request.url()).pathname === `/api/${endpoint}`) {
      requests.push(request.postDataJSON());
    }
  });
  await page.evaluate(() => {
    const said: string[] = [];
    const live = '[role="status"], [role="alert"], [aria-live]';
    new MutationObserver((records) => {
      // Announcements of what came before are also cleared after a while. Clearing says nothing.
      for (const { target } of records.filter(
        ({ type, addedNodes }) => type === "characterData" || addedNodes.length > 0,
      )) {
        const element = target instanceof Element ? target : target.parentElement;
        const region = element?.closest(live);
        if (region !== null && region !== undefined) {
          said.push(region.textContent);
        }
      }
    }).observe(document.body, { subtree: true, childList: true, characterData: true });
    (window as typeof window & { said: string[] }).said = said;
  });
  return {
    requests,
    said: () => page.evaluate(() => (window as typeof window & { said: string[] }).said),
  };
};
/** The very elements stay on screen all the time, not only at its end. */
const stays = async (page: Page, shown: Locator, focused: Locator) => {
  const element = await shown.elementHandle();
  const control = await focused.elementHandle();
  if (element === null || control === null) {
    throw new Error("Expected the reply and its control on screen.");
  }
  const end = Date.now() + lifetime;
  while (Date.now() < end) {
    expect(
      await page.evaluate(
        ([text, button]) =>
          text!.checkVisibility() && text!.isConnected && document.activeElement === button,
        [element, control],
      ),
    ).toBe(true);
    await page.waitForTimeout(250);
  }
};

test("a review keeps its typed confirmation and focus for 40 seconds and then submits @engine", async ({
  page: owner,
  browser,
  baseURL,
}) => {
  test.setTimeout(150_000);
  await openAuthenticated(owner);
  const { caseReference } = await openCase(owner, `REVIEW-${randomUUID().slice(0, 8)}`);
  const context = await browser.newContext({ baseURL: baseURL!, ignoreHTTPSErrors: true });
  try {
    const page = await context.newPage();
    await openAuthenticated(page, "Cases", await authenticateSteward(browser, baseURL));
    await lookupCase(page, caseReference);
    await startAct(page, "case.erase", "en");
    const dialog = page.getByRole("dialog");
    await dialog.getByRole("button", { name: "Review changes", exact: true }).click();
    const confirm = dialog.locator("button[data-confirm-operation]");
    await expect(confirm).toBeVisible();
    const typed = dialog.getByRole("textbox");
    await typed.fill(caseReference);
    await expect(confirm).toBeEnabled();
    const { requests, said } = await watch(page, "operation.preview");
    await stays(page, dialog.locator(".review-basis"), typed);
    await expect(typed).toHaveValue(caseReference);
    await expect(confirm).toBeEnabled();
    expect(await said()).toEqual([]);
    // Due every 12 seconds, which are counted from when the first review was asked for.
    expect(requests.length).toBeGreaterThanOrEqual(3);
    expect(requests.length).toBeLessThanOrEqual(4);
    const submitted = page.waitForRequest((request) =>
      request.url().endsWith("/api/operation.execute"),
    );
    await approveInWindow(page, () => confirm.click(), "synthetic-steward");
    expect(reviewedContent((await submitted).postData())).toEqual(
      reviewedContent(JSON.stringify(requests[0])),
    );
    await expect(dialog).toHaveCount(0);
  } finally {
    await context.close();
  }
});

test("a receipt stays for 40 seconds @engine", async ({ page }) => {
  test.setTimeout(150_000);
  await openAuthenticated(page);
  await openCase(page, `RECEIPT-${randomUUID().slice(0, 8)}`);
  await page.getByRole("button", { name: "View receipt", exact: true }).click();
  const dialog = page.getByRole("dialog");
  const shown = dialog.locator("time").first();
  await expect(shown).toBeVisible();
  const close = dialog.getByRole("button", { name: "Close", exact: true });
  await close.focus();
  const { requests, said } = await watch(page, "operation.get");
  await stays(page, shown, close);
  expect(await said()).toEqual([]);
  expect(requests.length).toBeGreaterThanOrEqual(3);
  expect(requests.length).toBeLessThanOrEqual(4);
});

test("a comparison after a conflict stays for 40 seconds and follows the case @engine", async ({
  page,
  browser,
  baseURL,
}) => {
  test.setTimeout(150_000);
  const colleague = await browser.newContext({ baseURL: baseURL!, ignoreHTTPSErrors: true });
  try {
    const other = await colleague.newPage();
    await other.goto("/", { waitUntil: "commit" });
    await login(other, "Cases", "Sign in", "synthetic-editor");
    await page.bringToFront();
    await openAuthenticated(page);
    const { caseReference } = await openCase(page, `CONFLICT-${randomUUID().slice(0, 8)}`);
    const { caseId, revision } = await currentCase(page, caseReference);
    const change = (expectedRevision: number, policyNumber: string) =>
      applyPeople(other, {
        operationId: operationId(),
        task: "case.amendRegistration",
        binding: { kind: "CASE", target: { kind: "ID", caseId }, expectedRevision },
        inputs: { "field:policyNumber": policyNumber },
      });
    await startAct(page, "case.amendRegistration", "en");
    const dialog = page.getByRole("dialog");
    await dialog.getByRole("textbox", { name: "Policy number", exact: true }).fill("My number");
    await change(revision, "First number");
    await dialog.getByRole("button", { name: "Review changes", exact: true }).click();
    const again = dialog.getByRole("button", { name: "Review against latest", exact: true });
    await expect(again).toBeEnabled();
    await again.focus();
    const row = dialog.getByRole("row", { name: /^Policy number /u });
    await expect(row).toContainText("First number");
    const { said } = await watch(page, "case.get");
    await stays(page, row, again);
    expect(await said()).toEqual([]);
    await change(revision + 1, "Second number");
    await expect(row).toContainText("Second number", { timeout: 20_000 });
    await expect(again).toBeFocused();
  } finally {
    await colleague.close();
  }
});

test("a download held for 20 seconds, also under a mask, is saved once @engine", async ({
  page,
}) => {
  test.setTimeout(120_000);
  await openAuthenticated(page);
  await openCase(page, `HELD-${randomUUID().slice(0, 8)}`);
  const name = `held-${randomUUID().slice(0, 8)}.txt`;
  const bytes = Buffer.from("held evidence");
  const { row } = await uploadAttachment(
    page,
    page.getByRole("region", { name: "Attachments", exact: true }),
    name,
    name,
    "text/plain",
    bytes,
  );
  const saved: string[] = [];
  page.on("download", (file) => saved.push(file.suggestedFilename()));
  const { heldStatus, release } = await holdAttachmentTransferResponse(
    page,
    "/api/attachment.download",
  );
  await chooseAttachmentAction(row, "Download");
  expect(await heldStatus).toBe(200);
  await page.waitForTimeout(20_000);
  expect(saved).toEqual([]);
  await page.evaluate(() => window.dispatchEvent(new Event("offline")));
  await expect(page.locator("body")).not.toContainText(name);
  const delivery = page.waitForEvent("download");
  release();
  const file = await delivery;
  expect(await readFile(await file.path())).toEqual(bytes);
  await expect(page.locator("body")).not.toContainText(name);
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  await expect(attachmentMenu(row)).toBeEnabled();
  expect(saved).toEqual([name]);
});

test("an export held past the display deadline is saved once @engine", async ({ page }) => {
  test.setTimeout(120_000);
  await openAuthenticated(page);
  const { caseReference } = await openCase(page, `EXPORT-${randomUUID().slice(0, 8)}`);
  await page.goto(`/cases?view=ALL&q=${encodeURIComponent(caseReference)}`);
  await expect(page.locator(".worklist")).toHaveAttribute("aria-busy", "false");
  const saved: string[] = [];
  page.on("download", (file) => saved.push(file.suggestedFilename()));
  const { heldStatus, release } = await holdAttachmentTransferResponse(page, "/api/export");
  await page.getByRole("button", { name: "Export", exact: true }).click();
  await page.getByRole("menuitem", { name: "Case list (CSV)", exact: true }).click();
  expect(await heldStatus).toBe(200);
  // An export has 20 seconds of its own for the whole reply.
  await page.waitForTimeout(17_000);
  const delivery = page.waitForEvent("download");
  release();
  expect((await readFile(await (await delivery).path())).toString()).toContain(caseReference);
  expect(saved).toEqual(["claimgrind-cases.csv"]);
});
