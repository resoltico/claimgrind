import {
  caseSubject,
  caseDocumentInput,
  registrationInputs,
  decisionInputs,
  correctionChoices,
} from "../support/case-document.fixtures";
import { prefixedInputs } from "../support/submission-inputs";
import { operationAffordance } from "../support/affordances.fixtures";

import { Dashboard } from "../../src/shell/Dashboard";
import { actPath } from "../../src/routing/routes";
import { navigate } from "../../src/routing/navigation";
import { stubDashboardContext } from "../support/dashboard-context.fixtures";
import { mockEndpoint } from "../support/endpoint-mocks";
import { chooseOption } from "../support/choice-entry";
import { afterEach, expect, it, vi } from "vitest";
import userEvent from "@testing-library/user-event";
import { render, screen, waitFor } from "../support/presentation-test-support";
import { OperationEditor } from "../../src/features/operation/OperationEditor";
import { SettingsPanel } from "../../src/features/settings/SettingsPanel";
import { preferenceKey } from "../../src/presentation/preferences";
import { productMetadata } from "../../src/protocol/productMetadata";
import { fields } from "../support/service-ui.fixtures";

const current = caseDocumentInput({
  subject: { ...caseSubject, caseId: "20000000-0000-4000-8000-000000000001", revision: 4 },
  actions: [
    operationAffordance(
      "case.amendRegistration",
      {
        kind: "CASE",
        target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
        expectedRevision: 4,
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
        expectedRevision: 4,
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
        expectedRevision: 4,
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
import { service } from "../../src/api/service";
import { changeField } from "../support/field-entry";

afterEach(() => vi.restoreAllMocks());
const preview = () =>
  vi.spyOn(service, "preview").mockResolvedValue({
    kind: "deliveryFailure",
    notice: { kind: "local", reason: "unreachable" },
  });
const editor = () =>
  render(
    <>
      <SettingsPanel />
      <OperationEditor
        definition={productMetadata}
        current={current}
        observedCase={current}
        initialAct="case.amendRegistration"
        onClose={vi.fn()}
        onCommitted={vi.fn()}
        onMutationLockChange={vi.fn()}
      />
    </>,
  );
const name = () => {
  changeField("Policy number", "Only selected claimant");
};
const prepared = async (spy: ReturnType<typeof preview>) => {
  await userEvent.setup().click(screen.getByRole("button", { name: "Review changes" }));
  await waitFor(() => {
    expect(spy).toHaveBeenCalledTimes(1);
  });
  return spy.mock.calls[0]![0];
};

it("sends only a selected registration fact and does not serialize retained context", async () => {
  const spy = preview();
  editor();
  name();
  const frame = await prepared(spy);
  expect(frame.input).toMatchObject({ binding: { kind: "CASE", expectedRevision: 4 } });
  expect({ task: frame.input.task, inputs: frame.input.inputs }).toEqual({
    task: "case.amendRegistration",
    inputs: { "field:policyNumber": "Only selected claimant" },
  });
});

it("ships both money fields when one differs and omits the pair when only its spelling changes", async () => {
  const spy = preview();
  editor();
  const amount = screen.getByRole("textbox", { name: "Claimed amount" });
  expect(amount).toHaveValue("12.34");
  changeField("Claimed amount", "50.25");
  const frame = await prepared(spy);
  expect(frame.input.inputs).toEqual({
    "field:claimedAmount": "50.25",
    "field:claimedCurrency": "EUR",
  });
  spy.mockClear();
  changeField("Claimed amount", "12.340");
  const unchanged = await prepared(spy);
  expect(unchanged.input.inputs).toEqual({});
});

it.each([
  ["en-GB", "lv-LV", "1,234", "1234"],
  ["lv-LV", "en-GB", "1,23", "1.23"],
] as const)(
  "retains %s entry meaning through a real editor preference switch to %s",
  async (entered, display, raw, expected) => {
    localStorage.setItem(
      preferenceKey,
      JSON.stringify({
        version: 1,
        language: "en",
        displayLocale: entered,
        mode: "system",
        accent: "green" as const,
      }),
    );
    const spy = preview();
    stubDashboardContext();
    const read = mockEndpoint("case.get").mockResolvedValue({
      kind: "outcome",
      status: 200,
      value: {
        representation: "HUMAN",
        outcome: { kind: "SUCCEEDED", document: current },
      },
    });
    const execute = vi.spyOn(service, "execute");
    const path = actPath({ kind: "ID", caseId: current.subject.caseId }, "case.amendRegistration");
    navigate(path);
    render(<Dashboard />);
    await screen.findByRole("textbox", { name: "Claimed amount" });
    changeField("Claimed amount", raw);
    const switchFormat = async (locale: string) => {
      const user = userEvent.setup();
      await user.click(screen.getByRole("button", { name: "Settings" }));
      await screen.findByRole("heading", { name: "Settings", level: 1 });
      expect(screen.queryByRole("dialog")).toBeNull();
      expect(window.location.pathname).toBe("/settings");
      await chooseOption(
        user,
        screen.getByRole("combobox", { name: "Date and number format" }),
        locale,
      );
      await user.click(screen.getByRole("button", { name: "Close" }));
      await screen.findByRole("dialog");
      expect(window.location.pathname).toBe(path);
    };
    await switchFormat(display);
    expect(screen.getByRole("textbox", { name: "Claimed amount" })).toHaveValue(raw);
    const frame = await prepared(spy);
    expect({ task: frame.input.task, inputs: frame.input.inputs }).toEqual({
      task: "case.amendRegistration",
      inputs: { "field:claimedAmount": expected, "field:claimedCurrency": "EUR" },
    });
    const { operationId: reviewedId, ...reviewedInput } = frame.input;
    await switchFormat(entered);
    await userEvent.setup().click(screen.getByRole("button", { name: "Review changes" }));
    await waitFor(() => {
      expect(spy).toHaveBeenCalledTimes(2);
    });
    const { operationId: nextId, ...nextInput } = spy.mock.calls[1]![0].input;
    expect(nextInput).toEqual(reviewedInput);
    expect(nextId).not.toBe(reviewedId);
    expect(read).toHaveBeenCalledOnce();
    expect(execute).not.toHaveBeenCalled();
  },
);
