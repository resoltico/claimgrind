import type { Route } from "@playwright/test";
import { type ResponseFor, type CaseSelector } from "@contracts/client";
import { goToView, selectViewTab } from "./workspace-navigation";
import { randomUUID } from "node:crypto";
import { expect, test, type Page } from "./fixtures";
import { openCase } from "./case-workflow";
import { browserRequest, openAuthenticated, sessionToken } from "./session-helpers";
import { casePath, referencePath } from "../src/routing/routes";
import { workRequest } from "./work-workflow";
import { operationId } from "../src/operation/operationId";
import { geometryFailures } from "./design-geometry";
const readCase = async (page: Page, target: CaseSelector) => {
  const response = await browserRequest(page, "/api/case.get", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      "X-ClaimGrind-Antiforgery": await sessionToken(page),
    },
    body: JSON.stringify({
      target,
    }),
  });
  const caseGetReply = response.payload as ResponseFor<"case.get", "DATA">;
  if (
    response.status !== 200 ||
    caseGetReply.representation !== "DATA" ||
    caseGetReply.outcome.kind !== "SUCCEEDED"
  ) {
    throw new Error("The independently selected case must be readable");
  }
  return caseGetReply.outcome.data;
};
test("canonical Case ID links and explicit reference lookup select different actual cases", async ({
  page,
}) => {
  await openAuthenticated(page);
  const reference = `CANON-${randomUUID().slice(0, 8)}`;
  const opened = await openCase(page, reference);
  await page.waitForLoadState("networkidle");
  const first = await readCase(page, {
    kind: "REFERENCE",
    caseReference: opened.caseReference,
  });
  await expect(page).toHaveURL((url) => url.pathname === `/cases/id/${first.caseId}`);
  await goToView(page, "cases");
  const alias = `Case-${first.caseId.slice(-12)}`;
  const next = await openCase(page, alias);
  await page.waitForLoadState("networkidle");
  const second = await readCase(page, {
    kind: "REFERENCE",
    caseReference: next.caseReference.toLowerCase(),
  });
  expect(second.caseId).not.toBe(first.caseId);
  expect(second.caseReference).toBe(next.caseReference);
  await page.goto(casePath(first.caseId), {
    waitUntil: "commit",
  });
  await expect(page.locator("#case-detail-title")).toHaveText(first.caseReference);
  await page.goto(referencePath(next.caseReference.toLowerCase()), {
    waitUntil: "commit",
  });
  await expect(page).toHaveURL(new RegExp(`/cases/id/${second.caseId}$`, "u"));
  await expect(page.locator("#case-detail-title")).toHaveText(second.caseReference);
  await page.goto(`/cases?view=ALL&q=${encodeURIComponent(second.caseReference)}`);
  const link = page.locator(".table-view").getByRole("link", {
    name: second.caseReference,
    exact: true,
  });
  await expect(link).toHaveAttribute("href", `/cases/id/${second.caseId}`);
  const request = page.waitForRequest((value) => new URL(value.url()).pathname === "/api/case.get");
  await link.click();
  expect((await request).postDataJSON()).toEqual({
    target: {
      kind: "ID",
      caseId: second.caseId,
    },
  });
  await expect(page.locator("#case-detail-title")).toHaveText(second.caseReference);
});
test("case inspection restores the live work query, selected row focus and scroll without history payloads", async ({
  page,
}) => {
  await openAuthenticated(page);
  const marker = `INSPECT-${randomUUID().slice(0, 8)}`;
  for (let index = 0; index < 8; index += 1) {
    const result = await workRequest(page, "operation.execute", {
      operationId: operationId(),
      task: "case.open",
      binding: { kind: "CASE", expectedRevision: 0 },
      inputs: { "field:policyNumber": `${marker}-${index}` },
    });
    expect(result.outcome.kind).toBe("ACCEPTED");
  }
  await page.setViewportSize({
    width: 390,
    height: 800,
  });
  await selectViewTab(page.locator(".worklist"), /^All(?:\s|$)/u);
  await expect(page).toHaveURL((url) => url.searchParams.get("view") === "ALL");
  const filter = page.getByRole("searchbox", { name: "Filter this view" });
  await filter.fill(marker);
  await filter.press("Enter");
  await expect(page).toHaveURL((url) => url.searchParams.get("q") === marker);
  await page.waitForLoadState("networkidle");
  const links = page.locator('a[id^="case-"][href^="/cases/id/"]');
  await expect(links).toHaveCount(8);
  const selected = links.last();
  await selected.scrollIntoViewIfNeeded();
  const position = await page.evaluate(() => scrollY);
  expect(position).toBeGreaterThan(0);
  const id = await selected.getAttribute("id");
  expect(id).toMatch(/^case-[0-9a-f-]{36}$/u);
  const url = page.url();
  const reference = (await selected.textContent())?.trim();
  expect(reference).toBeTruthy();
  await selected.click();
  await expect(page.locator(".phone-app-bar")).toContainText(reference!);
  await page
    .getByRole("navigation", { name: "Breadcrumb" })
    .getByRole("link", { name: "Cases", exact: true })
    .click();
  await expect(page).toHaveURL(url);
  await expect(page.locator(`[id="${id}"]`)).toBeFocused();
  await expect.poll(() => page.evaluate(() => scrollY)).toBe(position);
  expect(await page.evaluate((): unknown => history.state)).toEqual({
    claimgrindNavigation: {
      group: expect.any(String),
      index: expect.any(Number),
      key: expect.any(String),
    },
  });
});

