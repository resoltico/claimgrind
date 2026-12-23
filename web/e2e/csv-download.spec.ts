import { randomUUID } from "node:crypto";
import { readFile } from "node:fs/promises";
import { expect, test, type Locator, type Page } from "./fixtures";
import {
  chooseOption,
  settlePopupTriggerScroll,
  workspaceSettingsNavigation,
} from "./workspace-navigation";
import { openAuthenticated } from "./session-helpers";
import { selectLanguage } from "./localization-support";
import { openCase } from "./case-workflow";
import { applyPeople } from "./people-setup";
import { operationId } from "../src/operation/operationId";
import { csvExportTransport } from "@contracts/client";
import { deliveredViewCount, reminderRows, workRequest } from "./work-workflow";
const download = async (page: Page, button: Locator, filename: string) => {
  await expect(button).toBeEnabled();
  const exporting = page.waitForResponse(
    (response) => new URL(response.url()).pathname === csvExportTransport.path,
  );
  const saved = page.waitForEvent("download");
  await button.click();
  const [response, file] = await Promise.all([exporting, saved]);
  expect(response.status()).toBe(200);
  expect(response.headers()["content-type"]).toContain("text/csv");
  expect(response.headers()["content-encoding"]).toBe("identity");
  expect(response.headers()["claimgrind-export-complete"]).toBe("true");
  expect(response.headers()["claimgrind-export-next"]).toBeUndefined();
  expect(file.suggestedFilename()).toBe(filename);
  try {
    const path = await file.path();
    if (path === null) {
      throw new Error("Completed CSV path required");
    }
    const bytes = await readFile(path);
    expect(bytes.length).toBe(Number(response.headers()["content-length"]));
    expect(bytes.length).toBeLessThanOrEqual(csvExportTransport.maximumResponseBytes);
    return { text: bytes.toString("utf8"), request: response.request().postDataJSON() as unknown };
  } finally {
    await file.delete();
  }
};
const rejectParkedDownload = async (
  page: Page,
  button: Locator,
  reopen?: () => Promise<Locator>,
) => {
  const held = Promise.withResolvers<void>();
  const release = Promise.withResolvers<void>();
  const completed = Promise.withResolvers<void>();
  await page.evaluate(() => {
    const create = URL.createObjectURL.bind(URL);
    URL.createObjectURL = (object) => {
      document.documentElement.dataset["lateExportBlob"] = "created";
      return create(object);
    };
  });
  const routePath = `**${csvExportTransport.path}`;
  await page.route(routePath, async (route) => {
    try {
      const response = await route.fetch();
      expect(response.status()).toBe(200);
      expect(response.headers()["content-type"]).toContain("text/csv");
      held.resolve();
      await release.promise;
      await route.fulfill({ response }).catch(() => undefined);
    } catch (error) {
      held.reject(error);
      throw error;
    } finally {
      completed.resolve();
    }
  });
  try {
    await button.click();
    await held.promise;
    await (await workspaceSettingsNavigation(page)).click();
    await expect(page).toHaveURL(/\/settings$/u);
    release.resolve();
    await completed.promise;
    await page.goBack();
    await expect(reopen === undefined ? button : await reopen()).toBeEnabled();
    expect(await page.locator("html").getAttribute("data-late-export-blob")).toBeNull();
  } finally {
    release.resolve();
    await page.unroute(routePath);
  }
};

const readData = <T>(reply: {
  outcome: { kind: "SUCCEEDED"; data: T } | { kind: "FAILED" | "REJECTED" };
}): T => {
  if (reply.outcome.kind !== "SUCCEEDED") {
    throw new Error(`Expected a successful DATA read, received ${reply.outcome.kind}`);
  }
  return reply.outcome.data;
};

