import { randomUUID } from "node:crypto";
import { readFile } from "node:fs/promises";
import { expect, test } from "./fixtures";
import type { RequestByEndpoint, ResponseFor } from "@contracts/client";
import { openAuthenticated, expectAccessible } from "./session-helpers";
import { openCase, completeAct } from "./case-workflow";
import { acceptedSubject, workRequest } from "./work-workflow";
import { fillNamedField } from "./typed-entry";
import { expectCaseReadsSettled } from "./case-readiness";
import { noHorizontalOverflow } from "./layout-support";
import { actPath } from "../src/routing/routes";

test("corrects selected payment atomically with both identities in receipt timeline and CSV @engine", async ({
  page,
}) => {
  test.setTimeout(60_000);
  await openAuthenticated(page);
  const { caseReference: reference } = await openCase(page, `CORRECT-${randomUUID().slice(0, 8)}`);
  const admitCaseDisplay = async () => {
    // Each setup write starts with a fresh display lifetime. Draft expiry and
    // explicit reauthorization are covered in private-draft-lifetime.spec.ts.
    const [current] = await Promise.all([
      page.waitForResponse((response) => new URL(response.url()).pathname === "/api/case.get"),
      page.evaluate(() => window.dispatchEvent(new Event("focus"))),
    ]);
    expect(current.ok()).toBe(true);
    await expectCaseReadsSettled(page);
  };
  await admitCaseDisplay();
  await completeAct(page, "case.decide", {
    "Payment decision date": "2026-09-03",
    "Payable amount": "100",
    "Payable currency": "EUR",
  });
  for (const bankReference of [
    "BANK-TRACE-ALPHA",
    "BANK-TRACE-BRAVO",
    "BANK-TRACE-BRAVO",
    null,
    null,
  ]) {
    await admitCaseDisplay();
    await completeAct(page, "case.recordPayment", {
      "Payment date": "2026-09-04",
      "Paid amount": "100",
      "Payment currency": "EUR",
      ...(bankReference === null ? {} : { "External reference": bankReference }),
    });
  }
  const target = { kind: "REFERENCE" as const, caseReference: reference };
  const before = await workRequest(page, "case.get", { target });
  if (before.outcome.kind !== "SUCCEEDED" || before.outcome.data.state.kind === "ERASED") {
    throw new Error("Current paid case required");
  }
  const listPayments = async () => {
    const pageOfPayments = await workRequest(page, "case.payments", { target, limit: 20 });
    if (pageOfPayments.outcome.kind !== "SUCCEEDED") {
      throw new Error("The payment selection page must be available.");
    }
    return pageOfPayments.outcome.data.items.map(({ entry }) => entry);
  };
  const recorded = await listPayments();
  const [unreferenced] = recorded.filter((entry) => entry.reference === null);
  if (unreferenced === undefined) {
    throw new Error("A payment with no external reference is required.");
  }
  const [old] = recorded.filter((entry) => entry.reference === "BANK-TRACE-BRAVO");
  if (old === undefined) {
    throw new Error("Original accepted payment required");
  }
  const payments = page.locator('.case-detail .case-payments[data-region="PAYMENTS"]');
  let writes = 0;
  let previews = 0;
  page.on("request", (request) => {
    const endpoint = new URL(request.url()).pathname;
    if (endpoint === "/api/operation.execute") {
      writes += 1;
    } else if (endpoint === "/api/operation.preview") {
      previews += 1;
    }
  });

  const canonicalTarget = { kind: "ID" as const, caseId: before.outcome.data.caseId };
  const chooserPath = actPath(canonicalTarget, "case.correctPayment");
  const selectionPath = (paymentId: string) =>
    actPath(canonicalTarget, "case.correctPayment", { kind: "CASE", paymentId });
  const exactPath = selectionPath(old.paymentId);
  const dialog = page.getByRole("dialog");
  const editAmount = dialog.getByRole("textbox", { name: "Paid amount", exact: true });
  const choose = async (selected = old) => {
    await expect(dialog.getByText("Choose the payment entry to correct.")).toBeVisible();
    await expect(
      dialog
        .locator(".data-table-cell, .data-table-stack")
        .getByText("BANK-TRACE-ALPHA", { exact: true })
        .filter({ visible: true })
        .first(),
    ).toBeVisible();
    const options = dialog.getByRole("button", { name: /^Correct payment entry/u });
    await expect(options).toHaveCount(recorded.length);
    expect(recorded.filter((entry) => entry.reference === null)).toHaveLength(2);
    for (const entry of recorded) {
      await expect(
        dialog.getByRole("button", {
          name: `Correct payment entry: ${entry.paymentId}`,
          exact: true,
        }),
      ).toHaveCount(1);
    }
    const choice = dialog.getByRole("button", {
      name: `Correct payment entry: ${selected.paymentId}`,
      exact: true,
    });
    await expect(choice).toHaveAccessibleDescription(new RegExp(selected.paymentId, "u"));
    if (selected.reference !== null) {
      await expect(choice).toHaveAccessibleDescription(new RegExp(selected.reference, "u"));
    }
    await choice.focus();
    await page.keyboard.press("Enter");
    await expect(page).toHaveURL(
      (url) => url.pathname + url.search === selectionPath(selected.paymentId),
    );
    await expect(editAmount).toHaveValue("100");
  };

  await page.goto(actPath(target, "case.correctPayment"));
  await expect(page).toHaveURL((url) => url.pathname + url.search === chooserPath);
  await choose(unreferenced);
  await page.goBack();
  await expect(page).toHaveURL((url) => url.pathname + url.search === chooserPath);
  await choose();
  await page.reload();
  await expect(page).toHaveURL((url) => url.pathname + url.search === exactPath);
  await expect(editAmount).toHaveValue("100");
  expect(previews).toBe(0);
  expect(writes).toBe(0);
  await expect(dialog.getByRole("textbox", { name: "Payment ID", exact: true })).toHaveCount(0);
  await expect(dialog.getByRole("checkbox", { name: /^Change /u })).toHaveCount(0);
  await expect(dialog.getByRole("combobox", { name: "Payment currency", exact: true })).toHaveValue(
    "EUR",
  );
  await fillNamedField(page, "Paid amount", "75");
  const previewed = page.waitForResponse(
    (response) => new URL(response.url()).pathname === "/api/operation.preview",
  );
  await dialog.getByRole("button", { name: "Review changes", exact: true }).click();
  const preview = await previewed;
  const frozen = preview.request().postDataJSON() as RequestByEndpoint["operation.execute"];
  expect(frozen).toMatchObject({
    task: "case.correctPayment",
    binding: {
      kind: "CASE",
      expectedRevision: before.outcome.data.revision,
      paymentId: old.paymentId,
    },
    inputs: {
      "field:paidAmount": "75",
    },
  });
  expect(frozen.inputs).toEqual({ "field:paidAmount": "75" });
  const review = (await preview.json()) as ResponseFor<"operation.preview", "HUMAN">;
  expect(JSON.stringify(review)).toContain(old.paymentId);
  expect(JSON.stringify(review)).toContain(frozen.operationId);
  await expect(dialog.getByRole("heading", { name: "Former payment entry" })).toBeVisible();
  await expect(dialog.getByRole("heading", { name: "Payment entry to record" })).toBeVisible();
  expect(previews).toBe(1);
  expect(writes).toBe(0);
  await expectAccessible(page);
  const executed = page.waitForResponse(
    (response) => new URL(response.url()).pathname === "/api/operation.execute",
  );
  await dialog.locator("button[data-confirm-operation]").click();
  const response = await executed;
  expect(response.request().postData()).toBe(preview.request().postData());
  const human = (await response.json()) as ResponseFor<"operation.execute", "HUMAN">;
  if (human.outcome.kind !== "ACCEPTED") {
    throw new Error("One accepted correction required");
  }
  expect(JSON.stringify(human.outcome.document)).toContain(old.paymentId);
  expect(JSON.stringify(human.outcome.document)).toContain(frozen.operationId);
  expect(JSON.stringify(human.outcome.document)).toContain("task.case.removePayment.done");
  expect(JSON.stringify(human.outcome.document)).toContain("task.case.recordPayment.done");
  await expectCaseReadsSettled(page);
  expect(writes).toBe(1);
  const subject = await acceptedSubject(page, frozen.operationId);
  if (subject.kind !== "CASE" || subject.snapshot.kind !== "DISCLOSED") {
    throw new Error("Authorized plural DATA receipt required");
  }
  expect(subject.revision).toBe(before.outcome.data.revision + 1);
  expect(subject.snapshot.payments.map((value) => [value.kind, value.entry.paymentId])).toEqual([
    ["REMOVED", old.paymentId],
    ["RECORDED", frozen.operationId],
  ]);
  const after = await listPayments();
  expect(new Set(after.map((value) => value.paymentId))).toEqual(
    new Set([
      frozen.operationId,
      ...recorded
        .filter((value) => value.paymentId !== old.paymentId)
        .map((value) => value.paymentId),
    ]),
  );
  await expect(payments.locator('[data-entry="netPaid.EUR"]')).toContainText("475.00 EUR");
  await expect(payments.locator('[data-entry="payable"]')).toContainText("100.00 EUR");
  const history = await workRequest(page, "case.timeline", { target, filter: "FACTS", limit: 50 });
  if (history.outcome.kind !== "SUCCEEDED") {
    throw new Error("Current timeline required");
  }
  const effects = history.outcome.data.items.filter(
    (value) => value.operationId === frozen.operationId,
  );
  expect(
    effects.map((value) => value.position.effectIndex).sort((left, right) => left - right),
  ).toEqual([0, 1, 2]);
  const downloaded = page.waitForEvent("download");
  await page.locator(".case-timeline-panel").getByRole("button", { name: "Download CSV" }).click();
  const download = await downloaded;
  try {
    const path = await download.path();
    if (path === null) {
      throw new Error("Complete timeline CSV required");
    }
    const text = (await readFile(path)).toString("utf8");
    expect(text).toContain(`payment.${old.paymentId}.amount`);
    expect(text).toContain(`payment.${frozen.operationId}.amount`);
    expect(text).toContain("case.correctPayment");
  } finally {
    await download.delete();
  }
  await page.setViewportSize({ width: 320, height: 900 });
  await noHorizontalOverflow(page, "narrow");
  await expectAccessible(page);
});
