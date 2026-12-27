import { workspaceSettingsNavigation } from "./workspace-navigation";
import { randomUUID } from "node:crypto";
import { expect, test, type Locator, type Page } from "./fixtures";
import {
  type RequestByEndpoint,
  type ResponseFor,
  consumerContractIdentity,
} from "@contracts/client";
import {
  installationId,
  browserRequest,
  expectAccessible,
  openAuthenticated,
  sessionToken,
} from "./session-helpers";
import { workRequest } from "./work-workflow";
import { operationId } from "../src/operation/operationId";
import { referencePath } from "../src/routing/routes";
import { selectedActor, syntheticPrincipals } from "./people-setup";
import { reviewedPeopleBinding } from "./people-revision";
import { selectLanguage } from "./localization-support";
import { noHorizontalOverflow } from "./layout-support";

const owner = async (page: Page) => {
  await openAuthenticated(page);
  const token = await sessionToken(page);
  return { token, installationId: await installationId(page, token) };
};
type Access = Awaited<ReturnType<typeof owner>>;

const target = (caseReference: string) => ({ kind: "REFERENCE" as const, caseReference });

const execute = async (
  page: Page,
  access: Access,
  body: RequestByEndpoint["operation.execute"],
) => {
  const result = await workRequest(page, "operation.execute", body, access);
  if (result.outcome.kind !== "ACCEPTED") {
    throw new Error(`Expected accepted ${body.task}, received ${result.outcome.kind}.`);
  }
  return result.outcome.data;
};

const human = async <K extends "case.get" | "case.summary" | "operation.preview">(
  page: Page,
  access: Access,
  endpoint: K,
  body: RequestByEndpoint[K],
) => {
  const reply = await browserRequest(page, `/api/${endpoint}`, {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      "X-ClaimGrind-Antiforgery": access.token,
      "ClaimGrind-Installation": access.installationId,
      "ClaimGrind-Representation": "HUMAN",
    },
    body: JSON.stringify(body),
  });
  expect(reply.status).toBe(200);
  return reply.payload as ResponseFor<K, "HUMAN">;
};

