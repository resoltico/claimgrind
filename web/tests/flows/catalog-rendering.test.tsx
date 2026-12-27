import { expectReviewedRequest } from "../support/approved-request";
import { withReviewContext } from "../support/review-context.fixtures";
import { allActions } from "../../src/operation/affordances";
import { prefixedInputs } from "../support/submission-inputs";
import { operationAffordance, requireOperationAffordance } from "../support/affordances.fixtures";
import {
  caseDocumentInput,
  caseIdentityScreen,
  correctionChoices,
} from "../support/case-document.fixtures";
import {
  taskDefinitions,
  type HumanDocument,
  type InputAtom,
  type HumanReview,
  type ReviewPresentation,
  type RequestByEndpoint,
} from "@contracts/client";
import { taskForCommand } from "../../src/protocol/taskCatalog";
import { reviewConfirm, waitForReviewConfirm } from "../support/review-controls";
import { createPresenter } from "../../src/presentation/presenter";
import { defaults, preferenceKey, savePreferences } from "../../src/presentation/preferences";
import userEvent from "@testing-library/user-event";
import { afterEach, expect, it, vi } from "vitest";
import { getButton, render, screen } from "../support/presentation-test-support";
import { OperationEditor } from "../../src/features/operation/OperationEditor";
import { productMetadata } from "../../src/protocol/productMetadata";
import type { CurrentCase } from "../../src/api/service";
import type { ActKind } from "../../src/operation/metadata";
import {
  caseReference as fixtureReference,
  caseFields,
} from "../support/service-foundation.fixtures";
import { fillRegistrationInputs } from "../support/registration-inputs.fixtures";
import { runtime, input, response, type Dispatch } from "../support/catalog-transport.fixtures";
afterEach(() => vi.unstubAllGlobals());
const observation = {
  observedAt: runtime.observedAt,
  businessDate: runtime.businessDate,
  timeZone: runtime.timeZone,
};
type CaseInput = Extract<
  RequestByEndpoint["operation.execute"],
  { binding: { kind: "CASE" | "PAYMENT" } }
