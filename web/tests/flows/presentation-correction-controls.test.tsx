import {
  caseSubject,
  caseDocumentInput,
  registrationInputs,
  decisionInputs,
  correctionChoices,
} from "../support/case-document.fixtures";
import { prefixedInputs } from "../support/submission-inputs";
import { operationAffordance } from "../support/affordances.fixtures";

import { chooseOption, selectedOption } from "../support/choice-entry";

import userEvent from "@testing-library/user-event";
import { expect, it, vi } from "vitest";
import { render, screen, waitFor } from "../support/presentation-test-support";
import { editor, draftAt, setEditorLanguage } from "../support/presentation-state.fixtures";
import type { CurrentCase } from "../../src/api/service";
import { fields } from "../support/service-ui.fixtures";

import { emptyPartyChoices } from "../support/catalog-transport.fixtures";
import { endpointResponse, requestAddress } from "../support/transport-response.fixtures";
import { preferenceKey } from "../../src/presentation/preferences";

const decision = { paymentDecisionDate: "2026-09-03", payableAmount: "1", payableCurrency: "EUR" };
const paidCase: CurrentCase = caseDocumentInput({
  subject: { ...caseSubject, revision: 1 },
  actions: [
    operationAffordance(
      "case.correct",
      {
        kind: "CASE",
        target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
        expectedRevision: 1,
      },
      {
        ...prefixedInputs("field:", fields.registration ?? {}),
        ...prefixedInputs("field:", decision ?? {}),
      },
      [...registrationInputs, ...decisionInputs, "group:decision"],
      {
        "group:decision": correctionChoices.decision,
      },
    ),
  ],
  history: "FULL",
});
const payable: CurrentCase = caseDocumentInput({
  subject: { ...caseSubject, revision: 1 },
  actions: [
    operationAffordance(
      "case.recordPayment",
      {
        kind: "CASE",
        target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
        expectedRevision: 1,
      },
      { "field:paidCurrency": decision?.payableCurrency ?? null },
      undefined,
      {},
    ),
  ],
  history: "FULL",
});
const inputRefusal = (
  input: "field:paidAmount" | "group:payment",
  messageId: "diagnostic.PAYMENT_AMOUNT_POSITIVE" | "diagnostic.PAYMENT_COUNT_LIMIT",
) =>
  endpointResponse("operation.preview", {
    representation: "HUMAN",
    outcome: {
      kind: "REJECTED",
      rejection: {
        kind: "INPUT",
        advice: {
          message: {
            messageId: "diagnostic.INVALID_INPUT",
            arguments: [{ key: "issueCount", value: { kind: "COUNT", value: 1 } }],
          },
          action: "CORRECT_INPUT",
        },
        issues: [{ input, row: null, message: { messageId, arguments: [] } }],
      },
    },
  });

it.each(["en", "lv", "ar"])("submits machine correction modes in %s", async (language) => {
  const user = userEvent.setup();
  localStorage.setItem(
    preferenceKey,
    JSON.stringify({
      version: 1,
      language,
      displayLocale: "en-GB",
      mode: "system" as const,
      accent: "green" as const,
    }),
  );
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof globalThis.fetch>().mockRejectedValue(new Error("Synthetic lost response")),
  );
  render(
    editor({
      initialAct: "case.correct",
      current: paidCase,
    }),
  );
  const decisionControls = document.querySelector<HTMLSelectElement>(
    '[role="radiogroup"][id="field-group:decision"]',
  )!;
  await chooseOption(user, decisionControls, "CLEAR");

  const amount = document.querySelector<HTMLInputElement>(
    'input[data-field-name="claimedAmount"]',
  )!;
  await user.clear(amount);
  await user.type(amount, "1.000");
  for (const next of ["ar", "lv", "en"]) {
    await setEditorLanguage(user, next);
    expect(selectedOption(decisionControls)).toBe("CLEAR");
    expect(amount).toHaveValue("1.000");
    expect(globalThis.fetch).not.toHaveBeenCalled();
  }
  await user.click(document.querySelector<HTMLButtonElement>('button[type="submit"]')!);
  await waitFor(() => {
    expect(globalThis.fetch).toHaveBeenCalledOnce();
  });
  expect({ task: draftAt(0).task, inputs: draftAt(0).inputs }).toMatchObject({
    task: "case.correct",
    inputs: {
      "field:claimedAmount": "1.000",
      "field:claimedCurrency": "EUR",
      "group:decision": "CLEAR",
    },
  });
});

const paymentFetch = (preview: () => Response) =>
  vi.fn<typeof fetch>().mockImplementation((path) => {
    const address = requestAddress(path);
    if (address.endsWith("/api/case.parties")) {
      return Promise.resolve(emptyPartyChoices());
    }
    if (!address.endsWith("/api/operation.preview")) {
      throw new Error("Expected payment lookup or preview.");
    }
    return Promise.resolve(preview());
  });

it("associates a payment amount refusal with its generated field", async () => {
  const user = userEvent.setup();
  vi.stubGlobal(
    "fetch",
    paymentFetch(() => inputRefusal("field:paidAmount", "diagnostic.PAYMENT_AMOUNT_POSITIVE")),
  );
  render(editor({ initialAct: "case.recordPayment", current: payable }));
  const amount = screen.getByRole("textbox", { name: "Paid amount" });
  await user.type(amount, "0");
  await user.click(document.querySelector<HTMLButtonElement>('button[type="submit"]')!);
  await waitFor(() => {
    expect(screen.getAllByRole("alert").some((alert) => alert === document.activeElement)).toBe(
      true,
    );
  });
  const invalidAmount = screen.getByRole("textbox", { name: "Paid amount" });
  expect(invalidAmount).toHaveAttribute("aria-invalid", "true");
  expect(invalidAmount).toHaveAccessibleDescription(/greater than zero/u);
  await setEditorLanguage(user, "lv");
  expect(document.querySelector('input[data-field-name="paidAmount"]')).toHaveAccessibleDescription(
    /lielāka par nulli/u,
  );
});

it("shows the exact-integer payment limit as a group issue without inventing a field target", async () => {
  const user = userEvent.setup();
  const preview = vi.fn(() => inputRefusal("group:payment", "diagnostic.PAYMENT_COUNT_LIMIT"));
  vi.stubGlobal("fetch", paymentFetch(preview));
  // The collection can fill after this readable snapshot and before authoritative preview.
  render(editor({ initialAct: "case.recordPayment", current: payable }));
  await user.type(screen.getByRole("textbox", { name: "Paid amount" }), "1");
  await user.click(document.querySelector<HTMLButtonElement>('button[type="submit"]')!);
  const summary = await screen.findByRole("alert");
  expect(summary).toHaveTextContent("supported exact-integer limit");
  expect(summary).not.toHaveTextContent("50 payment entries");
  expect(summary.querySelectorAll("a")).toHaveLength(0);
  await waitFor(() => {
    expect(summary).toHaveFocus();
  });
  expect(preview).toHaveBeenCalledOnce();
  expect(screen.queryByRole("button", { name: "Record change" })).toBeNull();
});