test("renders both related directions and requires a distinct Owner for Owner rebinding", async ({
  page,
}) => {
  test.setTimeout(120_000);
  const access = await owner(page);
  const prefix = `LINKFIELD-${randomUUID().slice(0, 8)}`;
  const open = async (policy: string) => {
    const receipt = await execute(page, access, {
      operationId: operationId(),
      task: "case.open",
      binding: { kind: "CASE", expectedRevision: 0 },
      inputs: { "field:policyNumber": policy },
    });
    if (receipt.subject.kind !== "CASE") {
      throw new Error("Expected the issued case reference.");
    }
    return receipt.subject.caseReference;
  };
  const a = await open(`${prefix}-A`);
  const b = await open(`${prefix}-B`);
  const c = await open(`${prefix}-C`);

  const add = (from: string, to: string) =>
    execute(page, access, {
      operationId: operationId(),
      task: "link.add",
      binding: { kind: "LINK", target: target(from) },
      inputs: { "input:relatedCase": { kind: "REFERENCE", caseReference: to } },
    });
  const related = async (reference: string) => {
    const reply = await human(page, access, "case.get", { target: target(reference) });
    if (reply.outcome.kind !== "SUCCEEDED") {
      throw new Error("A readable case is required");
    }
    const regions = reply.outcome.document.screen?.regions.filter(
      (item) => item.role === "RELATED_CASES",
    );
    expect(regions).toHaveLength(1);
    const region = regions?.[0];
    if (region?.content.kind !== "TABLE") {
      throw new Error("Related cases require the supplied table");
    }
    return { table: region.content, actions: region.actions };
  };

  await add(a, b);
  expect((await related(a)).table.groups?.map((group) => group.title)).toEqual([
    { kind: "MESSAGE", messageId: "section.relatedCases.outgoing" },
  ]);
  const incoming = await related(b);
  expect(incoming.table.groups?.map((group) => group.title)).toEqual([
    { kind: "MESSAGE", messageId: "section.relatedCases.incoming" },
  ]);
  expect(incoming.actions?.map((act) => act.task)).toContain("link.add");
  await add(b, c);
  const both = await related(b);
  expect(both.table.groups?.map((group) => [group.title, group.count])).toEqual([
    [{ kind: "MESSAGE", messageId: "section.relatedCases.outgoing" }, 1],
    [{ kind: "MESSAGE", messageId: "section.relatedCases.incoming" }, 1],
  ]);
  await page.goto(referencePath(b));
  const region = page.locator('[data-region="RELATED_CASES"]');
  await expect(region).toContainText(a);
  await expect(region).toContainText(c);
  await expect(region.getByRole("columnheader", { name: "Case reference" })).toBeVisible();
  const incomingHeading = region.locator("tbody + tbody th[scope=rowgroup]");
  await expect(incomingHeading).toBeVisible();
  const incomingInset = await incomingHeading.evaluate((heading) => {
    const range = document.createRange();
    range.selectNodeContents(heading);
    return range.getBoundingClientRect().top - heading.getBoundingClientRect().top;
  });
  expect(incomingInset, "Space above the incoming link group").toBeGreaterThanOrEqual(12);
  await expectAccessible(page);

  const people = await syntheticPrincipals();
  for (const [subject, self] of [
    [people.ownerSubject, true],
    [people.stewardSubject, false],
  ] as const) {
    const actor = await selectedActor(page, { kind: "HUMAN", issuer: people.issuer, subject });
    const binding = await reviewedPeopleBinding(page, actor);
    const preview = await human(page, access, "operation.preview", {
      operationId: operationId(),
      task: "people.changeSignInIdentity",
      binding,
      inputs: {
        "input:principal.issuer": people.issuer,
        "input:principal.subject": `preview-${randomUUID()}`,
      },
    });
    if (self) {
      expect(preview.outcome).toMatchObject({
        kind: "REJECTED",
        rejection: { advice: { message: { messageId: "diagnostic.DISTINCT_OWNER_REQUIRED" } } },
      });
      expect(await reviewedPeopleBinding(page, actor)).toEqual(binding);
      continue;
    }
    if (preview.outcome.kind !== "REVIEWED") {
      throw new Error(`Expected a non-Owner rebind preview, received ${preview.outcome.kind}`);
    }
    const notices = preview.outcome.review.document.screen?.regions.filter(
      (item) => item.role === "NOTICE",
    );
    expect(notices).toHaveLength(1);
    expect(notices?.[0]?.content).toEqual({
      kind: "NOTICE",
      notices: [
        { messageId: "task.people.changeSignInIdentity.meaning", tone: "INFO" },
        { messageId: "notice.approvalNeeded", tone: "INFO" },
      ],
    });
    expect(await reviewedPeopleBinding(page, actor)).toEqual(binding);
  }
  await page.setViewportSize({ width: 320, height: 900 });
  await selectLanguage(page, "ar");
  await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
  await expect(region).toContainText(c);
  await noHorizontalOverflow(page, "narrow");
});

const assertReportTail = async (
  page: Page,
  access: Access,
  request: RequestByEndpoint["case.summary"],
) => {
  const continued = await human(page, access, "case.summary", request);
  if (continued.outcome.kind !== "SUCCEEDED") {
    throw new Error("HUMAN admits the remaining row");
  }
  const results = continued.outcome.document.screen?.regions.filter(
    (item) => item.role === "RESULTS",
  );
  expect(results).toHaveLength(1);
  const table = results?.[0]?.content;
  if (table?.kind !== "TABLE") {
    throw new Error("Expected the remaining report row");
  }
  expect(table.rows).toHaveLength(1);
  expect(table.columns[0]?.key).toBe("currency");
  expect(table.rows[0]?.values[0]).toEqual({ kind: "CURRENCY", value: "EUR" });
  expect(table.groups).toEqual([
    {
      title: { kind: "IDENTIFIER", value: "2022-03" },
      count: 1,
      countKind: "cases",
      rowKeys: ["2022-03:EUR"],
    },
  ]);
  expect(continued.outcome.document.nextCursor).toBeNull();
};