>;
const acts = taskDefinitions.flatMap((task) =>
  task.kind === "OPERATION" && task.subject === "CASE"
    ? [
        {
          kind: task.id,
        },
      ]
    : [],
);
const currentFor = (kind: ActKind): CurrentCase => {
  const seedsByAct: Partial<Record<ActKind, Record<string, InputAtom>>> = {
    "case.correct": {
      ...prefixedInputs("field:", caseFields.registration),
      "field:paymentDecisionDate": "2026-09-03",
      "field:payableAmount": "5",
      "field:payableCurrency": "EUR",
    },
    "case.amendRegistration": prefixedInputs("field:", caseFields.registration),
    "case.recordPayment": { "field:paidCurrency": "EUR" },
  };
  const target = { kind: "ID" as const, caseId: "20000000-0000-4000-8000-000000000001" };
  let binding: CaseInput["binding"];
  if (kind === "case.removePayment" || kind === "case.correctPayment") {
    binding = { kind: "PAYMENT", target, paymentId: "10000000-0000-7000-8000-000000000003" };
  } else if (kind === "case.recordPayment") {
    binding = { kind: "PAYMENT", target };
  } else {
    binding = {
      kind: "CASE",
      target,
      expectedRevision: 1,
      ...(kind === "case.erase" ? { erasureReviewToken: "synthetic-review-1" } : {}),
    };
  }
  const action = operationAffordance(
    kind,
    binding,
    seedsByAct[kind] ?? {},
    undefined,
    kind === "case.correct"
      ? {
          "group:decision": correctionChoices.decision,
        }
      : {},
  );
  const suppliedScreen =
    kind === "case.removePayment"
      ? {
          regions: [
            ...caseIdentityScreen.regions,
            {
              role: "PAYMENTS" as const,
              content: {
                kind: "TABLE" as const,
                columns: [
                  {
                    key: "paidAmount",
                    labelId: "field.paidAmount.label",
                    prominence: "PRIMARY" as const,
                    joins: null,
                    isMoney: true,
                  },
                ],
                rows: [
                  {
                    key: "10000000-0000-7000-8000-000000000003",
                    actions: [action],
                    values: [
                      {
                        kind: "MONEY" as const,
                        amount: "5",
                        currency: "EUR",
                        displayScale: 2,
                      },
                    ],
                  },
                ],
              },
            },
          ],
        }
      : caseIdentityScreen;
  return caseDocumentInput(
    { actions: kind === "case.removePayment" ? [] : [action] },
    suppliedScreen,
  );
};
const authorCase = (kind: ActKind) => {
  switch (kind) {
    case "case.open":
      fillRegistrationInputs();
      break;
    case "case.amendRegistration":
      input("policyNumber", "Synthetic replacement");
      break;
    case "case.correct":
      input("policyNumber", "Synthetic correction");
      break;
    case "case.decide":
      for (const [name, value] of Object.entries({
        paymentDecisionDate: "2026-09-03",
        payableAmount: "5.000",
        payableCurrency: "EUR",
      })) {
        input(name, value);
      }
      break;
    case "case.recordPayment":
      input("paymentDate", "2026-09-04");
      input("paidAmount", "5");
      break;
    case "case.removePayment":
      break;
    case "case.void":
    case "case.reinstate":
      input("input:reason", "Synthetic reason العربية");
      break;
    default:
      break;
  }
};
const caseReceipt = (request: CaseInput): HumanDocument => {
  const caseId =
    request.task === "case.open" ? request.operationId : "20000000-0000-4000-8000-000000000001";
  return {
    screen: {
      regions: [],
    },
    subject: { kind: "RECEIPT", operationId: "10000000-0000-7000-8000-000000000001" },
    actions: [],
    links: [
      {
        rel: "OPEN_CASE",
        labelId: "field.caseReference.label",
        link: { endpoint: "case.get", input: { target: { kind: "ID", caseId } } },
      },
      {
        rel: "FOLLOW_UP",
        labelId: "field.caseReference.label",
        link: { endpoint: "case.get", input: { target: { kind: "ID", caseId } } },
      },
    ],
    history: null,
    nextCursor: null,
    basis: {
      kind: "SNAPSHOT",
      observation,
    },
    disclosure: "WITHHELD",
  };
};
const presentationChanges = (request: CaseInput): ReviewPresentation["changes"] => {
  if (request.task === "case.decide") {
    return [
      {
        key: "payable",
        labelId: "field.payableAmount.label",
        before: {
          kind: "ABSENT",
          reasonId: "label.notRecorded",
        },
        after: {
          kind: "MONEY",
          amount: "5",
          currency: "EUR",
          displayScale: 3,
        },
      },
    ];
  }
  if (request.task === "case.correct") {
    return [
      {
        key: "policyNumber",
        labelId: "field.policyNumber.label",
        before: {
          kind: "PARTY",
          value: caseFields.registration.policyNumber!,
        },
        after: {
          kind: "PARTY",
          value: "Synthetic correction",
        },
      },
    ];
  }
  return [];
};
const suppliedPresentation = (request: CaseInput): ReviewPresentation => ({
  changes: presentationChanges(request).map((change) =>
    request.task === "case.open" ? Object.assign(change, { mode: "AFTER" as const }) : change,
  ),
});
const caseReview = (request: CaseInput) => {
  const task = taskForCommand(request);
  const review: HumanReview = {
    document: {
      screen: {
        regions: [],
      },
      subject: {
        kind: "REVIEW",
        confirmation:
          request.task === "case.erase"
            ? { kind: "CASE_REFERENCE", reference: fixtureReference }
            : { kind: "ACKNOWLEDGEMENT" },
        consequence: task.consequence,
      },
      actions: [
        operationAffordance(
          task.id,
          request.task === "case.open"
            ? { kind: "CASE", expectedRevision: 0 }
            : {
                ...request.binding,
                target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
              },
          {},
          [],
        ),
      ],
      links: [],
      history: null,
      nextCursor: null,
      basis: {
        kind: "SNAPSHOT",
        observation,
      },
      disclosure: "CURRENT",
    },
    presentation: suppliedPresentation(request),
  };
  return {
    representation: "HUMAN" as const,
    operationId: request.operationId,
    outcome: {
      kind: "REVIEWED" as const,
      review: withReviewContext(review),
    },
  };
};
const caseTransport = (calls: Dispatch<CaseInput>[]) =>
  vi.fn<typeof globalThis.fetch>().mockImplementation((path, init) => {
    if (typeof path !== "string" || typeof init?.body !== "string") {
      throw new Error("Expected a typed case dispatch.");
    }
    const operationExecuteRequest = JSON.parse(init.body) as CaseInput;
    if (
      operationExecuteRequest.binding.kind !== "CASE" &&
      operationExecuteRequest.binding.kind !== "PAYMENT"
    ) {
      throw new Error("Production editor did not produce a complete case request.");
    }
    calls.push({
      path,
      bytes: init.body,
      input: operationExecuteRequest,
    });
    if (path === "/api/operation.preview") {
      return Promise.resolve(response("operation.preview", caseReview(operationExecuteRequest)));
    }
    if (path !== "/api/operation.execute") {
      throw new Error("Unexpected case endpoint.");
    }
    return Promise.resolve(
      response("operation.execute", {
        representation: "HUMAN",
        operationId: operationExecuteRequest.operationId,
        outcome: {
          kind: "ACCEPTED",
          document: caseReceipt(operationExecuteRequest),
        },
      }),
    );
  });
