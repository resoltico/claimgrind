import { randomUUID } from "node:crypto";
import type { RequestByEndpoint } from "@contracts/client";
import { operationId } from "../src/operation/operationId";
import { applyPeople } from "./people-setup";
import { deliveredViewCount, reminderRows } from "./work-workflow";
import { expect, test, type Page, type Response } from "./fixtures";
import { openAuthenticated } from "./session-helpers";
import { openCase } from "./case-workflow";
import { selectLanguage } from "./localization-support";
const reminderResponse = (page: Page) =>
  page.waitForResponse(
    (response) =>
      new URL(response.url()).pathname === "/api/reminder.list" &&
      response.request().method() === "POST",
  );
test("discovers a case reminder queue, retains visible context through filters and reload, then clears only that case @engine", async ({
  page,
}) => {
  test.setTimeout(60_000);
  await openAuthenticated(page);
  await selectLanguage(page, "en");
  const { caseReference: reference } = await openCase(page, `TARGET-${randomUUID().slice(0, 8)}`);
  const entry = page.getByRole("link", { name: "Reminders for this case", exact: true });
  await expect(entry).toBeVisible();
  const first = reminderResponse(page);
  await entry.click();
  expect((await first).request().postDataJSON()).toEqual({
    target: { kind: "REFERENCE", caseReference: reference },
    state: "ANY",
    includeInactive: true,
    limit: 50,
  });
  await expect(page.getByRole("heading", { name: "Reminders", exact: true })).toBeVisible();
  await expect(page.getByText(reference, { exact: true })).toBeVisible();
  await page.locator('.reminder-queue button[aria-haspopup="dialog"]').click();
  await expect(page.getByRole("checkbox", { name: "Include inactive case work" })).toBeChecked();
  await page.keyboard.press("Escape");
  await page.getByRole("combobox", { name: "Reminder due", exact: true }).click();
  const due = reminderResponse(page);
  await page.getByRole("option", { name: "Today", exact: true }).click();
  await due;
  await page.getByRole("combobox", { name: "Responsibility", exact: true }).click();
  const assignment = reminderResponse(page);
  // Firefox's locator click scrolls the document and dismisses this nonmodal listbox.
  await page.keyboard.press("ArrowDown");
  await expect(page.getByRole("option", { name: "Assigned to me", exact: true })).toBeFocused();
  await page.keyboard.press("Enter");
  await assignment;
  const search = page.getByRole("searchbox", { name: "Filter this view", exact: true });
  await search.fill("synthetic targeted action");
  const searched = reminderResponse(page);
  await search.press("Enter");
  const selected = {
    target: { kind: "REFERENCE", caseReference: reference },
    due: "TODAY",
    assignment: "ASSIGNED_TO_ME",
    text: "synthetic targeted action",
    state: "ANY",
    includeInactive: true,
    limit: 50,
  };
  expect((await searched).request().postDataJSON()).toEqual(selected);
  await expect(page.getByText(reference, { exact: true })).toBeVisible();
  const reloaded = reminderResponse(page);
  await page.reload();
  expect((await reloaded).request().postDataJSON()).toEqual(selected);
  await expect(page.getByText(reference, { exact: true })).toBeVisible();
  const cleared = reminderResponse(page);
  await page.getByRole("button", { name: "Clear case restriction", exact: true }).click();
  expect((await cleared).request().postDataJSON()).toEqual({
    due: "TODAY",
    assignment: "ASSIGNED_TO_ME",
    text: "synthetic targeted action",
    state: "ANY",
    includeInactive: true,
    limit: 50,
  });
  await expect(page.getByText(reference, { exact: true })).toHaveCount(0);
  await expect(page.getByRole("heading", { name: "Reminders", exact: true })).toBeFocused();
  expect(new URL(page.url()).searchParams.has("caseReference")).toBe(false);
});