const summaryRoute = "**/api/case.summary";
const nextSummaryRequest = (page: Page) =>
  page.waitForRequest((request) => new URL(request.url()).pathname === "/api/case.summary");

for (const releaseOn of ["Settings", "return"] as const) {
  test(`retires a real report reply released on ${releaseOn} @engine`, async ({ page }) => {
    await owner(page);
    const reference = `REPORT-DET${randomUUID().slice(0, 8)}`;
    const writer = await page.context().newPage();
    try {
      await writer.goto("/cases");
      const token = await sessionToken(writer);
      const access = { token, installationId: await installationId(writer, token) };
      const held = Promise.withResolvers<void>();
      const release = Promise.withResolvers<void>();
      const delivered = Promise.withResolvers<void>();
      let requests = 0;
      await page.route(summaryRoute, async (route) => {
        if (++requests > 1) {
          await route.continue();
          return;
        }
        const response = await route.fetch();
        expect(response.status()).toBe(200);
        const reply = (await response.json()) as ResponseFor<"case.summary", "HUMAN">;
        expect(reply.outcome).toMatchObject({
          kind: "SUCCEEDED",
          document: {
            screen: {
              regions: expect.arrayContaining([
                expect.objectContaining({
                  role: "TOTALS",
                  content: expect.objectContaining({
                    entries: [expect.objectContaining({ value: { kind: "COUNT", value: 0 } })],
                  }),
                }),
              ]),
            },
          },
        });
        held.resolve();
        await release.promise;
        await route.fulfill({ response });
        delivered.resolve();
      });
      const path = `/cases/report?q=${reference}`;
      try {
        await page.goto(path);
        await held.promise;
        await (await workspaceSettingsNavigation(page)).click();
        await expect(page.getByRole("heading", { name: "Settings", exact: true })).toBeVisible();
        await execute(writer, access, {
          operationId: operationId(),
          task: "case.open",
          binding: { kind: "CASE", expectedRevision: 0 },
          inputs: { "field:policyNumber": reference },
        });
        const total = page.locator('[data-region="TOTALS"] [data-entry="total"] dd');
        if (releaseOn === "Settings") {
          release.resolve();
          await delivered.promise;
          await expect(total).toHaveCount(0);
        }
        await page.locator("[data-return-workspace]").click();
        await expect(page).toHaveURL(new RegExp(`${reference}$`, "u"));
        await expect(total).toHaveText("1");
        if (releaseOn === "return") {
          release.resolve();
          await delivered.promise;
          await expect(total).toHaveText("1");
        }
        expect(requests).toBe(2);
      } finally {
        release.resolve();
      }
    } finally {
      await writer.close();
    }
  });
}

test("the report's Cases link preserves an unqualified report's All selection @engine", async ({
  page,
}) => {
  await owner(page);
  await page.goto("/cases/report");
  const report = page.getByRole("region", { name: "Case report" });
  const cases = report.getByRole("link", { name: "Cases", exact: true });
  await expect(cases).toHaveAttribute("href", "/cases?view=ALL");
  await cases.press("Enter");
  await expect(page).toHaveURL(/\/cases\?view=ALL$/u);
  await page.goto("/cases");
  await expect(page).toHaveURL(/\/cases\?view=NEEDS_ATTENTION$/u);
});

const expectReportPage = async (report: Locator, pageNumber: number) => {
  await expect(report.getByText(`Report page ${pageNumber}`, { exact: true })).toHaveAttribute(
    "aria-live",
    "polite",
  );
};