const assertAuthoredCase = (request: CaseInput) => {
  switch (request.task) {
    case "case.open":
      expect(request.binding).toEqual({ kind: "CASE", expectedRevision: 0 });
      expect(request.inputs).not.toHaveProperty("field:caseReference");
      expect(request.inputs["field:policyNumber"]).toBe(caseFields.registration.policyNumber!);
      break;
    case "case.amendRegistration":
      expect(request.inputs["field:policyNumber"]).toBe("Synthetic replacement");
      break;
    case "case.decide":
      expect(request.inputs["field:payableAmount"]).toBe("5.000");
      break;
    case "case.recordPayment":
      expect(request.inputs["field:paymentDate"]).toBe("2026-09-04");
      break;
    case "case.removePayment":
      expect(request.binding.paymentId).toBe("10000000-0000-7000-8000-000000000003");
      break;
    case "case.correct":
      expect(request.inputs).toMatchObject({
        "field:policyNumber": "Synthetic correction",
      });
      break;
    case "case.void":
    case "case.reinstate":
      expect(request.inputs["input:reason"]).toBe("Synthetic reason العربية");
      break;
    default:
      break;
  }
};
const assertInputMetadata = () => {
  expect(
    productMetadata.catalog.inputFields.some(({ name }) => name === "target" || name === "act"),
  ).toBe(false);
};
// Representative acquisition shapes; Domain task scenarios own the business outcomes.
const examples = acts.filter(({ kind }) =>
  ["case.open", "case.correct", "case.decide", "case.removePayment", "case.erase"].some(
    (id) => id === kind,
  ),
);
it("uses the same Latvian term when opening and changing a payment decision", async () => {
  savePreferences({ ...defaults, language: "lv", displayLocale: "lv-LV" });
  try {
    for (const [task, caption] of [
      ["case.decide", "Reģistrēt izmaksas lēmumu"],
      ["case.reviseDecision", "Mainīt izmaksas lēmumu"],
    ] as const) {
      const view = render(
        <OperationEditor
          definition={productMetadata}
          current={currentFor(task)}
          observedCase={currentFor(task)}
          initialAct={task}
          onClose={vi.fn()}
          onCommitted={vi.fn()}
          onMutationLockChange={vi.fn()}
        />,
      );
      expect(await screen.findByRole("heading", { name: caption })).toBeVisible();
      view.unmount();
    }
  } finally {
    localStorage.removeItem(preferenceKey);
  }
});
it.each(examples)(
  "acquires $kind from supplied controls through preview and execution",
  async (act) => {
    assertInputMetadata();
    const calls: Dispatch<CaseInput>[] = [];
    vi.stubGlobal("fetch", caseTransport(calls));
    render(
      <OperationEditor
        definition={productMetadata}
        current={act.kind === "case.open" ? null : currentFor(act.kind)}
        observedCase={act.kind === "case.open" ? null : currentFor(act.kind)}
        initialAct={act.kind}
        {...(act.kind === "case.removePayment"
          ? {
              affordance: requireOperationAffordance(
                allActions(currentFor(act.kind)).find(
                  (action) => action.task === "case.removePayment",
                ),
              ),
              binding: {
                kind: "PAYMENT" as const,
                target: {
                  kind: "ID" as const,
                  caseId: "20000000-0000-4000-8000-000000000001",
                },

                paymentId: "10000000-0000-7000-8000-000000000003",
              },
            }
          : {})}
        onClose={vi.fn()}
        onCommitted={vi.fn()}
        onMutationLockChange={vi.fn()}
      />,
    );
    expect(
      screen.getByRole("heading", {
        name: createPresenter(defaults).actLabel(act.kind),
      }),
    ).toBeVisible();
    authorCase(act.kind);
    const user = userEvent.setup();
    await user.click(getButton("Review changes"));
    const dialog = await screen.findByRole("dialog");
    if (act.kind === "case.decide") {
      expect(dialog).toHaveTextContent("5.000");
      expect([...dialog.querySelectorAll("bdi")].map((node) => node.textContent)).toContain(
        "5.000 EUR",
      );
    }
    if (act.kind === "case.correct") {
      expect(dialog).toHaveTextContent("Synthetic correction");
    }
    await waitForReviewConfirm();
    if (act.kind === "case.erase") {
      await user.type(
        screen.getByRole("textbox", {
          name: "Case reference (exact)",
        }),
        fixtureReference,
      );
    }
    await user.click(reviewConfirm());
    await screen.findByRole("heading", {
      name: "Recorded change",
    });
    expect(calls.map((call) => call.path)).toEqual([
      "/api/operation.preview",
      "/api/operation.execute",
    ]);
    expectReviewedRequest(calls[1]!.bytes, calls[0]!.bytes);
    expect(calls[1]!.input.task).toBe(act.kind);
    const { binding } = calls[1]!.input;
    if (binding.kind === "PAYMENT") {
      expect(binding).not.toHaveProperty("expectedRevision");
    } else {
      expect(binding.expectedRevision).toBe(act.kind === "case.open" ? 0 : 1);
    }
    assertAuthoredCase(calls[1]!.input);
  },
);
