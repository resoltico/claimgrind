import type { CaseSummary } from "@contracts/client";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { expect, it } from "vitest";
import { FindCase } from "../../src/features/work/FindCase";
import { mockEndpoint } from "../support/endpoint-mocks";
import { leaseClock } from "../support/lease-clock";
import { render, screen, waitFor } from "../support/presentation-test-support";
import { caseListData } from "../support/worklist-summary.fixtures";

const fact = "PRIVATE-SUGGESTION-CLAIMANT";
const suggestion = {
  caseId: "20000000-0000-4000-8000-000000000001",
  caseReference: "CC-55KW-SSJ4-8HMS-G1BH-73",
  headline: "UNDECIDED",
  state: {
    kind: "ACTIVE",
    parties: { CLAIMANT: [fact] },
    policyNumber: null,
    insurerClaimReference: null,
  },
} as unknown as CaseSummary;
const Find = () => {
  const [open, setOpen] = useState(true);
  return <FindCase open={open} setOpen={setOpen} returnFocusId="find-trigger" />;
};

it("removes suggestions at their deadline, keeps the typed text, and asks again on a keystroke", async () => {
  const clock = leaseClock();
  const empty = caseListData(null);
  const { value } = empty;
  const list = mockEndpoint("case.list", "DATA").mockResolvedValue({
    ...empty,
    value: {
      ...value,
      outcome: {
        ...value.outcome,
        data: { ...value.outcome.data, items: [suggestion] },
      },
    },
  });
  render(<Find />);
  const user = userEvent.setup();
  const field = await screen.findByRole("combobox");
  await user.type(field, "Typed name");
  expect(await screen.findByText(fact)).toBeVisible();
  const asked = list.mock.calls.length;

  clock.pass(15_000);
  await waitFor(
    () => {
      expect(screen.queryByText(fact)).toBeNull();
    },
    { timeout: 3_000 },
  );
  expect(field.isConnected).toBe(true);
  expect(field).toHaveValue("Typed name");
  expect(field).toHaveFocus();
  expect(list).toHaveBeenCalledTimes(asked);

  await user.type(field, "s");
  expect(await screen.findByText(fact)).toBeVisible();
  expect(list).toHaveBeenCalledTimes(asked + 1);
});
