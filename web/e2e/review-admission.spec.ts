import type { Region, ResponseFor } from "@contracts/client";
import { expect, test } from "./fixtures";
import { completeAct, openCase, startAct } from "./case-workflow";
import { openAuthenticated } from "./session-helpers";
import { fillNamedField } from "./typed-entry";

const damageSubject = (regions: ReadonlyArray<Region>, probe: "task-only" | "wrong-subject") => {
  const identity = regions.find(({ role }) => role === "IDENTITY");
  if (identity?.content.kind !== "ENTRIES") {
    throw Error("The control must carry the reviewed subject.");
  }
  const entries =
    probe === "task-only"
      ? identity.content.entries.filter(({ key }) => key === "task")
      : identity.content.entries.map((entry) =>
          entry.key === "reference"
            ? { ...entry, value: { kind: "REFERENCE", value: "CC-55KW-SSJ4-8HMS-G1BH-73" } }
            : entry,
        );
  Object.assign(identity.content, { entries });
};

test("confirmation requires a readable consequence from the current review @engine", async ({
  page,
}) => {
  await openAuthenticated(page);
  await openCase(page, "Review admission for payment");
  await completeAct(page, "case.decide", {
    "Payment decision date": "2026-09-03",
    "Payable amount": "100",
    "Payable currency": "EUR",
  });
  let executions = 0;
  let probe: "unreadable" | "absent" | "identity" | "task-only" | "wrong-subject" | "valid" =
    "unreadable";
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
    const { regions } = reply.outcome.review.document.screen;
    const notice = regions.find(({ role }) => role === "NOTICE");
    if (notice?.content.kind !== "NOTICE" || notice.content.notices.length === 0) {
      throw Error("The control must carry a consequence.");
    }
    if (probe === "unreadable") {
      const [original] = notice.content.notices;
      Object.assign(original!, { messageId: "audit.unrenderable.required.consequence" });
    } else if (probe === "task-only" || probe === "wrong-subject") {
      damageSubject(regions, probe);
    } else if (probe !== "valid") {
      const omittedRole = probe === "identity" ? "IDENTITY" : "NOTICE";
      Object.assign(reply.outcome.review.document.screen, {
        regions: regions.filter(({ role }) => role !== omittedRole),
      });
    }
    await route.fulfill({ response, json: reply });
  });
  await startAct(page, "case.recordPayment", "en");
  await fillNamedField(page, "Paid amount", "15");
  await fillNamedField(page, "Payment currency", "EUR");
  await fillNamedField(page, "Payment date", "2026-09-04");
  const dialog = page.getByRole("dialog");
  const review = dialog.getByRole("button", { name: "Review changes", exact: true });
  for (const damage of [
    "unreadable",
    "absent",
    "identity",
    "task-only",
    "wrong-subject",
  ] as const) {
    probe = damage;
    await review.click();
    await expect(dialog.locator("[data-incomplete-review]")).toBeVisible();
    await expect(dialog.locator("[data-confirm-operation]")).toBeDisabled();
    await dialog.getByRole("button", { name: "Return to editing" }).click();
    await expect(dialog.getByRole("textbox", { name: "Paid amount" })).toHaveValue("15");
  }
  probe = "valid";
  await review.click();
  await expect(dialog.locator("[data-confirm-operation]")).toBeEnabled();
  expect(executions).toBe(0);
});
