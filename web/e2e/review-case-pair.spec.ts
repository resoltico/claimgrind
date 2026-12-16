import type { HumanDocument, RequestByEndpoint, ResponseFor } from "@contracts/client";
import { expect, test } from "./fixtures";
import { completeAct, openCase } from "./case-workflow";
import { actPath } from "../src/routing/routes";
import { openAuthenticated } from "./session-helpers";
import { fillNamedField } from "./typed-entry";

type Probe = "different-case" | "wrong-pair" | "wrong-observed-reference" | "valid";
type Opened = Awaited<ReturnType<typeof openCase>>;

const substitute = (document: HumanDocument, selected: Opened, other: Opened, probe: Probe) => {
  const identity = document.screen.regions.find(({ role }) => role === "IDENTITY");
  if (identity?.content.kind !== "ENTRIES") {
    throw Error("Expected real review identity.");
  }
  const original = identity.content.entries.find(({ key }) => key === "reference");
  expect(original?.value).toEqual({ kind: "REFERENCE", value: selected.caseReference });
  if (document.subject.kind !== "REVIEW" || document.subject.case === undefined) {
    throw Error("Expected the Core-authored case identity pair.");
  }
  expect(document.subject.case).toEqual({
    caseId: selected.operationId,
    caseReference: selected.caseReference,
  });
  if (probe === "valid") {
    return;
  }
  if (probe !== "different-case") {
    Object.assign(document.subject, {
      case: {
        caseId: probe === "wrong-pair" ? other.operationId : selected.operationId,
        caseReference: other.caseReference,
      },
    });
  }
  Object.assign(original!, { value: { kind: "REFERENCE", value: other.caseReference } });
  const [link] = document.links;
  if (document.links.length !== 1 || link?.rel !== "OPEN_CASE") {
    throw Error("Expected real review link.");
  }
  Object.assign(link.link, {
    input: { target: { kind: "REFERENCE", caseReference: other.caseReference } },
  });
};

test("an ID-bound review rejects a substituted case identity pair @engine", async ({ page }) => {
  test.setTimeout(60_000);
  await openAuthenticated(page);
  const other = await openCase(page, "Audit distinct comparison case");
  await page.goto("/cases");
  const selected = await openCase(page, "Audit ID-bound payment case");
  expect(other.caseReference).not.toBe(selected.caseReference);
  await completeAct(page, "case.decide", {
    "Payment decision date": "2026-09-03",
    "Payable amount": "100",
    "Payable currency": "EUR",
  });
  let executions = 0;
  let probe: Probe = "different-case";
  page.on("request", (request) => {
    if (new URL(request.url()).pathname === "/api/operation.execute") {
      executions += 1;
    }
  });
  await page.route("**/api/operation.preview", async (route) => {
    const response = await route.fetch();
    const reply = (await response.json()) as ResponseFor<"operation.preview", "HUMAN">;
    if (reply.outcome.kind !== "REVIEWED") {
      throw Error("The control must return an admitted review.");
    }
    const request = route.request().postDataJSON() as RequestByEndpoint["operation.preview"];
    if (
      request.task !== "case.recordPayment" ||
      request.binding.kind !== "PAYMENT" ||
      request.binding.target.kind !== "ID"
    ) {
      throw Error("This witness requires the normal ID-bound payment operation.");
    }
    const { document } = reply.outcome.review;
    substitute(document, selected, other, probe);
    await route.fulfill({ response, json: reply });
  });
  await page.goto(actPath({ kind: "ID", caseId: selected.operationId }, "case.recordPayment"));
  await fillNamedField(page, "Paid amount", "15");
  await fillNamedField(page, "Payment currency", "EUR");
  await fillNamedField(page, "Payment date", "2026-09-04");
  const dialog = page.getByRole("dialog");
  const review = dialog.getByRole("button", { name: "Review changes", exact: true });
  for (const mutation of ["different-case", "wrong-pair", "wrong-observed-reference"] as const) {
    probe = mutation;
    await review.click();
    await expect(dialog.locator("[data-incomplete-review]")).toBeVisible();
    await expect(dialog.locator("button[data-confirm-operation]")).toBeDisabled();
    await dialog.getByRole("button", { name: "Return to editing" }).click();
  }
  probe = "valid";
  await review.click();
  await expect(dialog.locator("[data-confirm-operation]")).toBeEnabled();
  expect(executions).toBe(0);
});