test("successive foreground events obtain fresh reminder queue results @engine", async ({
  page,
}) => {
  await openAuthenticated(page);
  const filter = `RESUME-${randomUUID().slice(0, 8)}`;
  const listed = page.waitForResponse(
    (reply) => new URL(reply.url()).pathname === "/api/reminder.list",
  );
  await page.goto(`/reminders?view=PENDING&q=${encodeURIComponent(filter)}`);
  const updated = page.locator('.reminder-list[aria-busy="false"] .list-footer time');
  await expect(updated).toBeVisible();
  const beforeFocus = await updated.getAttribute("datetime");
  expect(beforeFocus).not.toBeNull();

  // The count ignores the search text, so it counts every pending reminder.
  await expect(page.getByRole("tab", { name: /^Pending/u }).locator(".view-count")).toHaveText(
    await deliveredViewCount(await listed, "reminder.list", "PENDING"),
  );
  const readPaths = ["/api/context", "/api/work.views", "/api/reminder.list"];
  const expected = [
    { path: "/api/context", input: {} },
    {
      path: "/api/reminder.list",
      input: { view: "PENDING", text: filter, limit: 50, consistentSnapshot: true },
    },
    { path: "/api/work.views", input: {} },
  ];
  const reads: { path: string; input: unknown }[] = [];
  page.on("request", (request) => {
    const path = new URL(request.url()).pathname;
    if (readPaths.includes(path)) {
      reads.push({ path, input: request.postDataJSON() as unknown });
    }
  });
  const expectRefresh = async () => {
    await expect.poll(() => reads).toEqual(expect.arrayContaining(expected));
    expect(reads).toHaveLength(expected.length);
  };
  await page.evaluate(() => {
    window.dispatchEvent(new Event("focus"));
  });
  await expect.poll(() => updated.getAttribute("datetime")).not.toBe(beforeFocus);
  await expectRefresh();

  const afterFocus = await updated.getAttribute("datetime");
  reads.length = 0;
  await page.evaluate(() => {
    document.dispatchEvent(new Event("visibilitychange"));
  });
  await expect.poll(() => updated.getAttribute("datetime")).not.toBe(afterFocus);
  await expectRefresh();
});

const addQueueReminder = async (page: Page, caseReference: string, action: string) => {
  await applyPeople(page, {
    operationId: operationId(),
    task: "reminder.create",
    binding: { kind: "REMINDER", target: { kind: "REFERENCE", caseReference } },
    inputs: {
      "input:reminderAction": action,
      "input:reminderDueDate": "9999-12-31",
    },
  });
};

test("restarts a targeted reminder queue by keyboard after a real continuation refusal", async ({
  page,
}) => {
  await openAuthenticated(page);
  await selectLanguage(page, "en");
  const outside = await openCase(page, "Unrelated pagination mutation");
  await page.goto("/cases");
  const { caseReference } = await openCase(page, "Target reminder pagination");
  const target = { kind: "REFERENCE", caseReference } as const;
  await addQueueReminder(page, caseReference, "Pagination first");
  await addQueueReminder(page, caseReference, "Pagination second");

  // Keep the real cursor and server read while using a small page for the fixture.
  await page.route("**/api/reminder.list", async (route) => {
    const body = route.request().postDataJSON() as RequestByEndpoint["reminder.list"];
    if (body.target?.kind === "REFERENCE" && body.target.caseReference === caseReference) {
      await route.continue({ postData: JSON.stringify({ ...body, limit: 1 }) });
    } else {
      await route.continue();
    }
  });
  await page.goto(`/reminders?view=PENDING&caseReference=${encodeURIComponent(caseReference)}`);
  const queue = page.locator(".reminder-queue");
  const list = queue.locator(".reminder-list");
  const badge = queue.getByRole("tab", { name: /^Pending/u }).locator(".view-count");
  const more = queue.getByRole("button", { name: "More views", exact: true });
  const load = queue.getByRole("button", { name: "Load more", exact: true });
  await expect(reminderRows(page)).toHaveCount(1);
  await expect(badge).toHaveText("2");
  await expect(load).toBeVisible();

  await applyPeople(page, {
    operationId: operationId(),
    task: "case.close",
    binding: {
      kind: "CASE",
      target: { kind: "REFERENCE", caseReference: outside.caseReference },
      expectedRevision: 1,
    },
    inputs: { "field:outcome": "OTHER" },
  });
  const continuation = reminderResponse(page);
  await load.focus();
  await page.keyboard.press("Enter");
  const refused = await continuation;
  expect(refused.request().postDataJSON()).toHaveProperty("cursor");
  expect(await refused.json()).toMatchObject({
    outcome: {
      kind: "REJECTED",
      rejection: { advice: { message: { messageId: "diagnostic.TRAVERSAL_CHANGED" } } },
    },
  });
  const alert = list.getByRole("alert");
  await expect(alert).toContainText("The results changed. Start again from the first page.");
  await expect(reminderRows(page)).toHaveCount(0);
  await expect(badge).toHaveText("");
  await expect(more).toBeVisible();
  await expect(list).toBeFocused();

  const retry = alert.getByRole("button", { name: "Try again", exact: true });
  await page.keyboard.press("Tab");
  await expect(retry).toBeFocused();
  const restarted = reminderResponse(page);
  await page.keyboard.press("Enter");
  const fresh = await restarted;
  const input = fresh.request().postDataJSON() as unknown;
  expect(input).toMatchObject({ target, view: "PENDING", consistentSnapshot: true });
  expect(input).not.toHaveProperty("cursor");
  expect(await fresh.json()).toMatchObject({ outcome: { kind: "SUCCEEDED" } });
  await expect(alert).toHaveCount(0);
  await expect(reminderRows(page)).toHaveCount(1);
  await expect(badge).toHaveText("2");
  await expect(list).toBeFocused();
  await load.click();
  await expect(reminderRows(page)).toHaveCount(2);
  await expect(badge).toHaveText("2");
});

