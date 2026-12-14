import { expectInputRefusal, issueMeanings } from "./input-refusal-expectations";
import { randomUUID } from "node:crypto";

import { expect, test } from "./fixtures";

import { startOpen } from "./case-workflow";
import { pauseJsonReply, trackForegroundRequests } from "./localization-support";
import { fillBusinessField } from "./typed-entry";
import { expectAccessible, openAuthenticated } from "./session-helpers";

test("focuses named fields for malformed amount and subsequent policy refusal", async ({
  page,
}) => {
  await openAuthenticated(page);
  await startOpen(page, `INVALID-${randomUUID().slice(0, 8)}`);
  const amount = page.getByLabel("Claimed amount", { exact: true });
  await amount.fill("00.10");
  const requests = trackForegroundRequests(page);
  await page.getByRole("button", { name: "Review changes" }).click();
  await expectInputRefusal(page, amount, "en", {
    meaning: issueMeanings.en.claimedAmount,
    issue: "Enter the amount using the displayed number format.",
  });
  await expect(page.locator("[data-error-summary]")).toBeFocused();
  await page.locator("[data-error-summary]").getByRole("link").click();
  await expect(amount).toBeFocused();
  await expect(amount).toHaveAttribute("aria-invalid", "true");
  expect(requests).toEqual([]);
  await expect(amount).toHaveValue("00.10");
  await amount.fill("0.10");
  await fillBusinessField(page, "claimedCurrency", "EUR");
  const name = page.getByLabel("Policy number", { exact: true });
  await name.fill("A".repeat(81));
  const policy = await pauseJsonReply(page, "operation.preview");
  await page.getByRole("button", { name: "Review changes" }).click();
  const { outcome } = (await policy.ready).reply;
  expect(outcome.kind).toBe("REJECTED");
  if (outcome.kind === "REJECTED") {
    if (outcome.rejection.kind !== "INPUT") {
      throw new Error("Expected semantic input issues.");
    }
    expect(outcome.rejection.advice.action).toBe("CORRECT_INPUT");
    expect(outcome.rejection.issues).toHaveLength(1);
    expect(outcome.rejection.issues[0]).toMatchObject({
      input: "field:policyNumber",
      row: null,
      message: {
        messageId: "diagnostic.TOO_LONG",
        arguments: [{ key: "maximumCharacters", value: { kind: "COUNT", value: 80 } }],
      },
    });
  }
  policy.release();
  await expectInputRefusal(page, name, "en", {
    meaning: issueMeanings.en.policyNumber,
    issue: "Use at most 80 characters.",
  });
  await expect(page.locator("[data-error-summary]")).toBeFocused();
  await page.locator("[data-error-summary]").getByRole("link").click();
  await expect(name).toBeFocused();
  await expect(name).toHaveAttribute("aria-invalid", "true");
  await expect(name).toHaveAttribute("aria-describedby", /\S/u);
  await expectAccessible(page);
});