test("Due today keeps an overdue case in its report and both server CSVs", async ({ page }) => {
  test.setTimeout(60_000);
  await openAuthenticated(page);
  await selectLanguage(page, "en");
  const { caseReference: reference } = await openCase(page, `WORK-${randomUUID().slice(0, 8)}`);
  const target = { kind: "REFERENCE", caseReference: reference } as const;
  const before = readData(await workRequest(page, "work.views", {}));
  const today = before.basis.businessDate;
  const yesterday = new Date(`${today}T12:00:00Z`);
  yesterday.setUTCDate(yesterday.getUTCDate() - 1);

  for (const [action, date] of [
    ["Earlier deadline", yesterday.toISOString().slice(0, 10)],
    ["Today's deadline", today],
  ] as const) {
    await applyPeople(page, {
      operationId: operationId(),
      task: "reminder.create",
      binding: { kind: "REMINDER", target },
      inputs: {
        "input:reminderAction": action,
        "input:reminderDueDate": date,
        "input:kind": "DEADLINE",
      },
    });
  }

  await page.goto("/cases");
  const { caseReference: other } = await openCase(page, `OTHER-${randomUUID().slice(0, 8)}`);
  await applyPeople(page, {
    operationId: operationId(),
    task: "reminder.create",
    binding: { kind: "REMINDER", target: { kind: "REFERENCE", caseReference: other } },
    inputs: {
      "input:reminderAction": "Other case deadline",
      "input:reminderDueDate": today,
      "input:kind": "DEADLINE",
    },
  });

  const selection = { text: reference, view: "DUE_TODAY", nextReminderTiming: "OVERDUE" } as const;
  const detail = readData(await workRequest(page, "case.get", { target }));
  expect(detail.work.nextReminderTiming).toBe("OVERDUE");
  expect(detail.attention).toEqual(expect.arrayContaining(["DEADLINE_OVERDUE", "DUE_TODAY"]));
  expect(detail.attention).not.toContain("OVERDUE");

  for (const view of ["DUE_TODAY", "OVERDUE"] as const) {
    const listed = readData(
      await workRequest(page, "case.list", { ...selection, view, limit: 10 }),
    );
    expect(listed.items.map((item) => item.caseReference)).toEqual([reference]);
  }
  const views = readData(await workRequest(page, "work.views", {}));
  for (const view of ["DUE_TODAY", "OVERDUE"] as const) {
    const count = (counts: typeof views.caseViews) =>
      counts.find((item) => item.view === view)?.count ?? 0;
    expect(count(views.caseViews)).toBe(count(before.caseViews) + (view === "DUE_TODAY" ? 2 : 1));
  }
  const reminders = readData(
    await workRequest(page, "reminder.list", { target, view: "TODAY", limit: 10 }),
  );
  expect(reminders.items.map((item) => item.reminder.dueDate)).toEqual([today]);

  const scoped = readData(
    await workRequest(page, "work.views", {
      cases: selection,
      reminders: { target, view: "OVERDUE", kind: "DEADLINE" },
    }),
  );
  expect(scoped.caseViews).toEqual(
    expect.arrayContaining([
      { view: "DUE_TODAY", count: 1 },
      { view: "OVERDUE", count: 1 },
    ]),
  );
  expect(scoped.reminderViews).toEqual(
    expect.arrayContaining([
      { view: "TODAY", count: 1 },
      { view: "OVERDUE", count: 1 },
    ]),
  );

  const zero = readData(
    await workRequest(page, "work.views", {
      cases: { ...selection, nextReminderTiming: "UPCOMING" },
      reminders: { target, due: "UPCOMING" },
    }),
  );
  expect(zero.caseViews.find(({ view }) => view === "DUE_TODAY")?.count).toBe(0);
  expect(zero.reminderViews.find(({ view }) => view === "TODAY")?.count).toBe(0);

  const report = await workRequest(page, "case.summary", { ...selection, limit: 10 });
  expect(report.outcome).toMatchObject({
    kind: "SUCCEEDED",
    data: {
      counts: {
        total: 1,
        nextReminderTiming: expect.arrayContaining([{ value: "OVERDUE", count: 1 }]),
      },
    },
  });

  const query = `view=DUE_TODAY&q=${encodeURIComponent(reference)}&nextReminderTiming=OVERDUE`;
  await page.goto(`/cases?${query}`);
  await expect(
    page.getByRole("row").getByRole("link", { name: reference, exact: true }),
  ).toBeVisible();
  await expect(page.getByRole("tab", { name: /^Due today/u }).locator(".view-count")).toHaveText(
    "1",
  );
  await page.getByRole("button", { name: "Export", exact: true }).click();
  const cases = await download(
    page,
    page.getByRole("menuitem", { name: "Case list (CSV)", exact: true }),
    "claimgrind-cases.csv",
  );
  expect(cases.request).toEqual({ query: "case.list", selection });
  expect(cases.text).toContain("nextReminder.timing");
  expect(cases.text.split(reference)).toHaveLength(2);

  await page.goto(`/cases/report?${query}`);
  const ungrouped = await download(
    page,
    page.getByRole("button", { name: "Export report CSV" }),
    "claimgrind-case-summary.csv",
  );
  expect(ungrouped.request).toEqual({ query: "case.summary", selection });
  expect(ungrouped.text.trim().split("\r\n").slice(1)).toEqual(["ALL_CASES,1,EUR,1200.5,1,,,,"]);

  await chooseOption(page, page.getByRole("combobox", { name: "Group by" }), "REGISTERED_MONTH");
  const summary = await download(
    page,
    page.getByRole("button", { name: "Export report CSV" }),
    "claimgrind-case-summary.csv",
  );
  expect(summary.request).toEqual({
    query: "case.summary",
    selection: { ...selection, groupBy: "REGISTERED_MONTH" },
  });
  expect(summary.text.trim().split("\n")).toHaveLength(2);

  await page.goto(
    `/cases?view=DUE_TODAY&q=${encodeURIComponent(reference)}&nextReminderTiming=UPCOMING`,
  );
  await expect(page.getByRole("tab", { name: /^Due today/u }).locator(".view-count")).toHaveText(
    "0",
  );

  await page.goto(
    `/reminders?view=TODAY&caseReference=${encodeURIComponent(reference)}&kind=DEADLINE`,
  );
  await expect(reminderRows(page)).toHaveCount(1);
  await expect(reminderRows(page)).toContainText("Today's deadline");
  await expect(page.getByRole("tab", { name: /^Today/u }).locator(".view-count")).toHaveText("1");
  await page.goto(
    `/reminders?view=TODAY&caseReference=${encodeURIComponent(reference)}&due=UPCOMING`,
  );
  await expect(page.getByRole("tab", { name: /^Today/u }).locator(".view-count")).toHaveText("0");
});