test("phone Cases cards fit an issued reference @engine", async ({ page }) => {
  await openAuthenticated(page);
  const { caseReference: reference } = await openCase(page, "PHONE-CARD");
  await page.goto(`/cases?view=ALL&q=${reference}`);
  const list = page.locator(".worklist");
  await expect(list).toHaveAttribute("aria-busy", "false");
  const link = list.locator(".data-table").getByRole("link", { name: reference, exact: true });
  await expect(link).toHaveCount(1);

  for (const width of [390, 513, 514, 560, 600, 639]) {
    await page.setViewportSize({ width, height: 900 });
    await expect(link).toHaveText(reference);
    const failures = await geometryFailures(page);
    expect(
      failures.filter((id) => id === "G4" || id === "G9"),
      `Maximal case reference at ${width}px`,
    ).toEqual([]);
  }
});

test("exact Find admits a case-folded reference and restores shortcut focus", async ({ page }) => {
  await openAuthenticated(page);
  const { caseReference: current } = await openCase(page, "EXACT-FIND");
  const selectedReference = current.toLowerCase();
  await page.goto(referencePath(selectedReference), { waitUntil: "commit" });
  await expect(page.locator("#case-detail-title")).toHaveText(current);

  await page.goto("/cases?view=ALL");
  const before = page.url();
  const trigger = page.locator("#workspace-find");
  await trigger.press("Enter");
  const search = page.getByRole("dialog").getByRole("combobox", { name: "Find a case" });
  await expect(search).toBeFocused();
  await search.fill(current);
  const selected = page.waitForRequest(
    (request) =>
      new URL(request.url()).pathname === "/api/case.list" &&
      (request.postDataJSON() as { text?: string }).text === current,
  );
  await search.press("Enter");
  expect((await selected).postDataJSON()).toEqual({ view: "ALL", text: current, limit: 8 });
  await expect(page).toHaveURL(/\/cases\/id\//u);
  await expect(page.locator("#case-detail-title")).toHaveText(current);
  await page.goBack();
  await expect(page).toHaveURL(before);
  await expect(trigger).toBeFocused();
});

test("missing route keeps its heading and recovery through workspace bootstrap @engine", async ({
  page,
}) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await openAuthenticated(page);

  for (const refuse of [false, true]) {
    const held = Promise.withResolvers<void>();
    const released = Promise.withResolvers<void>();
    const intercept = async (route: Route) => {
      held.resolve();
      await released.promise;
      if (refuse) {
        await route.abort("failed");
      } else {
        await route.continue();
      }
    };

    await page.route("**/api/context", intercept);
    try {
      await page.goto("/not-a-claimgrind-page", { waitUntil: "domcontentloaded" });
      await held.promise;
      const heading = page.locator(".workspace-shell .missing-page h1");
      await expect(heading).toBeFocused();
      await expect(page.getByRole("status").filter({ hasText: "Loading…" })).toBeVisible();
      const loadingPosition = (await heading.boundingBox())!.y;
      const original = await heading.elementHandle();
      const response = refuse
        ? page.waitForEvent("requestfailed", {
            predicate: (request) => new URL(request.url()).pathname === "/api/context",
          })
        : page.waitForResponse((reply) => new URL(reply.url()).pathname === "/api/context");
      released.resolve();
      await response;
      await expect(page.getByRole("status").filter({ hasText: "Loading…" })).toHaveCount(0);
      if (refuse) {
        await expect(page.getByRole("button", { name: "Try again" })).toBeVisible();
      }
      await expect(heading).toBeFocused();
      expect((await heading.boundingBox())!.y).toBeCloseTo(loadingPosition, 0);
      expect(await original?.evaluate((node) => node === document.activeElement)).toBe(true);
      await original?.dispose();
      await expect(
        page.locator(".missing-page").getByRole("link", { name: "Cases" }),
      ).toHaveAttribute("href", "/cases");
    } finally {
      released.resolve();
      await page.unroute("**/api/context", intercept);
    }
  }
});