const openRateLimitedQueue = async (page: Page, area: "case" | "reminder", title: string) => {
  await openAuthenticated(page);
  await selectLanguage(page, "en");
  const { caseReference } = await openCase(page, title);
  const isCase = area === "case";
  if (!isCase) {
    await addQueueReminder(page, caseReference, "Refresh witness");
  }
  const selection = isCase
    ? { view: "ALL", text: caseReference }
    : { view: "PENDING", target: { kind: "REFERENCE", caseReference } };
  const filter = encodeURIComponent(caseReference);
  const queue = page.locator(isCase ? ".worklist" : ".reminder-queue");
  const path = isCase ? "/api/case.list" : "/api/reminder.list";
  const response = () => page.waitForResponse((reply) => new URL(reply.url()).pathname === path);
  // A case view counts every case, not only the one the search text finds.
  const delivered = async (reply: Promise<Response>) =>
    isCase ? deliveredViewCount(await reply, "case.list", "ALL") : "1";
  const opened = response();
  await page.goto(
    isCase ? `/cases?view=ALL&q=${filter}` : `/reminders?view=PENDING&caseReference=${filter}`,
  );

  const row = isCase
    ? queue.getByRole("row").getByRole("link", { name: caseReference, exact: true })
    : reminderRows(page);
  const badge = queue
    .getByRole("tab", { name: isCase ? /^All/u : /^Pending/u })
    .locator(".view-count");
  const anchor = isCase ? queue.locator("#case-list-title") : queue.locator(".reminder-list");
  const footer = queue.locator(".list-footer");
  const refresh = footer.getByRole("button", { name: "Refresh", exact: true });
  await expect(row).toHaveCount(1);
  await expect(badge).toHaveText(await delivered(opened));
  await expect(refresh).toBeEnabled();

  const refusedBodies: (Buffer | null)[] = [];
  await page.route(
    `**${path}`,
    async (route) => {
      refusedBodies.push(route.request().postDataBuffer());
      await route.fulfill({
        status: 429,
        headers: { "Retry-After": "0" },
        json: { hostFailure: { code: "RATE_LIMITED", phase: "NOT_STARTED" } },
      });
    },
    { times: 2 },
  );
  const limited = response();
  await refresh.focus();
  await page.keyboard.press("Enter");
  expect((await limited).status()).toBe(429);
  await expect(row).toHaveCount(0);
  expect(refusedBodies).toHaveLength(2);
  expect(refusedBodies[0]).not.toBeNull();
  expect(refusedBodies[1]).toEqual(refusedBodies[0]);
  await expect(badge).toHaveText("");
  await expect(footer.locator("time")).toHaveCount(0);
  await expect(footer.getByRole("status")).toHaveText("Couldn’t refresh");
  const retry = footer.getByRole("button", { name: "Retry", exact: true });
  await expect(retry).toBeFocused();

  const recovery = async () => {
    const restarted = response();
    await page.keyboard.press("Enter");
    const fresh = await restarted;
    const input = fresh.request().postDataJSON() as unknown;
    expect(input).toMatchObject(selection);
    expect(input).not.toHaveProperty("cursor");
    expect(await fresh.json()).toMatchObject({ outcome: { kind: "SUCCEEDED" } });
    await expect(row).toHaveCount(1);
    await expect(badge).toHaveText(await delivered(Promise.resolve(fresh)));
    await expect(footer.getByRole("status")).toHaveCount(0);
    await expect(queue.getByRole("alert")).toHaveCount(0);
    await expect(anchor).toBeFocused();
  };
  return { anchor, badge, footer, path, queue, recovery, retry, row, selection };
};