for (const area of ["case", "reminder"] as const) {
  test(`${area} queue delivers rows and tab counts together across a concurrent close`, async ({
    page,
  }) => {
    await openAuthenticated(page);
    await selectLanguage(page, "en");
    const { caseReference } = await openCase(
      page,
      `OBSERVATION-${area}-${randomUUID().slice(0, 8)}`,
    );
    const target = { kind: "REFERENCE", caseReference } as const;
    const before = readData(await workRequest(page, "work.views", {}));
    await applyPeople(page, {
      operationId: operationId(),
      task: "reminder.create",
      binding: { kind: "REMINDER", target },
      inputs: {
        "input:kind": "DEADLINE",
        "input:reminderAction": "Snapshot deadline",
        "input:reminderDueDate": before.basis.businessDate,
      },
    });

    const isCase = area === "case";
    const path = isCase ? "/api/case.list" : "/api/reminder.list";
    const view = isCase ? "DUE_TODAY" : "TODAY";
    const filter = encodeURIComponent(caseReference);
    const list = page.locator(isCase ? ".worklist" : ".reminder-queue");
    const badge = list
      .getByRole("tab", { name: isCase ? /^Due today/u : /^Today/u })
      .locator(".view-count");
    const held = Promise.withResolvers<void>();
    const resume = Promise.withResolvers<void>();

    await page.goto("/settings");
    await page.route(`**${path}`, async (route) => {
      held.resolve();
      await resume.promise;
      await route.continue();
    });
    try {
      await page.goto(
        isCase
          ? `/cases?view=${view}&q=${filter}`
          : `/reminders?view=${view}&caseReference=${filter}`,
      );
      await held.promise;

      // These labels come from the shell overview. The row count is still unknown.
      await expect(badge).toHaveText("…");
      const more = list.getByRole("button", { name: "More views", exact: true });
      await more.focus();
      await page.keyboard.press("Enter");
      await expect(
        page.getByRole("menuitem", { name: isCase ? "Closed" : "Completed", exact: true }),
      ).toBeVisible();
      await page.keyboard.press("Escape");
      await expect(more).toBeFocused();

      await applyPeople(page, {
        operationId: operationId(),
        task: "case.close",
        binding: { kind: "CASE", target, expectedRevision: 1 },
        inputs: { "field:outcome": "OTHER" },
      });
      const response = page.waitForResponse((reply) => new URL(reply.url()).pathname === path);
      resume.resolve();
      const reply = await response;
      expect(reply.ok()).toBe(true);
      // A case view counts every case due today, not only the one the search text finds.
      await expect(badge).toHaveText(
        isCase ? await deliveredViewCount(reply, "case.list", view) : "0",
      );
      const visible = isCase
        ? list.getByRole("row").getByRole("link", { name: caseReference, exact: true })
        : reminderRows(page);
      await expect(visible).toHaveCount(0);
      await expect(more).toBeVisible();

      const pageData = isCase
        ? readData(
            await workRequest(page, "case.list", {
              text: caseReference,
              view: "DUE_TODAY",
              limit: 1,
            }),
          )
        : readData(await workRequest(page, "reminder.list", { target, view: "TODAY", limit: 1 }));
      expect(pageData.items).toEqual([]);
      if (!isCase) {
        expect(pageData.viewCounts.find((item) => item.view === view)?.count).toBe(0);
      }
    } finally {
      resume.resolve();
    }
  });
}

