import {
  caseSubject,
  caseDocumentInput,
  registrationInputs,
  decisionInputs,
  correctionChoices,
} from "../support/case-document.fixtures";
import { prefixedInputs } from "../support/submission-inputs";
import { operationAffordance } from "../support/affordances.fixtures";

import { chooseOption } from "../support/choice-entry";

import { render, screen } from "../support/presentation-test-support";
import userEvent from "@testing-library/user-event";
import { expect, it, vi } from "vitest";
import type { CurrentCase } from "../../src/api/service";
import { OperationEditor } from "../../src/features/operation/OperationEditor";
import { definition, fields } from "../support/service-ui.fixtures";
import { previewReply } from "../support/presentation-state.fixtures";
const current: CurrentCase = caseDocumentInput({
  subject: { ...caseSubject, caseId: "20000000-0000-4000-8000-000000000001", revision: 1 },
  actions: [
    operationAffordance(
      "case.amendRegistration",
      {
        kind: "CASE",
        target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
        expectedRevision: 1,
      },
      {
        ...prefixedInputs("field:", fields.registration ?? {}),
        ...prefixedInputs("field:", fields.finance.decision ?? {}),
      },
      registrationInputs,
      {
        "group:decision": correctionChoices.decision,
      },
    ),
    operationAffordance(
      "case.correct",
      {
        kind: "CASE",
        target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
        expectedRevision: 1,
      },
      {
        ...prefixedInputs("field:", fields.registration ?? {}),
        ...prefixedInputs("field:", fields.finance.decision ?? {}),
      },
      [...registrationInputs, ...decisionInputs, "group:decision"],
      {
        "group:decision": correctionChoices.decision,
      },
    ),
    operationAffordance(
      "case.close",
      {
        kind: "CASE",
        target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
        expectedRevision: 1,
      },
      {
        ...prefixedInputs("field:", fields.registration ?? {}),
        ...prefixedInputs("field:", fields.finance.decision ?? {}),
      },
      ["field:outcome", "field:closingNote"],
      {
        "group:decision": correctionChoices.decision,
      },
    ),
  ],
  history: "FULL",
});
const open = (act: "case.amendRegistration" | "case.correct" = "case.amendRegistration") => {
  const close = vi.fn();
  render(
    <OperationEditor
      definition={definition}
      current={current}
      observedCase={current}
      initialAct={act}
      onClose={close}
      onCommitted={vi.fn()}
      onMutationLockChange={vi.fn()}
    />,
  );
  return close;
};
it("leaves an untouched prefilled amendment directly", async () => {
  const user = userEvent.setup();
  const close = open();
  await user.click(screen.getAllByRole("button", { name: "Close" })[0]!);
  expect(close).toHaveBeenCalledOnce();
  expect(screen.queryByRole("dialog", { name: "Discard these draft changes?" })).toBeNull();
});
it("keeps a routed amendment fixed until returning to the case", async () => {
  const user = userEvent.setup();
  const close = open();
  expect(screen.queryByLabelText("Case action")).toBeNull();
  await user.click(screen.getAllByRole("button", { name: "Close" })[0]!);
  expect(close).toHaveBeenCalledOnce();
  expect(screen.queryByRole("dialog", { name: "Discard these draft changes?" })).toBeNull();
});
it("protects an amendment changed to all empty strings on Back", async () => {
  const user = userEvent.setup();
  const close = open();

  for (const input of screen.getAllByRole("textbox")) {
    await user.clear(input);
  }
  await user.click(screen.getAllByRole("button", { name: "Close" })[0]!);
  expect(
    await screen.findByRole("dialog", {
      name: "Discard these draft changes?",
    }),
  ).toBeVisible();
  await user.click(
    screen.getByRole("button", {
      name: "Keep editing",
    }),
  );
  await user.click(screen.getAllByRole("button", { name: "Close" })[0]!);
  expect(close).not.toHaveBeenCalled();
  await user.click(
    await screen.findByRole("button", {
      name: "Discard and leave",
    }),
  );
  expect(close).toHaveBeenCalledOnce();
});
it("protects an edited amount until explicit discard", async () => {
  const user = userEvent.setup();
  const close = open();
  const amount = screen.getByRole("textbox", { name: "Claimed amount" });
  await user.clear(amount);
  await user.type(amount, "12.3400");
  await user.click(screen.getAllByRole("button", { name: "Close" })[0]!);
  expect(close).not.toHaveBeenCalled();
  await user.click(screen.getByRole("button", { name: "Keep editing" }));
  expect(screen.getByRole("textbox", { name: "Claimed amount" })).toHaveValue("12.3400");
  await user.click(screen.getAllByRole("button", { name: "Close" })[0]!);
  await user.click(screen.getByRole("button", { name: "Discard and leave" }));
  expect(close).toHaveBeenCalledOnce();
});
it("protects authored correction edits on Back", async () => {
  const user = userEvent.setup();
  const close = open("case.correct");

  await user.clear(
    screen.getByLabelText("Policy number", {
      exact: true,
    }),
  );
  await user.click(screen.getAllByRole("button", { name: "Close" })[0]!);
  expect(close).not.toHaveBeenCalled();
  expect(
    await screen.findByRole("dialog", {
      name: "Discard these draft changes?",
    }),
  ).toBeVisible();
});
it("leaves a correction whose mode was changed and reverted without value edits", async () => {
  const user = userEvent.setup();
  const close = open("case.correct");
  const mode = document.querySelector<HTMLSelectElement>(
    '[role="radiogroup"][id="field-group:decision"]',
  )!;
  await chooseOption(user, mode, "CLEAR");
  await chooseOption(user, mode, "");
  await user.click(screen.getAllByRole("button", { name: "Close" })[0]!);
  expect(close).toHaveBeenCalledOnce();
});
it("protects exact authored edits after retaining the review", async () => {
  const user = userEvent.setup();
  vi.stubGlobal(
    "fetch",
    vi.fn().mockImplementationOnce(() => Promise.resolve(previewReply())),
  );
  const close = open();

  await user.click(
    screen.getByRole("button", {
      name: "Review changes",
    }),
  );
  await user.click(
    await screen.findByRole("button", {
      name: "Return to editing",
    }),
  );

  const amount = screen.getByLabelText("Claimed amount", {
    exact: true,
  });
  await user.clear(amount);
  await user.type(amount, "12.3400");
  await user.click(screen.getAllByRole("button", { name: "Close" })[0]!);
  expect(close).not.toHaveBeenCalled();
  expect(
    await screen.findByRole("dialog", {
      name: "Discard these draft changes?",
    }),
  ).toBeVisible();
  expect(vi.mocked(globalThis.fetch)).toHaveBeenCalledOnce();
});
