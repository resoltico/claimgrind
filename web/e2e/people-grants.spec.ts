import { chooseOption, startPeopleCreation } from "./workspace-navigation";
import { workRequest } from "./work-workflow";
import { reviewedPeopleBinding } from "./people-revision";
import { selectedActor, applyPeople } from "./people-setup";
import type { ResponseFor } from "@contracts/client";
import { randomUUID } from "node:crypto";
import { operationId as mintOperationId } from "../src/operation/operationId";

import { openCase } from "./case-workflow";
import { expect, test, type Page } from "./fixtures";
import { openAuthenticated, expectAccessible } from "./session-helpers";
import {
  noHorizontalOverflow,
  selectLanguage,
  selectFormat,
  seedPresentation,
  ui,
} from "./localization-support";
const expectPeopleControlsContained = async (page: Page) => {
  const panel = page.getByRole("dialog");
  await expect(panel).toHaveCount(1);
  const geometry = await panel.evaluate((element) => {
    const panelBounds = element.getBoundingClientRect();
    let count = 0;
    let left = panelBounds.right;
    let right = panelBounds.left;
    for (const control of element.querySelectorAll(
      'input:not([type="checkbox"]), button, a[href], summary',
    )) {
      const bounds = control.getBoundingClientRect();
      if (
        control.getClientRects().length === 0 ||
        bounds.width <= 0 ||
        bounds.height <= 0 ||
        getComputedStyle(control).visibility !== "visible"
      ) {
        continue;
      }
      const scroll = control.closest(".table-view");
      const viewport = scroll?.getBoundingClientRect();
      const visibleLeft =
        viewport === undefined ? bounds.left : Math.max(bounds.left, viewport.left);
      const visibleRight =
        viewport === undefined ? bounds.right : Math.min(bounds.right, viewport.right);
      if (visibleRight <= visibleLeft) {
        continue;
      }
      count += 1;
      left = Math.min(left, visibleLeft);
      right = Math.max(right, visibleRight);
    }
    return {
      panelLeft: panelBounds.left,
      panelRight: panelBounds.right,
      count,
      left,
      right,
    };
  });
  expect(geometry.count).toBeGreaterThan(0);
  expect(geometry.left).toBeGreaterThanOrEqual(geometry.panelLeft - 1);
  expect(geometry.right).toBeLessThanOrEqual(geometry.panelRight + 1);
};
const checkPresentation = async (page: Page, complete: boolean, count: number, name: string) => {
  const view = page.getByRole("dialog");
  await page.setViewportSize({
    width: 320,
    height: 800,
  });
  await expect(
    view.getByRole("heading", {
      name,
      exact: true,
    }),
  ).toBeVisible();
  await noHorizontalOverflow(page, "narrow");
  await expectPeopleControlsContained(page);
  for (const language of ["lv", "ar", "en"] as const) {
    await selectLanguage(page, language);
    await selectFormat(page, "lv-LV");
    await expect(
      view.getByRole("heading", {
        name,
        exact: true,
      }),
    ).toBeVisible();
    await expect(
      view.getByRole("button", {
        name: ui(language, "ui.reloadRoles"),
        exact: true,
      }),
    ).toBeEnabled();
    await expect(view.getByRole("status")).toHaveText(
      ui(language, complete ? "ui.rolesEnd" : "ui.rolesPartial"),
    );
    await expect(view.locator(".table-view tbody > tr")).toHaveCount(count);
    await noHorizontalOverflow(page, "narrow");
    await expectPeopleControlsContained(page);
  }
};
const clickPersonCell = async (page: Page) => {
  const link = page.locator('a[id^="actor-grants-"]').first();
  await link.scrollIntoViewIfNeeded();
  await link.click();
};
test("selected people grants use bounded core pages and survive presentation changes at narrow width", async ({
  page,
}) => {
  const grantRequests: string[] = [];
  page.on("request", (request) => {
    if (request.url().endsWith("/api/people.grants")) {
      grantRequests.push(request.postData() ?? "");
    }
  });
  await seedPresentation(page, "en-XA", "ar-EG");
  await openAuthenticated(page, "⟦Cààsëës⟧");
  const listingResponse = page.waitForResponse(
    (response) => new URL(response.url()).pathname === "/api/people.list",
  );
  await page.getByRole("link").and(page.locator('nav a[href="/people"]')).click();
  const listing = (await (await listingResponse).json()) as ResponseFor<"people.list", "HUMAN">;
  if (listing.outcome.kind !== "SUCCEEDED") {
    throw new Error("Directory read required");
  }
  const content = listing.outcome.document.screen.regions.find(
    (region) => region.role === "RESULTS",
  )?.content;
  if (content?.kind !== "TABLE") {
    throw new Error("Core directory table required");
  }
  const table = page.locator('table[aria-labelledby="people-title"]');
  await expect(table.locator("thead th[data-prominence]")).toHaveCount(
    content.columns.filter((column) => column.prominence !== "DETAIL").length,
  );
  await expect(table.locator("thead")).toBeVisible();
  const selected = page.locator('a[id^="actor-grants-"]').first();
  await expect(selected).toBeVisible();
  expect(grantRequests).toHaveLength(0);
  const reply = page.waitForResponse((response) => response.url().endsWith("/api/people.grants"));
  await selected.focus();
  await page.keyboard.press("Enter");
  const peopleGrantsReply = (await (await reply).json()) as ResponseFor<"people.grants", "HUMAN">;
  if (
    peopleGrantsReply.representation !== "HUMAN" ||
    peopleGrantsReply.outcome.kind !== "SUCCEEDED"
  ) {
    throw new Error("Expected a bounded actor grant page.");
  }
  const { document: grantDocument } = peopleGrantsReply.outcome;
  const account = grantDocument.screen.regions
    .flatMap((region) =>
      region.role === "ACCOUNT" && region.content.kind === "ENTRIES" ? region.content.entries : [],
    )
    .find((entry) => entry.key === "actor");
  if (account?.value.kind !== "ACTOR" || account.value.value.displayName.kind !== "NAMED") {
    throw new Error("Expected the admitted grant target to have its authored name.");
  }
  const name = account.value.value.displayName;
  const count = grantDocument.screen.regions.flatMap((region) =>
    region.content.kind === "TABLE" ? region.content.rows : [],
  ).length;
  const view = page.getByRole("dialog");
  expect(await view.evaluate((element) => element.contains(document.activeElement))).toBe(true);
  await expect(view.locator(".ui-dialog-title")).toHaveAccessibleName(name.value);
  await expect(view.locator(".table-view tbody > tr")).toHaveCount(count);
  await checkPresentation(page, grantDocument.nextCursor === null, count, name.value);
  expect(grantRequests).toHaveLength(1);
  await expectAccessible(page);
  await selectLanguage(page, "en");
  await view
    .locator(".ui-dialog-actions")
    .getByRole("button", {
      name: "Close",
      exact: true,
    })
    .click();
  await expect(view).toHaveCount(0);
  await expect(selected).toBeFocused();
  for (const width of [1280, 320]) {
    await page.setViewportSize({
      width,
      height: 900,
    });
    await clickPersonCell(page);
    expect(await view.evaluate((element) => element.contains(document.activeElement))).toBe(true);
    await expect(view.locator(".ui-dialog-title")).toHaveAccessibleName(name.value);
    await view
      .locator(".ui-dialog-actions")
      .getByRole("button", {
        name: "Close",
        exact: true,
      })
      .click();
    await expect(selected).toBeFocused();
  }
});
test("preserves historical profile contact and distinguishes global and case role scopes", async ({
  page,
}) => {
  // Four writes and their intervening authoritative reads share one workflow deadline.
  test.setTimeout(60_000);
  await openAuthenticated(page);
  const subject = `AUDIT-VIEW-${randomUUID()}`;
  const { caseReference: reference } = await openCase(
    page,
    `ROLE-VIEW-${randomUUID().slice(0, 8)}`,
  );
  const target = {
    kind: "HUMAN",
    issuer: "https://historical-issuer.example/",
    subject,
  } as const;
  const registration = mintOperationId();
  await applyPeople(page, {
    operationId: registration,
    task: "people.register",
    binding: { kind: "PEOPLE", expectedRevision: 0 },
    inputs: {
      "input:principal.kind": target.kind,
      "input:principal.issuer": target.issuer,
      "input:principal.subject": target.subject,
      "input:profile.displayName": subject,
      "input:profile.contact": "historical-browser-only@example.test",
    },
  });
  const actorId = await selectedActor(page, target);
  const profileChange = mintOperationId();
  await applyPeople(page, {
    operationId: profileChange,
    task: "people.setProfile",
    binding: await reviewedPeopleBinding(page, actorId),
    inputs: {
      "input:profile.displayName": subject,
      "input:profile.contact": "current-browser-only@example.test",
    },
  });
  await applyPeople(page, {
    operationId: mintOperationId(),
    task: "people.grant",
    binding: await reviewedPeopleBinding(page, actorId),
    inputs: { "input:role": "CASE_READER", "input:scope": { kind: "INSTALLATION" } },
  });
  await applyPeople(page, {
    operationId: mintOperationId(),
    task: "people.grant",
    binding: await reviewedPeopleBinding(page, actorId),
    inputs: {
      "input:role": "CASE_HANDLER",
      "input:scope": { kind: "CASE", target: { kind: "REFERENCE", caseReference: reference } },
    },
  });
  await page.goto("/people");
  await page.locator("#people-search").fill(subject);
  await page.locator("#people-search").press("Enter");
  const row = page.locator(".table-view tbody > tr").filter({
    hasText: subject,
  });
  await expect(row).toHaveCount(1);
  await row.getByRole("link").click();
  const profile = page.getByRole("dialog");
  const roles = profile.locator(".table-view tbody > tr");
  await expect(roles).toHaveCount(2);
  await expect(
    roles.filter({
      hasText: "Case reader",
    }),
  ).toContainText("All cases");
  const scoped = roles.filter({
    hasText: "Case handler",
  });
  await expect(scoped).toContainText("One case");
  await expect(scoped).toContainText(reference);
  await page.goto("/people-history");
  const historyLink = page.getByRole("link", { name: "Access history", exact: true });
  await expect(historyLink).toHaveAttribute("aria-current", "page");
  const openHistoryDetails = async (operation: string) => {
    const event = page.locator(
      `.people-history .region-timeline > li[data-effect$=".${operation}"]`,
    );
    await expect(event).toHaveCount(1, { timeout: 20_000 });
    await event.getByRole("button", { name: "View details", exact: true }).click();
    return page.getByRole("dialog", { name: "View details", exact: true });
  };
  const updated = await openHistoryDetails(profileChange);
  await expect(updated).toContainText("historical-browser-only@example.test");
  await expect(updated).toContainText("current-browser-only@example.test");
  await updated.getByRole("button", { name: "Close", exact: true }).first().click();
  const original = await openHistoryDetails(registration);
  await expect(original).toContainText("historical-browser-only@example.test");
  const comparison = original.locator(".timeline-comparison");
  await expect(
    comparison.locator('[data-change-label="field.principal.issuer.label"] [data-side="after"]'),
  ).toContainText("https://historical-issuer.example/");
  await expect(
    comparison.locator('[data-change-label="field.principal.subject.label"] [data-side="after"]'),
  ).toContainText(subject);
  await page.goto(`/people-history?actorId=${actorId}`);
  await expect(
    page.getByRole("heading", { name: "Account access history", exact: true }),
  ).toBeVisible();
  await expect(page.locator(".people-history")).toContainText(subject);
  await expect(historyLink).not.toHaveAttribute("aria-current");
  await expect(historyLink).toHaveAttribute("data-active-area", "true");
});