for (const area of ["case", "reminder"] as const) {
  test(`${area} queue masks old rows after a rate-limited refresh and retries with the real server`, async ({
    page,
  }) => {
    const { recovery } = await openRateLimitedQueue(page, area, `Refresh retry ${area}`);
    await recovery();
  });

  test(`${area} queue signals a pending retry and recovers by keyboard after transport failure`, async ({
    page,
  }) => {
    const { anchor, badge, footer, path, queue, recovery, retry, row } = await openRateLimitedQueue(
      page,
      area,
      `Interrupted retry ${area}`,
    );
    const held = Promise.withResolvers<void>();
    const interrupt = Promise.withResolvers<void>();
    const route = `**${path}`;
    let requests = 0;
    await page.route(route, async (pending) => {
      requests += 1;
      held.resolve();
      await interrupt.promise;
      await pending.abort("failed");
    });

    try {
      await page.keyboard.press("Enter");
      await held.promise;
      const loadingText = area === "case" ? "Loading cases…" : "Loading…";
      await expect(queue.getByRole("status").filter({ hasText: loadingText })).toBeVisible();
      await expect(retry).toHaveCount(0);
      await expect(footer.getByRole("status")).toHaveCount(0);
      await expect(row).toHaveCount(0);
      await expect(badge).toHaveText("…");
      await expect(anchor).toBeFocused();

      await page.keyboard.press("Enter");
      const retained =
        area === "case" ? anchor : queue.getByRole("searchbox", { name: "Filter this view" });
      await retained.focus();
      interrupt.resolve();
      const alert = queue.getByRole("alert");
      const firstPage = alert.getByRole("button", { name: "Try again", exact: true });
      await expect(firstPage).toBeEnabled();
      await expect(retained).toBeFocused();
      await expect(row).toHaveCount(0);
      await expect(badge).toHaveText("");
      expect(requests).toBe(1);

      await page.unroute(route);
      await firstPage.focus();
      await recovery();
    } finally {
      interrupt.resolve();
    }
  });

  test(`${area} queue drops a delayed old retry when the user switches tabs`, async ({ page }) => {
    const { path, queue, row, selection } = await openRateLimitedQueue(
      page,
      area,
      `Delayed retry ${area}`,
    );
    const fetched = Promise.withResolvers<number>();
    const release = Promise.withResolvers<void>();
    const settled = Promise.withResolvers<void>();
    await page.route(`**${path}`, async (route) => {
      const input = route.request().postDataJSON() as RequestByEndpoint[
        "case.list" | "reminder.list"];
      if (input.view !== selection.view) {
        await route.continue();
        return;
      }
      const response = await route.fetch();
      fetched.resolve(response.status());
      await release.promise;
      await route.fulfill({ response }).catch(() => undefined);
      settled.resolve();
    });

    try {
      await page.keyboard.press("Enter");
      expect(await fetched.promise).toBe(200);
      const next = page.waitForResponse((reply) => {
        if (new URL(reply.url()).pathname !== path) {
          return false;
        }
        const input = reply.request().postDataJSON() as RequestByEndpoint[
          "case.list" | "reminder.list"];
        return input.view === "OVERDUE";
      });
      const tab = queue.getByRole("tab", { name: /^Overdue/u });
      await tab.focus();
      await page.keyboard.press("Enter");
      const overdue = await next;
      expect(overdue.ok()).toBe(true);
      // A case view counts every overdue case, not only the one the search text finds.
      const count =
        area === "case" ? await deliveredViewCount(overdue, "case.list", "OVERDUE") : "0";
      await expect(tab).toHaveAttribute("aria-selected", "true");
      await expect(tab.locator(".view-count")).toHaveText(count);

      release.resolve();
      await settled.promise;
      await page.evaluate(
        () =>
          new Promise<void>((resolve) => {
            requestAnimationFrame(() => {
              requestAnimationFrame(() => {
                resolve();
              });
            });
          }),
      );
      await expect(row).toHaveCount(0);
      await expect(tab.locator(".view-count")).toHaveText(count);
      await expect(queue.getByRole("alert")).toHaveCount(0);
    } finally {
      release.resolve();
    }
  });
}
