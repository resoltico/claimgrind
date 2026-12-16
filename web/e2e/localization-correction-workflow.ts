import { expectCaseRevision } from "./work-workflow";
import { prefixedInputs } from "../tests/support/submission-inputs";
import {
  type ResponseFor,
  endpoints,
  type OperationReceipt,
  type CaseFields,
  type RequestByEndpoint,
} from "@contracts/client";
import { operationId as mintOperationId } from "../src/operation/operationId";
import { showExactLookup, chooseChoice } from "./workspace-navigation";
import { fillControl } from "./typed-entry";

type CaseSubmission = Extract<
  RequestByEndpoint["operation.execute"],
  { binding: { kind: "CASE" | "PAYMENT" } }
>;
import { expect, type Page } from "@playwright/test";
import { startAct } from "./case-workflow";
import { browserRequest, sessionToken, installationId } from "./session-helpers";
import { selectFormat, selectLanguage } from "./localization-support";
export type Modes = Readonly<{
  registration: "KEEP" | "UPDATE";
  decision: "KEEP" | "UPDATE" | "CLEAR";
  payable?: string;
}>;
type CaseDataReceipt = OperationReceipt & {
  subject: Extract<
    OperationReceipt["subject"],
    {
      kind: "CASE";
    }
  >;
};
type SeedStep = Readonly<{
  operationId?: string;
  task: CaseSubmission["task"];
  inputs: CaseSubmission["inputs"];
  fields: CaseFields;
}>;
const setupRegistration = {
  incidentDate: "2026-09-01",
  receivedDate: "2026-09-02",
  incidentCountry: "LV",
  policyNumber: "Synthetic claimant",
  insurerClaimReference: "Synthetic insurer",
  claimedAmount: "1200.50",
  claimedCurrency: "EUR",
};
const setupDecision = {
  paymentDecisionDate: "2026-09-03",
  payableAmount: "300.25",
  payableCurrency: "EUR",
};
const paidCaseSteps = (status: "OPENED" | "CLOSED"): SeedStep[] => {
  const opened: SeedStep["fields"] = {
    handling: { kind: "OPEN" },
    registration: {
      ...setupRegistration,
      claimedAmount: "1200.5",
    },
    finance: {
      decision: null,
      totals: [],
      paymentCount: 0,
    },
  };
  const decided: SeedStep["fields"] = {
    ...opened,
    finance: {
      ...opened.finance,
      decision: setupDecision,
    },
  };
  const paymentId = mintOperationId();
  const paid: SeedStep["fields"] = {
    ...decided,
    finance: {
      ...decided.finance,
      totals: [{ currency: "EUR", paid: "300.25", returned: "0" }],
      paymentCount: 1,
    },
  };
  const steps: SeedStep[] = [
    {
      task: "case.open",
      inputs: { ...prefixedInputs("field:", setupRegistration) },
      fields: opened,
    },
    {
      task: "case.decide",
      inputs: { ...prefixedInputs("field:", setupDecision) },
      fields: decided,
    },
    {
      operationId: paymentId,
      task: "case.recordPayment",
      inputs: {
        "field:paymentDate": "2026-09-05",
        "field:paidAmount": "300.25",
        "field:paidCurrency": "EUR",
      },
      fields: paid,
    },
  ];
  if (status === "CLOSED") {
    steps.push({
      task: "case.close",
      inputs: { "field:outcome": "OTHER" },
      fields: {
        ...paid,
        handling: { kind: "CLOSED", outcome: "OTHER" },
      },
    });
  }
  return steps;
};
const acceptSetup = async (
  page: Page,
  token: string,
  request: CaseSubmission,
  fields: SeedStep["fields"],
  previousRevision: number,
): Promise<CaseDataReceipt> => {
  const endpoint = endpoints.find((item) => item.id === "operation.execute");
  if (endpoint === undefined) {
    throw new Error("E2E_CORRECTION_SETUP_ENDPOINT_MISSING");
  }
  const reply = await browserRequest(page, endpoint.path, {
    method: endpoint.method,
    headers: {
      "Content-Type": "application/json",
      "X-ClaimGrind-Antiforgery": token,
      "ClaimGrind-Installation": await installationId(page, token),
    },
    body: JSON.stringify(request),
  });
  expect(reply.status).toBe(200);
  expect(reply.cacheControl).toContain("no-store");
  const operationExecuteReply = reply.payload as ResponseFor<"operation.execute", "DATA">;
  if (operationExecuteReply.representation !== "DATA") {
    throw new Error("E2E_CORRECTION_SETUP_RESPONSE_INVALID");
  }
  const { outcome } = operationExecuteReply;
  if (outcome.kind !== "ACCEPTED") {
    throw new Error(`E2E_CORRECTION_SETUP_${outcome.kind}`);
  }
  if (outcome.data.subject.kind !== "CASE") {
    throw new Error("Expected case receipt.");
  }
  const receipt: CaseDataReceipt = {
    ...outcome.data,
    subject: outcome.data.subject,
  };
  const revision = previousRevision + 1;
  expect(receipt.operationId).toBe(request.operationId);
  const reference = (() => {
    if (request.task === "case.open") {
      return receipt.subject.caseReference;
    }
    return "target" in request.binding && request.binding.target.kind === "REFERENCE"
      ? request.binding.target.caseReference
      : null;
  })();
  expect(reference).not.toBeNull();
  expect(receipt.subject.caseReference).toBe(reference);
  expect(receipt.subject.act).toBe(request.task);
  expect(receipt.subject.revision).toBe(revision);
  const recordedFields = (() => {
    switch (request.task) {
      case "case.open":
        return [
          "incidentDate",
          "receivedDate",
          "incidentCountry",
          "incidentDescription",
          "policyNumber",
          "insurerClaimReference",
          "claimedAmount",
          "claimedCurrency",
        ];
      case "case.decide":
        return ["paymentDecisionDate", "payableAmount", "payableCurrency"];
      case "case.recordPayment":
        return ["paymentDate", "paidAmount", "paidCurrency"];
      case "case.close":
        return [];
      default:
        throw new Error("Unexpected paid-case setup act");
    }
  })();
  expect(receipt.subject.snapshot).toEqual({
    kind: "DISCLOSED",
    disposition: null,
    recordedFields,
    balances:
      request.task === "case.recordPayment"
        ? [{ currency: "EUR", net: { before: null, after: "300.25" } }]
        : [],
    state: {
      kind: "ACTIVE",
      fields,
    },
    payments:
      request.task === "case.recordPayment"
        ? [
            {
              kind: "RECORDED",
              entry: {
                paymentId: request.operationId,
                paymentDate: "2026-09-05",
                direction: "PAID",
                money: { amount: "300.25", currency: "EUR" },
                reference: null,
                payee: null,
              },
            },
          ]
        : [],
  });
  return receipt;
};
export const paidCase = async (page: Page, status: "OPENED" | "CLOSED") => {
  const token = await sessionToken(page);
  let recordedBy: string | undefined;
  let revision = 0;
  let reference: string | undefined;
  for (const step of paidCaseSteps(status)) {
    let binding: CaseSubmission["binding"];
    if (step.task === "case.open") {
      binding = { kind: "CASE", expectedRevision: 0 };
    } else if (step.task === "case.recordPayment") {
      binding = { kind: "PAYMENT", target: { kind: "REFERENCE", caseReference: reference! } };
    } else {
      binding = {
        kind: "CASE",
        target: { kind: "REFERENCE", caseReference: reference! },
        expectedRevision: revision,
      };
    }
    const receipt = await acceptSetup(
      page,
      token,
      {
        operationId: step.operationId ?? mintOperationId(),
        task: step.task,
        binding,
        inputs: step.inputs,
      } as CaseSubmission,
      step.fields,
      revision,
    );
    const { recordedBy: acceptedActor } = receipt;
    if (acceptedActor.kind !== "ACTOR") {
      throw new Error("Expected an account recorder for a case operation.");
    }
    const acceptedRevision = receipt.subject.revision;
    if (recordedBy !== undefined) {
      expect(acceptedActor.actor.actorId).toBe(recordedBy);
    }
    recordedBy = acceptedActor.actor.actorId;
    reference = receipt.subject.caseReference;
    revision = acceptedRevision;
  }
  const lookup = await showExactLookup(page);
  await lookup.fill(reference!);
  await lookup.press("Enter");
  await expect(page.locator("#case-detail-title")).toBeVisible();
  await expectCaseRevision(page, revision);
  return reference!;
};
export const chooseGroups = async (page: Page, modes: Modes, language: "en" | "lv" | "ar") => {
  await selectLanguage(page, language);
  await selectFormat(page, "en-GB");
  await startAct(page, "case.correct", language);
  if (modes.decision === "CLEAR") {
    await chooseChoice(page, "group:decision", "CLEAR");
  }
  const replacements = {
    registration: {
      policyNumber: "A\u0308 العربية\u200D <tag>",
      claimedAmount: "1.00",
    },
    decision: {
      paymentDecisionDate: "2026-09-04",
      payableAmount: modes.payable ?? "400.25",
    },
  };
  for (const group of ["registration", "decision"] as const) {
    if (modes[group] === "UPDATE") {
      for (const [name, value] of Object.entries(replacements[group])) {
        await fillControl(page.locator(`[data-field-name="${name}"]:not(.field-row)`), value);
      }
    }
  }
};
export const currentCase = async (page: Page, caseReference: string) => {
  const result = await browserRequest(page, "/api/case.get", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      "X-ClaimGrind-Antiforgery": await sessionToken(page),
    },
    body: JSON.stringify({
      target: {
        kind: "REFERENCE",
        caseReference,
      },
    }),
  });
  const caseGetReply = result.payload as ResponseFor<"case.get", "DATA">;
  if (caseGetReply.representation !== "DATA") {
    throw new Error("E2E_CORRECTION_CASE_READBACK_INVALID");
  }
  const payload = caseGetReply;
  if (payload.outcome.kind !== "SUCCEEDED" || payload.outcome.data.state.kind === "ERASED") {
    throw new Error("E2E_CORRECTION_CASE_MISSING");
  }
  return {
    caseId: payload.outcome.data.caseId,
    revision: payload.outcome.data.revision,
    fields: payload.outcome.data.state.fields,
  };
};
export const history = async (page: Page, caseReference: string) => {
  const result = await browserRequest(page, "/api/case.timeline", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      "X-ClaimGrind-Antiforgery": await sessionToken(page),
    },
    body: JSON.stringify({
      target: {
        kind: "REFERENCE",
        caseReference,
      },
      limit: 50,
      filter: "FACTS",
    }),
  });
  const caseTimelineReply = result.payload as ResponseFor<"case.timeline", "DATA">;
  if (caseTimelineReply.representation !== "DATA") {
    throw new Error("E2E_CORRECTION_HISTORY_READBACK_INVALID");
  }
  const payload = caseTimelineReply;
  if (payload.outcome.kind !== "SUCCEEDED") {
    throw new Error("E2E_CORRECTION_HISTORY_MISSING");
  }
  return payload.outcome.data.items;
};
export const expectResultFields = (
  before: Awaited<ReturnType<typeof currentCase>>,
  after: Awaited<ReturnType<typeof currentCase>>,
  modes: Modes,
) => {
  const decisions = {
    KEEP: before.fields.finance.decision,
    UPDATE: {
      paymentDecisionDate: "2026-09-04",
      payableAmount: modes.payable ?? "400.25",
      payableCurrency: "EUR",
    },
    CLEAR: null,
  };
  expect(after).toEqual({
    caseId: before.caseId,
    revision: before.revision + 1,
    fields: {
      ...before.fields,
      registration:
        modes.registration === "UPDATE"
          ? {
              ...before.fields.registration,
              policyNumber: "A\u0308 العربية\u200D <tag>",
              claimedAmount: "1",
            }
          : before.fields.registration,
      finance: {
        ...before.fields.finance,
        decision: decisions[modes.decision],
      },
    },
  });
};