const verifyReportDisclosure = async (page: Page) => {
  const report = page.getByRole("region", { name: "Case report" });
  const download = report.getByRole("button", { name: "Export report CSV" });
  const alert = report.getByRole("alert");
  const retry = alert.getByRole("button", { name: "Try again" });
  let attempts = 0;
  let release: () => void = () => undefined;
  const hold = new Promise<void>((resolve) => {
    release = resolve;
  });
  await page.route(summaryRoute, async (route) => {
    attempts += 1;
    if (attempts === 1) {
      await route.fulfill({
        status: 200,
        json: {
          representation: "HUMAN",
          outcome: {
            kind: "REJECTED",
            rejection: {
              kind: "REFUSED",
              advice: {
                message: { messageId: "diagnostic.RESOURCE_UNAVAILABLE", arguments: [] },
                action: "ASK_FOR_ACCESS",
              },
            },
          },
        },
      });
    } else if (attempts === 2 || attempts === 3) {
      await hold;
      await route.fulfill({
        status: 429,
        headers: { "Retry-After": "0" },
        json: { hostFailure: { code: "RATE_LIMITED", phase: "NOT_STARTED" } },
      });
    } else {
      await route.continue();
    }
  });
  const [denied] = await Promise.all([
    nextSummaryRequest(page),
    report.getByRole("button", { name: "Next report page" }).click(),
  ]);
  const position = denied.postDataJSON() as RequestByEndpoint["case.summary"];
  expect(position.cursor).toEqual(expect.any(String));
  await expect(retry).toBeVisible();
  await expect(download).toBeDisabled();

  try {
    const [retried] = await Promise.all([nextSummaryRequest(page), retry.click()]);
    expect(retried.postDataJSON()).toEqual(position);
    await expect(report.getByRole("status")).toHaveAttribute("aria-busy", "true");
    await expect(download).toBeDisabled();
  } finally {
    release();
  }
  await expect(retry).toBeVisible();
  await expect(download).toBeDisabled();
  const [revalidated] = await Promise.all([nextSummaryRequest(page), retry.click()]);
  expect(revalidated.postDataJSON()).toEqual(position);
  await expectReportPage(report, 2);
  await expect(download).toBeEnabled();
  await page.unroute(summaryRoute);

  await page.route(summaryRoute, (route) =>
    route.fulfill({
      status: 401,
      json: { hostFailure: { code: "SESSION_REJECTED", phase: "NOT_STARTED" } },
    }),
  );
  const rejected = page.waitForResponse(
    (response) => new URL(response.url()).pathname === "/api/case.summary",
  );
  await report.getByRole("button", { name: "Restart report" }).click();
  expect((await rejected).status()).toBe(401);
  await expect(page.getByRole("heading", { name: "Your session ended" })).toBeVisible();
  await expect(report).toHaveCount(0);
  await expect(download).toHaveCount(0);
  await page.unroute(summaryRoute);
};

