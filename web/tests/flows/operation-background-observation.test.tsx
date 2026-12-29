import { act, within } from "@testing-library/react";
import { useEffect } from "react";
import userEvent from "@testing-library/user-event";
import { expect, it, vi } from "vitest";
import { operationAffordance } from "../support/affordances.fixtures";
import {
  caseDocumentInput,
  caseSubject,
  registrationInputs,
} from "../support/case-document.fixtures";
import { prefixedInputs } from "../support/submission-inputs";
import { render, screen } from "../support/presentation-test-support";
import { fields } from "../support/service-ui.fixtures";
import { editor } from "../support/presentation-state.fixtures";
import { useEndpointCache } from "../../src/hooks/EndpointProvider";
import type { CurrentCase } from "../../src/protocol/types";
import { mockEndpoint } from "../support/endpoint-mocks";
import { humanReadReply } from "../support/human-read-reply.fixtures";

const caseAt = (revision: number, policyNumber: string | null) =>
  caseDocumentInput({
    subject: { ...caseSubject, revision },
    actions: [
      operationAffordance(
        "case.amendRegistration",
        {
          kind: "CASE",
          target: { kind: "ID", caseId: caseSubject.caseId },
          expectedRevision: revision,
        },
        prefixedInputs("field:", { ...fields.registration, policyNumber }, true),
        [...registrationInputs],
        {},
      ),
    ],
    history: "FULL",
  });

const opened = caseAt(1, "Original policy");
const latest = caseAt(2, "Colleague policy");
const Workspace = ({
  observedCase,
  captureInvalidation,
}: {
  observedCase: CurrentCase | null;
  captureInvalidation: (invalidate: (() => void) | undefined) => void;
}) => {
  const cache = useEndpointCache();
  useEffect(() => {
    captureInvalidation(cache?.invalidate);
  }, [cache, captureInvalidation]);
  return editor({
    current: opened,
    initialAct: "case.amendRegistration",
    disclosureAvailable: observedCase !== null,
    observedCase,
  });
};

it("masks a draft without access and restores its opening seeds and authored values on a fresh read", async () => {
  vi.stubGlobal("fetch", vi.fn());
  const user = userEvent.setup();
  let invalidate: (() => void) | undefined;
  const captureInvalidation = (callback: (() => void) | undefined) => {
    invalidate = callback;
  };
  const workspace = (observedCase: CurrentCase | null) => (
    <Workspace observedCase={observedCase} captureInvalidation={captureInvalidation} />
  );
  const view = render(workspace(opened));
  const policy = () => screen.getByRole("textbox", { name: "Policy number" });
  const other = () => screen.getByRole("textbox", { name: "Insurer claim reference" });
  expect(policy()).toHaveValue("Original policy");
  const unchanged = (other() as HTMLInputElement).value;
  await user.clear(policy());
  await user.type(policy(), "Authored policy");

  expect(invalidate).toBeDefined();
  act(() => invalidate?.());
  view.rerender(workspace(null));
  // What the person entered stays; what the form was opened with is hidden and can't be changed.
  expect(policy()).toHaveValue("Authored policy");
  expect(policy()).not.toHaveAttribute("readonly");
  expect(other()).toHaveValue("");
  expect(other()).toHaveAttribute("readonly");
  expect(screen.queryByRole("button", { name: "Compare with latest" })).toBeNull();

  view.rerender(workspace(latest));
  expect(policy()).toHaveValue("Authored policy");
  expect(other()).toHaveValue(unchanged);
  expect(screen.getByText("This case changed after you opened the form.")).toBeVisible();
  expect(screen.getByRole("button", { name: "Compare with latest" })).toBeVisible();
  expect(fetch).not.toHaveBeenCalled();
});

it.each([
  {
    history: "FULL",
    available: true,
    recorded: null,
    latestValue: "Not recorded",
    basis: "Not recorded",
  },
  {
    history: "FULL",
    available: true,
    recorded: "Newly recorded",
    latestValue: "Newly recorded",
    basis: "Not recorded",
  },
  {
    history: "FULL",
    available: false,
    recorded: null,
    latestValue: "You do not have access to these changes.",
    basis: "Not recorded",
  },
  {
    history: "SUMMARY",
    available: true,
    recorded: null,
    latestValue: "Not recorded",
    basis: "You do not have access to these changes.",
  },
  {
    history: "NONE",
    available: true,
    recorded: null,
    latestValue: "Not recorded",
    basis: "You do not have access to these changes.",
  },
] as const)(
  "compares authorized absence with $history history and latest action available=$available, recorded=$recorded",
  async ({ history, available, recorded, latestValue, basis }) => {
    const original = caseAt(1, null);
    const changed = caseAt(2, recorded);
    const observed = { ...changed, history, actions: available ? changed.actions : [] };
    const read = mockEndpoint("case.get").mockResolvedValue({
      kind: "outcome",
      status: 200,
      value: humanReadReply("case.get", observed),
    });
    const fetch = vi.fn();
    vi.stubGlobal("fetch", fetch);
    const user = userEvent.setup();
    const form = (observedCase: CurrentCase) =>
      editor({ current: original, observedCase, initialAct: "case.amendRegistration" });
    const view = render(form(original));
    const policy = screen.getByRole("textbox", { name: "Policy number" });
    await user.type(policy, "First proposal");
    view.rerender(form(changed));
    await user.click(await screen.findByRole("button", { name: "Compare with latest" }));
    const row = await screen.findByRole("row", { name: /^Policy number /u });
    const cells = () =>
      within(row)
        .getAllByRole("cell")
        .map((cell) => cell.textContent);
    expect(cells()).toEqual([latestValue, basis, "First proposal"]);
    if (available) {
      await user.clear(policy);
      expect(screen.queryByRole("row", { name: /^Policy number /u })).toBeNull();
      await user.type(policy, "Updated proposal");
      const updated = screen.getByRole("row", { name: /^Policy number /u });
      expect(
        within(updated)
          .getAllByRole("cell")
          .map((cell) => cell.textContent),
      ).toEqual([latestValue, basis, "Updated proposal"]);
    } else {
      expect(screen.queryByRole("button", { name: "Review against latest" })).toBeNull();
    }
    expect(read).toHaveBeenCalledOnce();
    expect(fetch).not.toHaveBeenCalled();
  },
);