test("downloads complete filtered CSV bytes for the four existing query selections @engine", async ({
  page,
}) => {
  test.setTimeout(120_000);
  await openAuthenticated(page);
  await selectLanguage(page, "en");
  const { caseReference: reference } = await openCase(page, `CSV-${randomUUID().slice(0, 8)}`);
  await applyPeople(page, {
    operationId: operationId(),
    task: "reminder.create",
    binding: { kind: "REMINDER", target: { kind: "REFERENCE", caseReference: reference } },
    inputs: { "input:reminderAction": "+CSV α reminder", "input:reminderDueDate": "2027-01-01" },
  });
  await page.reload();
  const timeline = page.locator(".case-timeline-panel");
  await timeline.getByRole("tab", { name: "Work and reminders", exact: true }).click();
  const history = await download(
    page,
    timeline.getByRole("button", { name: "Download CSV" }),
    "claimgrind-case-timeline.csv",
  );
  expect(history.text).toContain(reference);
  expect(history.text).toContain("'+CSV α reminder");
  expect(history.request).toMatchObject({ query: "case.timeline", selection: { filter: "WORK" } });
  await rejectParkedDownload(page, timeline.getByRole("button", { name: "Download CSV" }));
  await page.goto(`/cases?view=ALL&q=${encodeURIComponent(reference)}`);
  const showCaseCsv = async () => {
    await expect(page.locator(".worklist")).toHaveAttribute("aria-busy", "false");
    await page.getByRole("button", { name: "Export", exact: true }).click();
    return page.getByRole("menuitem", { name: "Case list (CSV)", exact: true });
  };
  const cases = await download(page, await showCaseCsv(), "claimgrind-cases.csv");
  expect(cases.text).toContain(reference);
  expect(cases.request).toEqual({
    query: "case.list",
    selection: { view: "ALL", text: reference },
  });
  await rejectParkedDownload(page, await showCaseCsv(), showCaseCsv);

  await page.goto(`/cases/report?view=ALL&q=${encodeURIComponent(reference)}`);
  const grouping = page.getByRole("combobox", { name: "Group by" });
  await settlePopupTriggerScroll(grouping);
  await grouping.press("Home");
  await expect(page.getByRole("listbox")).toBeVisible();
  await page.keyboard.press("ArrowDown");
  await expect(page.getByRole("option", { name: "Registered month" })).toBeFocused();
  await page.keyboard.press("Enter");
  const reportButton = page.getByRole("button", { name: "Export report CSV" });
  const report = await download(page, reportButton, "claimgrind-case-summary.csv");
  expect(report.request).toEqual({
    query: "case.summary",
    selection: { view: "ALL", text: reference, groupBy: "REGISTERED_MONTH" },
  });
  await rejectParkedDownload(page, reportButton);

  await page.goto(
    `/reminders?filters=manual&state=PENDING&caseReference=${encodeURIComponent(reference)}`,
  );
  const reminders = await download(
    page,
    page.getByRole("button", { name: "Download CSV" }),
    "claimgrind-reminders.csv",
  );
  expect(reminders.text).toContain(reference);
  expect(reminders.text).toContain("'+CSV α reminder");
  expect(reminders.request).toEqual({
    query: "reminder.list",
    selection: { target: { kind: "REFERENCE", caseReference: reference }, state: "PENDING" },
  });
  await page.goto("/people-history");
  const people = await download(
    page,
    page.getByRole("button", { name: "Download CSV" }),
    "claimgrind-people-history.csv",
  );
  expect(people.text.startsWith("operationId,sequence,effectIndex,")).toBe(true);
  expect(people.request).toEqual({ query: "people.history", selection: {} });
  await rejectParkedDownload(page, page.getByRole("button", { name: "Download CSV" }));

  await page.goto("/cases?view=ALL&q=csv-synthetic-no-match");
  const empty = await download(page, await showCaseCsv(), "claimgrind-cases.csv");
  expect(empty.text.trim().split("\r\n")).toHaveLength(1);
  const interrupted = await showCaseCsv();
  await expect(interrupted).toBeEnabled();
  const unexpected: string[] = [];
  page.on("download", (file) => unexpected.push(file.suggestedFilename()));
  await page.route(`**${csvExportTransport.path}`, (route) => route.abort("connectionreset"));
  await interrupted.click();
  await expect(page.locator(".csv-export").getByRole("alert")).toBeVisible();
  await expect(page.getByText("CSV download started.", { exact: true })).toHaveCount(0);
  expect(unexpected).toEqual([]);
});