const finishBrowserReport = async (page: Page, prefix: string) => {
  await page.route("**/api/case.list", (route) =>
    route.fulfill({
      status: 429,
      json: { hostFailure: { code: "RATE_LIMITED", phase: "NOT_STARTED" } },
    }),
  );
  await page.goto(`/cases?view=ALL&q=${encodeURIComponent(prefix)}`);
  await expect(page.getByRole("heading", { name: "Cases", exact: true })).toBeVisible();
  const cases = page.getByRole("tabpanel", { name: /^Case view All\b/u });
  await cases.getByRole("button", { name: "Export", exact: true }).press("Enter");
  await page.getByRole("menuitem", { name: "Case report", exact: true }).press("Enter");
  await expect(page).toHaveURL(/\/cases\/report\?/u);
  const report = page.getByRole("region", { name: "Case report" });
  await expect(report.locator('[data-region="RESULTS"]')).toBeVisible();
  const grouping = report.getByRole("combobox", { name: "Group by" });
  const heading = report.getByRole("heading", { name: "Case report" });
  const download = report.getByRole("button", { name: "Export report CSV" });
  const reachGrouping = async () => {
    await expect(heading).toBeFocused();
    await expect(download).toBeEnabled();
    await page.keyboard.press("Shift+Tab");
    await expect(
      report
        .getByRole("navigation", { name: "Breadcrumb" })
        .getByRole("link", { name: "Cases", exact: true }),
    ).toBeFocused();
    await page.keyboard.press("Tab");
    await expect(download).toBeFocused();
    await page.keyboard.press("Tab");
    await expect(report.getByRole("searchbox")).toBeFocused();
    for (let step = 0; step < 12; step += 1) {
      if (await grouping.evaluate((control) => document.activeElement === control)) {
        break;
      }
      await page.keyboard.press("Tab");
    }
    await expect(grouping).toBeFocused();
  };
  await reachGrouping();
  await grouping.scrollIntoViewIfNeeded();
  // Open after scrolling has settled so nonmodal popup dismissal keeps its normal behavior.
  await page.evaluate(
    () =>
      new Promise<void>((done) => {
        requestAnimationFrame(() => {
          requestAnimationFrame(() => {
            done();
          });
        });
      }),
  );
  await grouping.press("Home");
  await expect(page.getByRole("listbox")).toBeVisible();
  await page.keyboard.press("ArrowDown");
  await page.keyboard.press("ArrowDown");
  await expect(page.getByRole("option", { name: "Received month" })).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(page).toHaveURL(/[?&]groupBy=RECEIVED_MONTH(?:&|$)/u);
  const groupedLink = page.url();
  await page.reload();
  await expect(grouping).toHaveText("Received month");
  await page.goBack();
  await expect(grouping).toHaveText("Any");
  await page.goForward();
  await expect(page).toHaveURL(groupedLink);
  await expect(grouping).toHaveText("Received month");

  const next = report.getByRole("button", { name: "Next report page" });
  const restart = report.getByRole("button", { name: "Restart report" });
  const exportCsv = async () => {
    const completed = page.waitForResponse(
      (reply) => new URL(reply.url()).pathname === "/api/export",
    );
    await expect(download).toBeEnabled();
    await download.click();
    const reply = await completed;
    expect(reply.status()).toBe(200);
    expect(reply.request().postDataJSON()).toEqual({
      query: "case.summary",
      selection: { view: "ALL", text: prefix, groupBy: "RECEIVED_MONTH" },
    });
    expect((await reply.text()).trimEnd().split("\r\n")).toHaveLength(52);
    await expect(report.getByText("CSV download started.", { exact: true })).toHaveAttribute(
      "aria-live",
      "polite",
    );
  };

  await expect(next).toBeVisible();
  const firstGroup = report.locator("tbody").first();
  await expect(firstGroup.locator('th[scope="rowgroup"]')).toHaveText("2018-01 · 1 case");
  await expect(firstGroup.locator("tr:not(.table-group) td").first()).toHaveAttribute(
    "data-column",
    "currency",
  );
  await exportCsv();

  await next.focus();
  await page.keyboard.press("Enter");
  await reachGrouping();
  await expectReportPage(report, 2);
  await expect(next).toHaveCount(0);

  await restart.focus();
  await page.keyboard.press("Enter");
  await expect(heading).toBeFocused();
  await expectReportPage(report, 1);
  await expect(next).toBeVisible();

  await page.route(summaryRoute, (route) => {
    const request = route.request().postDataJSON() as RequestByEndpoint["case.summary"];
    return request.cursor === undefined
      ? route.continue()
      : route.continue({ postData: JSON.stringify({ ...request, cursor: "bad!" }) });
  });
  await next.focus();
  await page.keyboard.press("Enter");
  const alert = report.getByRole("alert");
  await expect(alert).toContainText("This page link is no longer valid");
  await expect(alert.getByRole("button", { name: "Try again" })).toHaveCount(0);
  await expect(restart).toHaveCount(1);
  await expect(download).toBeDisabled();
  const [restarted] = await Promise.all([
    nextSummaryRequest(page),
    alert.getByRole("button", { name: "Restart report" }).press("Enter"),
  ]);
  expect(restarted.postDataJSON()).toEqual({
    view: "ALL",
    text: prefix,
    groupBy: "RECEIVED_MONTH",
    limit: 50,
  });
  await expect(heading).toBeFocused();
  await expectReportPage(report, 1);
  await expect(next).toBeVisible();
  await page.unroute(summaryRoute);
  await exportCsv();
  await verifyReportDisclosure(page);
};