for (const task of ["people.grant", "people.admit"] as const) {
  test(`${task} focuses invalid scope selections and previews only explicit valid targets`, async ({
    page,
  }) => {
    test.setTimeout(90_000);
    await openAuthenticated(page);
    const caseId = mintOperationId();
    await applyPeople(page, {
      operationId: caseId,
      task: "case.open",
      binding: { kind: "CASE", expectedRevision: 0 },
      inputs: {},
    });
    const opened = await workRequest(page, "case.get", { target: { kind: "ID", caseId } });
    if (opened.outcome.kind !== "SUCCEEDED") {
      throw new Error("Expected the case to be readable for the scope selection.");
    }
    const { caseReference } = opened.outcome.data;
    const principal = {
      kind: "HUMAN",
      issuer: "https://audit-test.example/",
      subject: `scope-${randomUUID()}`,
    } as const;
    if (task === "people.grant") {
      await applyPeople(page, {
        operationId: mintOperationId(),
        task: "people.register",
        binding: { kind: "PEOPLE", expectedRevision: 0 },
        inputs: {
          "input:principal.kind": principal.kind,
          "input:principal.issuer": principal.issuer,
          "input:principal.subject": principal.subject,
          "input:profile.displayName": "Grant scope test account",
        },
      });
      await page.goto(`/people/${await selectedActor(page, principal)}`);
      await page.getByRole("button", { name: "Grant role", exact: true }).click();
    } else {
      await page.goto("/people");
      await startPeopleCreation(page);
    }

    const editor = page.getByRole("dialog").last();
    if (task === "people.admit") {
      await editor.locator('[name="input:principal.issuer"]').fill(principal.issuer);
      await editor.locator('[name="input:principal.subject"]').fill(principal.subject);
      await editor
        .locator('[name="input:profile.displayName"]')
        .fill("Admission scope test account");
    }
    await editor.getByRole("radio", { name: "Case reader", exact: true }).check();
    const scope = editor.getByRole("radiogroup", { name: "Grant scope", exact: true });
    const installation = scope.getByRole("radio", { name: "All cases", exact: true });
    const oneCase = scope.getByRole("radio", { name: "One case", exact: true });
    const picker = editor.getByRole("combobox", { name: "Select case by" });
    const id = editor.getByRole("textbox", { name: "Case ID", exact: true });
    const reference = editor.getByRole("textbox", { name: "Case reference", exact: true });
    const review = editor.getByRole("button", { name: "Review changes", exact: true });
    let previews = 0;
    let executions = 0;
    page.on("request", (request) => {
      const { pathname } = new URL(request.url());
      if (pathname === "/api/operation.preview") {
        previews += 1;
      }
      if (pathname === "/api/operation.execute") {
        executions += 1;
      }
    });

    await review.click();
    await expect(scope).toHaveAttribute("aria-invalid", "true");
    await expect(scope).toHaveAccessibleDescription(/A non-blank value is required/u);
    await expect(installation).toBeFocused();

    const refuse = async (field: typeof id, message: RegExp) => {
      await review.click();
      await expect(field).toHaveAttribute("aria-invalid", "true");
      await expect(field).toHaveAccessibleDescription(message);
      await expect(field).toBeFocused();
      expect(previews).toBe(0);
    };
    await oneCase.check();
    await chooseOption(page, picker, "ID");
    await refuse(id, /Enter a nonempty case UUID/u);
    await id.fill("not-a-case-id");
    await refuse(id, /Enter a nonempty case UUID/u);
    await chooseOption(page, picker, "REFERENCE");
    await reference.fill("bad reference");
    await refuse(reference, /Check the complete case reference/u);
    await reference.clear();
    await refuse(reference, /Check the complete case reference/u);

    const previewScope = async (expected: unknown) => {
      const response = page.waitForResponse(
        (reply) => new URL(reply.url()).pathname === "/api/operation.preview",
      );
      await review.click();
      const preview = await response;
      expect(preview.status()).toBe(200);
      expect(await preview.json()).toMatchObject({ outcome: { kind: "REVIEWED" } });
      const expectedGrant = { "input:role": "CASE_READER", "input:scope": expected };
      expect(preview.request().postDataJSON()).toMatchObject({
        task,
        inputs: task === "people.admit" ? { "input:grants": [expectedGrant] } : expectedGrant,
      });
      await editor.getByRole("button", { name: "Return to editing", exact: true }).click();
    };
    await reference.fill(caseReference);
    await previewScope({ kind: "CASE", target: { kind: "REFERENCE", caseReference } });
    await chooseOption(page, picker, "ID");
    await id.fill(caseId);
    await previewScope({ kind: "CASE", target: { kind: "ID", caseId } });
    await installation.check();
    await previewScope({ kind: "INSTALLATION" });
    expect(previews).toBe(3);
    expect(executions).toBe(0);
  });
}

