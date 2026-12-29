import { chooseOption } from "./workspace-navigation";
import { randomUUID } from "node:crypto";
import type { ResponseFor } from "@contracts/client";
import { expect, test, type Page } from "./fixtures";
import { applyPeople, selectedActor, syntheticPrincipals } from "./people-setup";
import { reviewedPeopleBinding } from "./people-revision";
import { retainResponseBodies } from "./response-bodies";
import { authenticateSteward, login, openAuthenticated, seedSignedOut } from "./session-helpers";
import { casePath } from "../src/routing/routes";
import { operationId } from "../src/operation/operationId";
import { workRequest } from "./work-workflow";

const reactivate = async (page: Page) => {
  await page.bringToFront();
  const received = page
    .waitForResponse((response) => new URL(response.url()).pathname === "/api/case.get")
    .then(async (response) => (await response.json()) as ResponseFor<"case.get", "HUMAN">);
  const [reply] = await Promise.all([
    received,
    page.evaluate(() => window.dispatchEvent(new Event("focus"))),
  ]);
  return reply;
};

test("separate browser sessions lose restricted related facts on activation @engine", async ({
  page,
  browser,
  baseURL,
}) => {
  test.setTimeout(150_000);
  const independent = await browser.newContext({
    baseURL: baseURL!,
    ignoreHTTPSErrors: true,
    storageState: { cookies: [], origins: [] },
  });
  const marker = randomUUID().slice(0, 8);
  const sourceFact = `PRIVATE-SOURCE-${marker}`;
  const targetFact = `PRIVATE-TARGET-${marker}`;
  const relation = `PRIVATE-RELATION-${marker}`;
  try {
    const operator = await independent.newPage();
    await seedSignedOut(operator);
    await operator.goto("/", { waitUntil: "commit" });
    await login(operator);
    const open = async (fact: string) => {
      const caseId = operationId();
      await applyPeople(operator, {
        operationId: caseId,
        task: "case.open",
        binding: { kind: "CASE", expectedRevision: 0 },
        inputs: { "field:incidentDescription": fact },
      });
      return caseId;
    };
    const sourceId = await open(sourceFact);
    const targetId = await open(targetFact);
    const otherId = await open(`PRIVATE-SCOPE-CONTROL-${marker}`);
    await applyPeople(operator, {
      operationId: operationId(),
      task: "link.add",
      binding: { kind: "LINK", target: { kind: "ID", caseId: sourceId } },
      inputs: { "input:relatedCase": { kind: "ID", caseId: targetId }, "input:linkNote": relation },
    });
    const { issuer, ownerSubject } = await syntheticPrincipals();
    const owner = await selectedActor(operator, { kind: "HUMAN", issuer, subject: ownerSubject });
    const change = async (
      task: "people.grant" | "people.revoke",
      role: "CASE_READER" | "CASE_HANDLER" | "PAYMENT_RECORDER",
      caseId?: string,
    ) =>
      applyPeople(operator, {
        operationId: operationId(),
        task,
        binding: await reviewedPeopleBinding(operator, owner),
        inputs: {
          "input:role": role,
          "input:scope":
            caseId === undefined
              ? { kind: "INSTALLATION" }
              : { kind: "CASE", target: { kind: "ID", caseId } },
        },
      });
    await change("people.grant", "CASE_READER", sourceId);
    await change("people.grant", "CASE_READER", targetId);
    await change("people.grant", "CASE_READER", otherId);
    await change("people.revoke", "CASE_HANDLER");
    await change("people.revoke", "PAYMENT_RECORDER");
    try {
      await openAuthenticated(page);
      await page.goto(casePath(sourceId));
      await expect(page.locator(".case-workspace")).toContainText(sourceFact);
      await expect(page.locator(".case-workspace")).toContainText(relation);
      const target = await page.context().newPage();
      await retainResponseBodies(target);
      await target.goto(casePath(targetId));
      await expect(target.locator(".case-workspace")).toContainText(targetFact);

      await operator.bringToFront();
      await change("people.revoke", "CASE_READER", targetId);
      expect((await reactivate(page)).outcome.kind).toBe("SUCCEEDED");
      await expect(page.locator(".case-workspace")).toContainText(sourceFact);
      await expect(page.locator("body")).not.toContainText(relation);
      expect((await reactivate(target)).outcome.kind).toBe("REJECTED");
      await expect(target.locator("body")).not.toContainText(targetFact);

      await operator.bringToFront();
      await change("people.revoke", "CASE_READER", sourceId);
      expect((await reactivate(page)).outcome.kind).toBe("REJECTED");
      await expect(page.locator("body")).not.toContainText(sourceFact);
      await expect(page.locator("body")).not.toContainText(relation);
    } finally {
      await operator.bringToFront();
      await change("people.grant", "CASE_HANDLER");
      await change("people.grant", "PAYMENT_RECORDER");
      await change("people.revoke", "CASE_READER", otherId);
    }
  } finally {
    await independent.close();
  }
});