test("traverses the live 51-month report and complete CSV with independent page bounds", async ({
  page,
}) => {
  test.setTimeout(120_000);
  const access = await owner(page);
  const prefix = `REPORTFIELD-${randomUUID().slice(0, 8)}`;
  for (let index = 0; index < 51; index += 1) {
    const month = new Date(Date.UTC(2018, index, 1)).toISOString().slice(0, 10);
    await execute(page, access, {
      operationId: operationId(),
      task: "case.open",
      binding: { kind: "CASE", expectedRevision: 0 },
      inputs: {
        "field:policyNumber": `${prefix}-${index}`,
        "field:receivedDate": month,
        "field:claimedAmount": "1",
        "field:claimedCurrency": "EUR",
      },
    });
  }

  const selection = { text: prefix, groupBy: "RECEIVED_MONTH" as const };
  const request = { ...selection, limit: 50 };
  const first = await workRequest(page, "case.summary", request, access);
  if (first.outcome.kind !== "SUCCEEDED") {
    throw new Error("Report requires an authorized first page");
  }
  const initial = first.outcome.data;
  expect(initial.counts.total).toBe(51);
  expect(initial.groups).toHaveLength(50);
  expect(initial.groups[0]).toEqual({
    group: { kind: "MONTH", value: "2018-01" },
    count: 1,
    currencies: [
      { currency: "EUR", claimed: { amount: "1", cases: 1 }, payable: null, netPaid: null },
    ],
  });
  expect(initial.groups[49]?.group).toEqual({ kind: "MONTH", value: "2022-02" });
  if (initial.nextCursor === null) {
    throw new Error("The first page must continue");
  }
  await assertReportTail(page, access, { ...request, cursor: initial.nextCursor });
  const download = await page.request.post("/api/export", {
    headers: {
      "ClaimGrind-Contract": consumerContractIdentity,
      "X-ClaimGrind-Antiforgery": access.token,
      "ClaimGrind-Installation": access.installationId,
      Origin: new URL(page.url()).origin,
    },
    data: { query: "case.summary", selection },
  });
  expect(download.status()).toBe(200);
  const bytes = await download.body();
  expect(Number(download.headers()["content-length"])).toBe(bytes.length);
  const lines = bytes.toString("utf8").trimEnd().split("\r\n");
  expect(lines).toHaveLength(52);
  expect(lines[0]).toBe(
    "group,casesInGroup,currency,claimed,claimedCases,payable,payableCases,netPaid,netPaidCases",
  );
  expect(lines[1]).toBe("2018-01,1,EUR,1,1,,,,");
  expect(lines[51]).toBe("2022-03,1,EUR,1,1,,,,");
  await finishBrowserReport(page, prefix);
});

test("keeps focus on report controls during selection and history changes @engine", async ({
  page,
}) => {
  await owner(page);
  await page.goto("/cases/report?q=FocusCheck");
  const grouping = page.getByRole("combobox", { name: "Group by" });
  await grouping.press("ArrowDown");
  const options = page.getByRole("option");
  const outcome = page.getByRole("option", { name: "Closure outcome" });
  const names = await options.allTextContents();
  const position = names.indexOf("Closure outcome");
  expect(position).toBeGreaterThan(0);
  for (let index = 0; index < position; index += 1) {
    await page.keyboard.press("ArrowDown");
  }
  await expect(outcome).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(page).toHaveURL(/[?&]groupBy=OUTCOME(?:&|$)/u);
  await expect(grouping).toHaveText("Closure outcome");
  await expect(grouping).toBeFocused();
  await page.goBack();
  await expect(grouping).toHaveText("Any");
  await expect(grouping).toBeFocused();
  await page.goForward();
  await expect(grouping).toHaveText("Closure outcome");
  await expect(grouping).toBeFocused();
  await page.getByRole("button", { name: /Clear .*FocusCheck/u }).press("Enter");
  await expect(page).toHaveURL(/\/cases\/report\?groupBy=OUTCOME$/u);
  await expect(page.getByRole("searchbox")).toBeFocused();
});