test("admission shows every invalid selector together and keeps errors with their rows", async ({
  page,
}) => {
  test.setTimeout(90_000);
  await openAuthenticated(page);
  const caseId = mintOperationId();
  await applyPeople(page, {
    operationId: caseId,
    task: "case.open",
    binding: { kind: "CASE", expectedRevision: 0 },
    inputs: {},
  });
  const opened = await workRequest(page, "case.get", { target: { kind: "ID", caseId } });
  if (opened.outcome.kind !== "SUCCEEDED") {
    throw new Error("Expected the case to be readable for the grant rows.");
  }
  const { caseReference } = opened.outcome.data;
  await page.goto("/people");
  await startPeopleCreation(page);
  const editor = page.getByRole("dialog").last();
  await editor.locator('[name="input:principal.issuer"]').fill("https://audit-test.example/");
  await editor.locator('[name="input:principal.subject"]').fill(`scope-rows-${randomUUID()}`);
  await editor
    .locator('[name="input:profile.displayName"]')
    .fill("Admission with three grant rows");

  const row = (ordinal: number) =>
    editor.getByRole("group", { name: `Role ${ordinal}`, exact: true });
  const scope = (ordinal: number) => row(ordinal).getByRole("radiogroup", { name: "Grant scope" });
  const id = (ordinal: number) =>
    row(ordinal).getByRole("textbox", { name: "Case ID", exact: true });
  const reference = (ordinal: number) =>
    row(ordinal).getByRole("textbox", { name: "Case reference", exact: true });
  const add = editor.getByRole("button", { name: "Add role", exact: true });
  await row(1).getByRole("radio", { name: "Case reader", exact: true }).check();
  await add.click();
  await row(2).getByRole("radio", { name: "Case reader", exact: true }).check();
  await scope(2).getByRole("radio", { name: "One case", exact: true }).check();
  await chooseOption(page, row(2).getByRole("combobox", { name: "Select case by" }), "ID");
  await id(2).fill("bad-id");
  await add.click();
  await row(3).getByRole("radio", { name: "Case handler", exact: true }).check();
  await scope(3).getByRole("radio", { name: "One case", exact: true }).check();
  await reference(3).fill("bad reference");
  const idName = await id(2).getAttribute("name");
  const referenceName = await reference(3).getAttribute("name");
  expect(idName).toBeTruthy();
  expect(referenceName).toBeTruthy();

  let previews = 0;
  let executions = 0;
  page.on("request", (request) => {
    const { pathname } = new URL(request.url());
    if (pathname === "/api/operation.preview") {
      previews += 1;
    }
    if (pathname === "/api/operation.execute") {
      executions += 1;
    }
  });
  const review = editor.getByRole("button", { name: "Review changes", exact: true });
  const expectInvalidTargets = async (idRow: number, referenceRow: number) => {
    await expect(id(idRow)).toHaveAttribute("aria-invalid", "true");
    await expect(id(idRow)).toHaveAccessibleDescription(/Enter a nonempty case UUID/u);
    await expect(reference(referenceRow)).toHaveAttribute("aria-invalid", "true");
    await expect(reference(referenceRow)).toHaveAccessibleDescription(
      /Check the complete case reference/u,
    );
    expect(previews).toBe(0);
  };

  await review.click();
  await expect(scope(1)).toHaveAttribute("aria-invalid", "true");
  await expect(scope(1)).toHaveAccessibleDescription(/A non-blank value is required/u);
  await expect(scope(1).getByRole("radio", { name: "All cases", exact: true })).toBeFocused();
  await expectInvalidTargets(2, 3);
  await expect(editor.locator("[data-error-summary] a")).toHaveCount(3);

  await scope(1).getByRole("radio", { name: "All cases", exact: true }).check();
  await review.click();
  await expect(scope(1)).not.toHaveAttribute("aria-invalid", "true");
  await expect(id(2)).toBeFocused();
  await expectInvalidTargets(2, 3);

  await row(1).getByRole("button", { name: "Remove role", exact: true }).click();
  await review.click();
  await expect(id(1)).toHaveAttribute("name", idName!);
  await expect(reference(2)).toHaveAttribute("name", referenceName!);
  await expect(id(1)).toBeFocused();
  await expectInvalidTargets(1, 2);

  await id(1).fill(caseId);
  await review.click();
  await expect(id(1)).not.toHaveAttribute("aria-invalid", "true");
  await expect(reference(2)).toHaveAttribute("aria-invalid", "true");
  await expect(reference(2)).toBeFocused();
  expect(previews).toBe(0);

  await reference(2).fill(caseReference);
  const submitted = page.waitForResponse(
    (reply) => new URL(reply.url()).pathname === "/api/operation.preview",
  );
  await review.click();
  const preview = await submitted;
  expect(preview.status()).toBe(200);
  expect(await preview.json()).toMatchObject({ outcome: { kind: "REVIEWED" } });
  expect(preview.request().postDataJSON()).toMatchObject({
    task: "people.admit",
    inputs: {
      "input:grants": [
        {
          "input:role": "CASE_READER",
          "input:scope": { kind: "CASE", target: { kind: "ID", caseId } },
        },
        {
          "input:role": "CASE_HANDLER",
          "input:scope": { kind: "CASE", target: { kind: "REFERENCE", caseReference } },
        },
      ],
    },
  });
  expect(previews).toBe(1);
  expect(executions).toBe(0);
});