test("peer erasure removes relationship details from an unchanged source on activation @engine", async ({
  page,
  browser,
  baseURL,
}) => {
  test.setTimeout(150_000);
  await openAuthenticated(page);
  const sourceId = operationId();
  const peerId = operationId();
  const linkId = operationId();
  const source = { kind: "ID", caseId: sourceId } as const;
  const peer = { kind: "ID", caseId: peerId } as const;
  const marker = randomUUID().slice(0, 8);
  const sourceFact = `ERASURE-SOURCE-${marker}`;
  const privateNote = `ERASURE-LINK-${marker}`;

  for (const [caseId, fact] of [
    [sourceId, sourceFact],
    [peerId, `ERASURE-PEER-${marker}`],
  ] as const) {
    await applyPeople(page, {
      operationId: caseId,
      task: "case.open",
      binding: { kind: "CASE", expectedRevision: 0 },
      inputs: { "field:incidentDescription": fact },
    });
  }
  await applyPeople(page, {
    operationId: linkId,
    task: "link.add",
    binding: { kind: "LINK", target: source },
    inputs: { "input:relatedCase": { kind: "ID", caseId: peerId }, "input:linkNote": privateNote },
  });
  await page.goto(casePath(sourceId));
  const workspace = page.locator(".case-workspace");
  await expect(workspace).toContainText(privateNote);

  const before = await workRequest(page, "case.get", { target: source });
  if (before.outcome.kind !== "SUCCEEDED") {
    throw new Error("Expected an authorized source observation.");
  }
  const oldReceipt = await workRequest(page, "operation.get", { operationId: linkId });
  expect(oldReceipt.outcome.kind).toBe("ACCEPTED");
  expect(JSON.stringify(oldReceipt)).toContain(linkId);

  const detachId = operationId();
  await applyPeople(page, {
    operationId: detachId,
    task: "link.remove",
    binding: { kind: "LINK", target: source, linkId },
    inputs: {},
  });
  const detached = async () => {
    const history = await workRequest(page, "case.timeline", { target: source });
    if (history.outcome.kind !== "SUCCEEDED") {
      throw new Error("Expected readable source Activity.");
    }
    return history.outcome.data.items.find((item) => item.operationId === detachId);
  };
  expect(await detached()).toMatchObject({ subject: { task: "link.remove", partId: linkId } });

  await applyPeople(page, {
    operationId: operationId(),
    task: "link.add",
    binding: { kind: "LINK", target: source },
    inputs: { "input:relatedCase": { kind: "ID", caseId: peerId }, "input:linkNote": privateNote },
  });

  const cookies = await authenticateSteward(browser, baseURL);
  const separate = await browser.newContext({ baseURL: baseURL!, ignoreHTTPSErrors: true });
  try {
    const steward = await separate.newPage();
    await openAuthenticated(steward, "Cases", cookies);
    await steward.bringToFront();
    const reviewed = await workRequest(steward, "case.get", { target: peer });
    if (
      reviewed.outcome.kind !== "SUCCEEDED" ||
      reviewed.outcome.data.erasureReviewToken === undefined
    ) {
      throw new Error("Expected an authorized erasure review.");
    }
    await applyPeople(
      steward,
      {
        operationId: operationId(),
        task: "case.erase",
        binding: {
          kind: "CASE",
          target: peer,
          expectedRevision: reviewed.outcome.data.revision,
          erasureReviewToken: reviewed.outcome.data.erasureReviewToken,
        },
        inputs: {},
      },
      "synthetic-steward",
    );

    const current = await reactivate(page);
    if (current.outcome.kind !== "SUCCEEDED" || current.outcome.document.subject.kind !== "CASE") {
      throw new Error("Expected the unchanged source to remain readable.");
    }
    expect(current.outcome.document.subject.revision).toBe(before.outcome.data.revision);
    await expect(workspace).toContainText(sourceFact);
    await expect(page.locator("body")).not.toContainText(privateNote);
    const history = await workRequest(page, "case.timeline", { target: source });
    expect(history.outcome.kind).toBe("SUCCEEDED");
    expect(JSON.stringify(history)).toContain(linkId);
    expect(JSON.stringify(history)).not.toContain(privateNote);
    expect(await detached()).toMatchObject({ subject: null, changes: { kind: "WITHHELD" } });
    const receipt = await workRequest(page, "operation.get", { operationId: linkId });
    expect(receipt.outcome.kind).toBe("ACCEPTED");
    expect(JSON.stringify(receipt)).toContain(linkId);
    expect(JSON.stringify(receipt)).not.toContain(privateNote);
    expect(JSON.stringify(receipt)).not.toContain(peerId);
  } finally {
    await separate.close();
  }
});