test("keeps report search focused after submitting or clearing a query @engine", async ({
  page,
}) => {
  const access = await owner(page);
  const prefix = `REPORT-SEARCH-${randomUUID().slice(0, 8)}`;
  const query = `${prefix}-first`;
  for (const [policy, received] of [
    [query, "2012-02-01"],
    [`${prefix}-second`, "2012-03-01"],
  ] as const) {
    await execute(page, access, {
      operationId: operationId(),
      task: "case.open",
      binding: { kind: "CASE", expectedRevision: 0 },
      inputs: { "field:policyNumber": policy, "field:receivedDate": received },
    });
  }
  await page.goto("/cases/report?view=ALL&groupBy=RECEIVED_MONTH");
  const report = page.getByRole("region", { name: "Case report" });
  const search = report.getByRole("searchbox");
  const groups = report.locator('th[scope="rowgroup"]');
  const first = groups.filter({ hasText: "2012-02 · 1 case" });
  const second = groups.filter({ hasText: "2012-03 · 1 case" });
  await expect(first).toBeVisible();
  await expect(second).toBeVisible();

  const verify = async (text: string | null) => {
    await expect(page).toHaveURL(
      (url) =>
        url.pathname === "/cases/report" &&
        url.searchParams.get("view") === "ALL" &&
        url.searchParams.get("groupBy") === "RECEIVED_MONTH" &&
        url.searchParams.get("q") === text,
    );
    await expect(first).toBeVisible();
    if (text === null) {
      await expect(second).toBeVisible();
    } else {
      await expect(groups).toHaveCount(1);
    }
    await expect(search).toHaveValue(text ?? "");
    await expect(search).toBeFocused();
  };

  await search.fill(query);
  await search.press("Enter");
  await verify(query);
  await search.press("Escape");
  await verify(null);

  await search.fill(query);
  await search.press("Enter");
  await verify(query);
  await report.getByRole("search").getByRole("button", { name: "Clear filters" }).click();
  await verify(null);
});

test("labels the first column within every stacked report group @engine", async ({ page }) => {
  const access = await owner(page);
  const marker = `GROUP-HEADING-${randomUUID().slice(0, 8)}`;
  for (const [month, currency] of [
    ["2012-02", "EUR"],
    ["2012-02", "USD"],
    ["2012-03", "EUR"],
  ] as const) {
    await execute(page, access, {
      operationId: operationId(),
      task: "case.open",
      binding: { kind: "CASE", expectedRevision: 0 },
      inputs: {
        "field:policyNumber": marker,
        "field:receivedDate": `${month}-01`,
        "field:claimedAmount": "42",
        "field:claimedCurrency": currency,
      },
    });
  }

  for (const width of [1280, 375, 1600]) {
    await page.setViewportSize({ width, height: 900 });
    await page.goto(`/cases/report?q=${marker}&groupBy=RECEIVED_MONTH`);
    const table = page.getByRole("region", { name: "Case report" }).locator("table");
    const headings = table.locator('th[scope="rowgroup"]');
    await expect(headings).toHaveText(["2012-02 · 2 cases", "2012-03 · 1 case"]);
    const labels = table.locator(".table-group-column-label-row");
    await expect(labels).toHaveCount(2);
    await expect(labels).toHaveText(["Currency", "Currency"]);
    if (width < 1600) {
      await expect(table.locator("thead")).toHaveCSS("position", "absolute");
      for (const label of await labels.all()) {
        await expect(label).toBeVisible();
        await expect(label.locator("..").locator("tr").nth(1)).toHaveClass(
          /table-group-column-label-row/u,
        );
        await expect(label).toHaveAttribute("aria-hidden", "true");
      }
    } else {
      await expect(table.locator("thead")).toHaveCSS("position", "static");
      for (const label of await labels.all()) {
        await expect(label).toBeHidden();
      }
    }
  }
});
