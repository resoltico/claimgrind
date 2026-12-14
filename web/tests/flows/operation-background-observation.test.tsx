import { act } from "@testing-library/react";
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

const caseAt = (revision: number, policyNumber: string) =>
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
        prefixedInputs("field:", { ...fields.registration, policyNumber }),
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
  expect(screen.queryByDisplayValue("Authored policy")).toBeNull();
  expect(screen.queryByRole("button", { name: "Review against latest" })).toBeNull();

  view.rerender(workspace(latest));
  expect(policy()).toHaveValue("Authored policy");
  expect(other()).toHaveValue(unchanged);
  expect(screen.getByText("This case changed after you opened the form.")).toBeVisible();
  expect(screen.getByRole("button", { name: "Review against latest" })).toBeVisible();
  expect(fetch).not.toHaveBeenCalled();
});