test("corrects a required related-case selection in place and records both alternatives", async ({
  page,
}) => {
  test.setTimeout(120_000);
  await openAuthenticated(page);

  const open = async () => {
    const caseId = operationId();
    await applyPeople(page, {
      operationId: caseId,
      task: "case.open",
      binding: { kind: "CASE", expectedRevision: 0 },
      inputs: {},
    });
    const observation = await workRequest(page, "case.get", { target: { kind: "ID", caseId } });
    if (observation.outcome.kind !== "SUCCEEDED") {
      throw new Error("A new case should be readable.");
    }
    return { caseId, reference: observation.outcome.data.caseReference };
  };

  const source = await open();
  const byReference = await open();
  const byId = await open();
  await page.goto(casePath(source.caseId));

  let previews = 0;
  page.on("request", (request) => {
    if (new URL(request.url()).pathname === "/api/operation.preview") {
      previews += 1;
    }
  });
  const add = () => page.getByRole("button", { name: "Add related case", exact: true }).click();
  const editor = page.getByRole("dialog");
  const mode = editor.getByRole("combobox", { name: "Select case by" });
  const reference = editor.getByRole("textbox", { name: "Related case reference", exact: true });
  const id = editor.getByRole("textbox", { name: "Related case ID", exact: true });
  const review = editor.getByRole("button", { name: "Review changes", exact: true });
  const blank = async (field: typeof reference) => {
    await review.click();
    await expect(field).toHaveAttribute("aria-invalid", "true");
    await expect(field).toBeFocused();
    await expect(field).toHaveAccessibleDescription("Choose a related case by reference or ID.");
    expect(previews).toBe(0);
  };
  const record = async (
    target: { kind: "REFERENCE"; caseReference: string } | { kind: "ID"; caseId: string },
  ) => {
    const submitted = page.waitForRequest(
      (request) => new URL(request.url()).pathname === "/api/operation.preview",
    );
    await review.click();
    expect((await submitted).postDataJSON()).toMatchObject({
      task: "link.add",
      inputs: { "input:relatedCase": target },
    });
    await editor.locator("[data-confirm-operation]").click();
    await expect(editor).toHaveCount(0);
  };

  await add();
  await blank(reference);
  await reference.fill(byReference.reference);
  await chooseOption(page, mode, "ID");
  await expect(reference).toHaveCount(0);
  await id.fill(byId.caseId);
  await id.clear();
  await blank(id);
  await chooseOption(page, mode, "REFERENCE");
  await expect(id).toHaveCount(0);
  await reference.fill(byReference.reference);
  await record({ kind: "REFERENCE", caseReference: byReference.reference });

  await add();
  await chooseOption(page, mode, "ID");
  await id.fill(byId.caseId);
  await record({ kind: "ID", caseId: byId.caseId });
  const current = await workRequest(page, "case.get", {
    target: { kind: "ID", caseId: source.caseId },
  });
  expect(current.outcome).toMatchObject({
    kind: "SUCCEEDED",
    data: {
      relatedCases: {
        outgoing: expect.arrayContaining([
          expect.objectContaining({
            case: expect.objectContaining({ caseId: byReference.caseId }),
          }),
          expect.objectContaining({ case: expect.objectContaining({ caseId: byId.caseId }) }),
        ]),
      },
    },
  });
});