test("admission summary identifies rows with the same diagnostic and updates after removal", async ({
  page,
}) => {
  test.setTimeout(90_000);
  await openAuthenticated(page);
  await page.goto("/people");
  await startPeopleCreation(page);
  const editor = page.getByRole("dialog").last();
  await editor.locator('[name="input:principal.issuer"]').fill("https://audit-test.example/");
  await editor.locator('[name="input:principal.subject"]').fill(`summary-${randomUUID()}`);
  await editor.locator('[name="input:profile.displayName"]').fill("Grant summary test account");

  const row = (number: number) =>
    editor.getByRole("group", { name: `Role ${number}`, exact: true });
  const picker = (number: number) => row(number).getByRole("combobox", { name: "Select case by" });
  const id = (number: number) => row(number).getByRole("textbox", { name: "Case ID", exact: true });
  const add = editor.getByRole("button", { name: "Add role", exact: true });
  const authorScope = async (number: number) => {
    await row(number).getByRole("radio", { name: "Case reader", exact: true }).check();
    await row(number).getByRole("radio", { name: "One case", exact: true }).check();
  };
  await add.click();
  for (const number of [1, 2]) {
    await authorScope(number);
    await chooseOption(page, picker(number), "ID");
    await id(number).fill(`bad-id-${number}`);
  }

  let previews = 0;
  page.on("request", (request) => {
    if (new URL(request.url()).pathname === "/api/operation.preview") {
      previews += 1;
    }
  });
  const review = editor.getByRole("button", { name: "Review changes", exact: true });
  const summary = editor.locator("[data-error-summary]");
  const idLink = (number: number) =>
    summary.getByRole("link", {
      name: `Role ${number}, Case ID — Enter a nonempty case UUID.`,
      exact: true,
    });
  await review.click();
  await expect(summary.getByRole("listitem")).toHaveCount(2);
  await expect(summary.getByText("Enter a nonempty case UUID.", { exact: true })).toHaveCount(2);
  await idLink(1).click();
  await expect(id(1)).toBeFocused();
  await idLink(2).click();
  await expect(id(2)).toBeFocused();
  const remainingTarget = await idLink(2).getAttribute("href");
  expect(remainingTarget).toBeTruthy();

  await row(1).getByRole("button", { name: "Remove role", exact: true }).click();
  await review.click();
  await expect(summary.getByRole("listitem")).toHaveCount(1);
  await expect(summary.getByText("Enter a nonempty case UUID.", { exact: true })).toHaveCount(1);
  await expect(idLink(1)).toHaveAttribute("href", remainingTarget!);
  await idLink(1).click();
  await expect(id(1)).toHaveValue("bad-id-2");
  await expect(id(1)).toBeFocused();
  expect(previews).toBe(0);

  const reference = (number: number) =>
    row(number).getByRole("textbox", { name: "Case reference", exact: true });
  await add.click();
  await authorScope(2);
  await chooseOption(page, picker(1), "REFERENCE");
  for (const number of [1, 2]) {
    // Structurally valid references with a bad checksum reach Core.
    await reference(number).fill("CC-0000-0000-0000-0000-01");
  }
  const pending = page.waitForResponse(
    (reply) => new URL(reply.url()).pathname === "/api/operation.preview",
  );
  await review.click();
  const reply = await pending;
  expect(reply.status()).toBe(200);
  expect(await reply.json()).toMatchObject({ outcome: { kind: "REJECTED" } });
  await expect(summary.getByRole("listitem")).toHaveCount(2);
  await expect(
    summary.getByText(
      "Check the complete case reference, including its hyphens and check digits.",
      { exact: true },
    ),
  ).toHaveCount(2);
  await summary.getByRole("link", { name: /^Role 1, Case reference/u }).click();
  await expect(reference(1)).toBeFocused();
  await summary.getByRole("link", { name: /^Role 2, Case reference/u }).click();
  await expect(reference(2)).toBeFocused();
  expect(previews).toBe(1);
});
