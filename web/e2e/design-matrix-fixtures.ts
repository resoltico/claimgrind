import { approveRequest } from "./approvals";
import { taskScalar } from "../src/protocol/taskCatalog";
import { reviewedPeopleBinding } from "./people-revision";
import { selectedActor, applyPeople, syntheticPrincipals } from "./people-setup";
import { prefixedInputs } from "../tests/support/submission-inputs";
import {
  type ResponseFor,
  endpoints,
  type EndpointId,
  type RequestByEndpoint,
  type DataResponseByEndpoint,
  type OperationInputs_work_update,
  type TaskInputId,
} from "@contracts/client";
import { operationId as mintOperationId } from "../src/operation/operationId";
import { randomUUID } from "node:crypto";
import { registration as registrationInput } from "../tests/support/inputs";
import { type Browser, type BrowserContext, type Page, expect } from "@playwright/test";

import { referencePath, actPath } from "../src/routing/routes";

import { browserRequest, openAuthenticated, sessionToken, installationId } from "./session-helpers";
const request = async <K extends EndpointId>(
  page: Page,
  endpoint: K,
  body: RequestByEndpoint[K],
) => {
  const metadata = endpoints.find((entry) => entry.id === endpoint)!;
  const antiforgery = await sessionToken(page);
  const binding = metadata.requiresInstallation
    ? {
        "ClaimGrind-Installation": await installationId(page, antiforgery),
      }
    : {};
  const reply = await browserRequest(page, metadata.path, {
    method: metadata.method,
    headers: {
      "Content-Type": "application/json",
      "X-ClaimGrind-Antiforgery": antiforgery,
      ...binding,
    },
    body: JSON.stringify(body),
  });
  const endpointReply = reply.payload as ResponseFor<typeof endpoint, "DATA">;
  if (
    reply.status !== 200 ||
    !(!("representation" in endpointReply) || endpointReply.representation === "DATA")
  ) {
    throw new Error(`E2E_MATRIX_SEED_${endpoint}_REPLY`);
  }
  return endpointReply;
};
const execute = async (page: Page, body: RequestByEndpoint["operation.execute"]) => {
  await approveRequest(page, body);
  const reply = await request(page, "operation.execute", body);
  if (reply.outcome.kind !== "ACCEPTED") {
    const detail = reply.outcome.kind === "REJECTED" ? ` ${reply.outcome.rejection.code}` : "";
    throw new Error(`E2E matrix seed ${body.task} ${reply.outcome.kind}${detail}`);
  }
  return reply.outcome.data;
};
const issued = (receipt: Awaited<ReturnType<typeof execute>>) => {
  if (receipt.subject.kind !== "CASE") {
    throw new Error("Expected an issued case reference.");
  }
  return receipt.subject.caseReference;
};
type CaseSubmission = Extract<
  RequestByEndpoint["operation.execute"],
  { binding: { kind: "CASE" | "PAYMENT" } }
>;
const caseAct = async (
  page: Page,
  reference: string,
  revision: number,
  authored: Pick<CaseSubmission, "task" | "inputs">,
) => {
  const target = { kind: "REFERENCE" as const, caseReference: reference };
  let family: string | undefined;
  if (authored.task === "case.erase") {
    const observed = await request(page, "case.get", { target });
    if (observed.outcome.kind !== "SUCCEEDED") {
      throw new Error("E2E_MATRIX_ERASURE_REVIEW_UNAVAILABLE");
    }
    family = observed.outcome.data.erasureReviewToken;
  }
  let binding: CaseSubmission["binding"];
  if (authored.task === "case.open") {
    binding = { kind: "CASE", expectedRevision: 0 };
  } else if (authored.task === "case.recordPayment") {
    binding = { kind: "PAYMENT", target };
  } else {
    binding = {
      kind: "CASE",
      target,
      expectedRevision: revision,
      ...(family === undefined ? {} : { erasureReviewToken: family }),
    };
  }
  return execute(page, {
    ...authored,
    operationId: mintOperationId(),
    inputs:
      authored.task === "case.open"
        ? { "field:policyNumber": reference, ...authored.inputs }
        : authored.inputs,
    binding,
  } as CaseSubmission);
};
const workAct = (
  page: Page,
  reference: string,
  revision: number,
  inputs: OperationInputs_work_update,
) =>
  execute(page, {
    operationId: mintOperationId(),
    task: "work.update",
    binding: {
      kind: "WORK",
      target: { kind: "REFERENCE", caseReference: reference },
      expectedRevision: revision,
    },
    inputs,
  });
const planReminder = (
  page: Page,
  reference: string,
  date: string,
  action = "Review synthetic case",
) =>
  execute(page, {
    operationId: mintOperationId(),
    task: "reminder.create",
    binding: {
      kind: "REMINDER",
      target: {
        kind: "REFERENCE",
        caseReference: reference,
      },
    },
    inputs: { "input:reminderAction": action, "input:reminderDueDate": date },
  });
const states = ["undecided", "decided", "paid", "closed", "voided", "erased"] as const;
type CaseState = (typeof states)[number];
export type MatrixRoute = {
  id: string;
  path: string;
  ready: string;
  endpoint?: EndpointId;
  expectedInput?: Readonly<Record<string, unknown>>;
  filtered?: boolean;
  expectedReference?: string;
};
const views = [
  {
    id: "open-undecided",
    path: "/cases?view=UNDECIDED",
    input: {
      view: "UNDECIDED",
    },
  },
  {
    id: "decided-unpaid",
    path: "/cases?view=DECIDED_UNPAID",
    input: {
      view: "DECIDED_UNPAID",
    },
  },
  {
    id: "recent",
    path: "/cases?view=ALL&order=RECENT",
    input: {
      view: "ALL",
      order: "RECENT",
    },
  },
  {
    id: "closed",
    path: "/cases?view=CLOSED",
    input: {
      view: "CLOSED",
    },
  },
  {
    id: "voided",
    path: "/cases?view=VOIDED",
    input: {
      view: "VOIDED",
    },
  },
  {
    id: "all",
    path: "/cases?view=ALL",
    input: {
      view: "ALL",
    },
  },
] as const;
const worklistRoutes = (marker: string, mineReference: string): MatrixRoute[] => [
  {
    id: "cases-mine",
    expectedReference: mineReference,
    path: "/cases?view=MINE",
    ready: "#case-list-title",
    endpoint: "case.list",
    expectedInput: {
      traversal: "KEEP_POSITION",
      limit: 50,
      view: "MINE",
    },
  },
  {
    id: "cases-received",
    path: `/cases?view=ALL&order=RECEIVED&q=${encodeURIComponent(marker)}`,
    ready: "#case-list-title",
    endpoint: "case.list",
    expectedInput: {
      traversal: "KEEP_POSITION",
      limit: 50,
      view: "ALL",
      order: "RECEIVED",
      text: marker,
    },
  },
  {
    id: "cases-summary",
    path: `/cases/report?view=ALL&q=${marker}`,
    ready: ".summary-band",
    endpoint: "case.summary",
    expectedInput: {
      limit: 50,
      view: "ALL",
      text: marker,
    },
  },
  ...views.map((view) => ({
    id: `cases-${view.id}`,
    path: `${view.path}&q=${encodeURIComponent(marker)}`,
    ready: "#case-list-title",
    endpoint: "case.list" as const,
    expectedInput: {
      traversal: "KEEP_POSITION",
      limit: 50,
      ...view.input,
      text: marker,
    },
  })),
  {
    id: "cases-filtered",
    path: `/cases?${new URLSearchParams({
      view: "ALL",
      lifecycle: "ACTIVE",
      status: "OPENED",
      progress: "UNDECIDED",
      order: "RECENT",
      q: marker,
    })}`,
    ready: "#case-list-title",
    endpoint: "case.list",
    expectedInput: {
      traversal: "KEEP_POSITION",
      view: "ALL",
      lifecycle: ["ACTIVE"],
      status: ["OPENED"],
      progress: ["UNDECIDED"],
      order: "RECENT",
      text: marker,
      limit: 50,
    },
    filtered: true,
  },
];
const caseRoutes = (references: Record<CaseState, string>): MatrixRoute[] => [
  ...states.map((state) => ({
    id: `case-${state}`,
    path: referencePath(references[state]),
    ready: "#case-detail-title",
    endpoint: "case.get" as const,
    expectedInput: {
      target: {
        kind: "REFERENCE",
        caseReference: references[state],
      },
    },
  })),
  {
    id: "editor-open",
    path: "/cases/new",
    ready: '[role="dialog"] .ui-dialog-title',
  },
  ...(["case.decide", "case.correct", "case.void"] as const).map((act) => ({
    id: `editor-${act.toLowerCase()}`,
    path: actPath(
      {
        kind: "REFERENCE",
        caseReference: act === "case.correct" ? references.paid : references.undecided,
      },
      act,
    ),
    ready: '[role="dialog"] .ui-dialog-title',
    endpoint: "case.get" as const,
  })),
  {
    id: "editor-work",
    path: referencePath(references.undecided),
    ready: "#case-detail-title",
    endpoint: "case.get",
  },
];
const routes = (data: {
  references: Record<CaseState, string>;
  operationId: string;
  actorId: string;
  marker: string;
}): MatrixRoute[] => [
  ...worklistRoutes(data.marker, data.references.undecided),
  ...caseRoutes(data.references),
  {
    id: "reminders",
    path: "/reminders",
    ready: "#reminder-queue-title",
    endpoint: "reminder.list",
  },
  {
    id: "recovery",
    path: "/recovery",
    ready: "#recovery-title",
  },
  {
    id: "paid-correction-review",
    path: actPath(
      {
        kind: "REFERENCE",
        caseReference: data.references.paid,
      },
      "case.correct",
    ),
    ready: '[role="dialog"] .ui-dialog-title',
    endpoint: "case.get",
  },
  {
    id: "record-payment-review",
    path: actPath(
      {
        kind: "REFERENCE",
        caseReference: data.references.decided,
      },
      "case.recordPayment",
    ),
    ready: '[role="dialog"] .ui-dialog-title',
    endpoint: "case.get",
  },
  {
    id: "history-comparison",
    path: referencePath(data.references.paid),
    ready: "#case-detail-title",
    endpoint: "case.get",
  },
  {
    id: "operation-result",
    path: `/recovery/${encodeURIComponent(data.operationId)}`,
    ready: "#operation-lookup-title",
    endpoint: "operation.get",
  },
  {
    id: "people-history",
    path: "/people-history",
    ready: "#people-history-title",
    endpoint: "people.history",
    expectedInput: {
      limit: 50,
    },
  },
  {
    id: "settings",
    path: "/settings",
    ready: "#settings-page",
  },
  {
    id: "not-found",
    path: "/not-a-claimgrind-page",
    ready: ".missing-page h1",
  },
  {
    id: "people-list",
    path: "/people",
    ready: "#people-title",
    endpoint: "people.list",
  },
  {
    id: "people-detail",
    path: `/people/${encodeURIComponent(data.actorId)}`,
    ready: '[role="dialog"] .ui-dialog-title',
    endpoint: "people.grants",
  },
];
const findOwner = async (
  page: Page,
  target: {
    issuer: string;
    subject: string;
  },
) => {
  let cursor: string | null = null;
  do {
    const listing: DataResponseByEndpoint["people.list"] = await request(page, "people.list", {
      limit: 50,
      ...(cursor === null
        ? {}
        : {
            cursor,
          }),
    });
    if (listing.outcome.kind !== "SUCCEEDED") {
      throw new Error("E2E_MATRIX_PEOPLE_LIST");
    }
    const owner = listing.outcome.data.items.find(
      (actor) =>
        actor.principal.kind === "HUMAN" &&
        actor.principal.issuer === target.issuer &&
        actor.principal.subject === target.subject,
    );
    if (owner !== undefined) {
      return owner;
    }
    cursor = listing.outcome.data.nextCursor;
  } while (cursor !== null);
  throw new Error("E2E_MATRIX_OWNER_NOT_REGISTERED");
};
const hasStewardship = async (page: Page, actorId: string) => {
  const grants = await request(page, "people.grants", {
    actorId,
    limit: 50,
  });
  if (grants.outcome.kind !== "SUCCEEDED" || grants.outcome.data.nextCursor !== null) {
    throw new Error("E2E_MATRIX_OWNER_GRANTS_NOT_COMPLETE");
  }
  return grants.outcome.data.items.some(
    (grant) => grant.role === "DATA_STEWARD" && grant.scope.kind === "INSTALLATION",
  );
};
const ownerStewardship = async (page: Page) => {
  const inventory = await syntheticPrincipals();
  const target = {
    kind: "HUMAN",
    issuer: inventory.issuer,
    subject: inventory.ownerSubject,
  } as const;
  const owner = await findOwner(page, target);
  const existing = await hasStewardship(page, owner.actor.actorId);
  const set = async (active: boolean) =>
    applyPeople(page, {
      operationId: mintOperationId(),
      task: active ? "people.grant" : "people.revoke",
      binding: await reviewedPeopleBinding(page, await selectedActor(page, target)),
      inputs: { "input:role": "DATA_STEWARD", "input:scope": { kind: "INSTALLATION" } },
    });
  return {
    inventory,
    enable: async () => {
      if (!existing) {
        await set(true);
      }
    },
    restore: async () => {
      if (!existing && (await hasStewardship(page, owner.actor.actorId))) {
        await set(false);
      }
    },
  };
};
const advanceCase = async (page: Page, reference: string, state: CaseState, date: string) => {
  if (state === "decided" || state === "paid") {
    await caseAct(page, reference, 1, {
      task: "case.decide",
      inputs: {
        "field:paymentDecisionDate": date,
        "field:payableAmount": "300.25",
        "field:payableCurrency": "EUR",
      },
    });
  }
  if (state === "paid") {
    return (
      await caseAct(page, reference, 2, {
        task: "case.recordPayment",
        inputs: {
          "field:paymentDate": date,
          "field:paidAmount": "300.25",
          "field:paidCurrency": "EUR",
        },
      })
    ).operationId;
  }
  if (state === "closed") {
    await caseAct(page, reference, 1, { task: "case.close", inputs: { "field:outcome": "OTHER" } });
  }
  if (state === "voided") {
    await caseAct(page, reference, 1, {
      task: "case.void",
      inputs: { "input:reason": "Synthetic matrix entry error" },
    });
  }
  if (state === "erased") {
    await caseAct(page, reference, 1, { task: "case.erase", inputs: {} });
  }
  return null;
};
const assertCase = async (page: Page, reference: string, state: CaseState) => {
  const read = await request(page, "case.get", {
    target: {
      kind: "REFERENCE",
      caseReference: reference,
    },
  });
  if (read.outcome.kind !== "SUCCEEDED") {
    throw new Error(`E2E_MATRIX_CASE_${state}_UNAVAILABLE`);
  }
  const { data: value } = read.outcome;
  let lifecycle = "ACTIVE";
  if (state === "voided") {
    lifecycle = "VOIDED";
  }
  if (state === "erased") {
    lifecycle = "ERASED";
  }
  expect(value.state.kind).toBe(lifecycle);
  if (value.state.kind !== "ERASED") {
    expect(value.state.fields.handling.kind).toBe(state === "closed" ? "CLOSED" : "OPEN");
    expect(value.state.fields.finance.decision !== null).toBe(
      state === "decided" || state === "paid",
    );
    expect(value.state.fields.finance.paymentCount > 0).toBe(state === "paid");
    if (state === "paid") {
      expect(value.advice.acts).toContain("case.correct");
    }
  }
};
const seedCases = async (page: Page, marker: string, date: string) => {
  const references = Object.fromEntries(
    states.map((state) => [state, `${marker}-${state}`]),
  ) as Record<CaseState, string>;
  const registration = registrationInput({
    incidentDate: date,
    receivedDate: date,
    incidentCountry: "LV",
    policyNumber: `${marker} Rīga العربية`,
    insurerClaimReference: "Matrix insurer Apdrošinātājs شركة التأمين",
    claimedAmount: "1234.56",
    claimedCurrency: "EUR",
  });
  let operationId = "";
  for (const state of states) {
    const opened = await caseAct(page, references[state], 0, {
      task: "case.open",
      inputs: {
        ...prefixedInputs("field:", registration, true),
        ...(state === "undecided"
          ? { "field:claimedAmount": "9999999.999", "field:claimedCurrency": "KWD" }
          : {}),
      },
    });
    const reference = issued(opened);
    references[state] = reference;
    const acceptedId = await advanceCase(page, reference, state, date);
    if (acceptedId !== null) {
      operationId = acceptedId;
    }
    await assertCase(page, reference, state);
    if (state === "decided") {
      await caseAct(page, reference, 2, {
        task: "case.recordPayment",
        inputs: {
          "field:paymentDate": date,
          "field:paidAmount": "100",
          "field:paidCurrency": "EUR",
        },
      });
      await execute(page, {
        operationId: mintOperationId(),
        task: "note.add",
        binding: {
          kind: "NOTE",
          target: {
            kind: "REFERENCE",
            caseReference: reference,
          },
        },
        inputs: {
          "input:noteText":
            "Documents received. Review the remaining payment after the claimant confirms the estimate.",
        },
      });
    }
  }
  return {
    references,
    operationId,
  };
};
const registerActor = async (
  page: Page,
  issuer: string,
  reference: string,
  displayName = "Synthetic matrix account",
) => {
  const target = {
    kind: "SERVICE",
    issuer,
    subject: `matrix-${randomUUID()}`,
  } as const;
  const registered = await execute(page, {
    operationId: mintOperationId(),
    task: "people.register",
    binding: { kind: "PEOPLE", expectedRevision: 0 },
    inputs: {
      "input:profile.displayName": displayName,
      ...prefixedInputs("input:principal.", target),
    },
  });
  if (registered.subject.kind !== "PEOPLE") {
    throw new Error("E2E_MATRIX_PEOPLE_RECEIPT");
  }
  await applyPeople(page, {
    operationId: mintOperationId(),
    task: "people.grant",
    binding: await reviewedPeopleBinding(page, await selectedActor(page, target)),
    inputs: {
      "input:role": "CASE_READER",
      "input:scope": { kind: "CASE", target: { kind: "REFERENCE", caseReference: reference } },
    },
  });
  return registered.subject.targetActor.kind === "DISCLOSED"
    ? registered.subject.targetActor.actor.actorId
    : registered.subject.targetActor.actorId;
};
const setOwnerCaseWork = async (
  page: Page,
  actorId: string,
  reference: string,
  date: string,
  restore: () => Promise<void>,
) => {
  await workAct(page, reference, 0, { "field:responsibleActor": actorId });
  await planReminder(page, reference, date, "Dup");
  const assigned = await request(page, "case.get", {
    target: {
      kind: "REFERENCE",
      caseReference: reference,
    },
  });
  if (assigned.outcome.kind !== "SUCCEEDED") {
    throw new Error("Matrix case work must be readable");
  }
  expect(assigned.outcome.data.mine).toBe(true);
  expect(assigned.outcome.data.work.responsible?.actorId).toBe(actorId);
  return async () => {
    try {
      await workAct(page, reference, 1, { "field:responsibleActor": null });
    } finally {
      await restore();
    }
  };
};
const unavailableCaseWork = async (page: Page, issuer: string, reference: string, date: string) => {
  const target = {
    kind: "HUMAN",
    issuer,
    subject: `matrix-assignee-${randomUUID()}`,
  } as const;
  const registered = await execute(page, {
    operationId: mintOperationId(),
    task: "people.register",
    binding: { kind: "PEOPLE", expectedRevision: 0 },
    inputs: {
      "input:profile.displayName": "Synthetic matrix account",
      ...prefixedInputs("input:principal.", target),
    },
  });
  if (registered.subject.kind !== "PEOPLE") {
    throw new Error("Expected the independently registered human assignee");
  }
  const actorId =
    registered.subject.targetActor.kind === "DISCLOSED"
      ? registered.subject.targetActor.actor.actorId
      : registered.subject.targetActor.actorId;
  await applyPeople(page, {
    operationId: mintOperationId(),
    task: "people.grant",
    binding: await reviewedPeopleBinding(page, await selectedActor(page, target)),
    inputs: {
      "input:role": "CASE_HANDLER",
      "input:scope": { kind: "CASE", target: { kind: "REFERENCE", caseReference: reference } },
    },
  });
  const yesterday = new Date(`${date}T12:00:00Z`);
  yesterday.setUTCDate(yesterday.getUTCDate() - 1);
  await workAct(page, reference, 0, { "field:responsibleActor": actorId });
  await planReminder(page, reference, yesterday.toISOString().slice(0, 10));
  await applyPeople(page, {
    operationId: mintOperationId(),
    task: "people.disable",
    binding: await reviewedPeopleBinding(page, await selectedActor(page, target)),
    inputs: {},
  });
  const current = await request(page, "case.get", {
    target: {
      kind: "REFERENCE",
      caseReference: reference,
    },
  });
  if (current.outcome.kind !== "SUCCEEDED") {
    throw new Error("Unavailable work must remain readable to its actual reader");
  }
  expect(current.outcome.data.revision).toBe(3);
  expect(current.outcome.data.work.responsible).toEqual({
    actorId,
    principalKind: "HUMAN",
    availability: "DISABLED",
    displayName: {
      kind: "NAMED",
      value: "Synthetic matrix account",
    },
  });
  expect(current.outcome.data.mine).toBe(false);
};
const maximumLength = (input: TaskInputId): number => {
  const scalar = taskScalar(input)?.scalar;
  if (scalar?.kind === "PLAIN_TEXT") {
    return scalar.maximumScalars;
  }
  if (scalar?.kind === "TEXT") {
    if (scalar.maximumCharacters !== null) {
      return scalar.maximumCharacters;
    }
    // A permanent token grammar carries its own maximum, separately from authoring limits.
    const bound = scalar.format.grammar?.match(/\{\d+,(\d+)\}$/u)?.[1];
    if (bound !== undefined) {
      return Number(bound);
    }
  }
  throw new Error(`No declared character limit for ${input}`);
};

const seedLimits = async (page: Page, marker: string, date: string, issuer: string) => {
  const prefix = marker.replaceAll("-", "");
  const amount = taskScalar("field:claimedAmount")?.scalar;
  if (amount?.kind !== "AMOUNT") {
    throw new Error("No declared claimed amount limits.");
  }
  const repeated = (input: TaskInputId, text: string) =>
    text
      .repeat(Math.ceil(maximumLength(input) / text.length))
      .slice(0, maximumLength(input))
      .trimEnd();
  const party = "P".repeat(maximumLength("input:partyName"));
  const fields = registrationInput({
    incidentDate: date,
    receivedDate: date,
    incidentCountry: "LV",
    policyNumber: prefix.padEnd(maximumLength("field:policyNumber"), "X"),
    insurerClaimReference: repeated("field:insurerClaimReference", "LIM/"),
    claimedAmount: `${"9".repeat(amount.maximumIntegerDigits)}.99`,
    claimedCurrency: "EUR",
    incidentDescription: repeated("field:incidentDescription", "Synthetic incident narrative. "),
  });

  const references: string[] = [];
  for (const index of [0, 1]) {
    const opened = await caseAct(page, `${prefix}-${index}`, 0, {
      task: "case.open",
      inputs: {
        ...prefixedInputs("field:", fields, true),
        "input:parties": [
          {
            "input:partyRole": "CLAIMANT",
            "input:partyName":
              index === 0 ? party : repeated("input:partyName", "Long synthetic compoundword "),
          },
        ],
      },
    });
    const caseReference = issued(opened);
    references.push(caseReference);
    const binding = { target: { kind: "REFERENCE" as const, caseReference } };
    await execute(page, {
      operationId: mintOperationId(),
      task: "reminder.create",
      binding: { kind: "REMINDER", ...binding },
      inputs: {
        "input:reminderAction": "R".repeat(maximumLength("input:reminderAction")),
        "input:reminderDueDate": date,
      },
    });
    await execute(page, {
      operationId: mintOperationId(),
      task: "note.add",
      binding: { kind: "NOTE", ...binding },
      inputs: { "input:noteText": repeated("input:noteText", "Synthetic limit note. ") },
    });
  }

  const target = { kind: "SERVICE", issuer, subject: `matrix-limits-${randomUUID()}` } as const;
  const domain = "@the.example.test";
  const contact = "K".repeat(maximumLength("input:profile.contact") - domain.length) + domain;
  await execute(page, {
    operationId: mintOperationId(),
    task: "people.register",
    binding: { kind: "PEOPLE", expectedRevision: 0 },
    inputs: {
      "input:profile.displayName": "D".repeat(maximumLength("input:profile.displayName")),
      "input:profile.contact": contact,
      ...prefixedInputs("input:principal.", target),
    },
  });
  const [first, second] = references;
  if (first === undefined || second === undefined) {
    throw new Error("Expected two issued case references.");
  }
  const selection = { kind: "REFERENCE", caseReference: first } as const;
  return [
    {
      id: "cases-all",
      path: `/cases?view=ALL&q=${encodeURIComponent(prefix)}`,
      ready: "#case-list-title",
      endpoint: "case.list",
      expectedReference: first,
    },
    {
      id: "case-limits-separated",
      path: referencePath(first),
      ready: "#case-detail-title",
      endpoint: "case.get",
      expectedInput: { target: selection },
    },
    {
      id: "case-limits-unbroken",
      path: referencePath(second),
      ready: "#case-detail-title",
      endpoint: "case.get",
      expectedInput: { target: { kind: "REFERENCE", caseReference: second } },
    },
    {
      id: "reminders",
      path: "/reminders",
      ready: "#reminder-queue-title",
      endpoint: "reminder.list",
    },
    { id: "people-list", path: "/people", ready: "#people-title", endpoint: "people.list" },
    {
      id: "people-history",
      path: "/people-history",
      ready: "#people-history-title",
      endpoint: "people.history",
      expectedInput: { limit: 50 },
    },
  ] satisfies MatrixRoute[];
};
export type DesignDataset = {
  caseReferences?: ReadonlyArray<string>;
  routes: ReadonlyArray<MatrixRoute>;
  businessDate: string;
  cookies: Awaited<ReturnType<BrowserContext["cookies"]>>;
  close: () => Promise<void>;
};
export const prepareDesignDataset = async (
  browser: Browser,
  baseURL: string,
  fixture: "standard" | "limits" = "standard",
): Promise<DesignDataset> => {
  const context = await browser.newContext({
    baseURL,
    ignoreHTTPSErrors: true,
  });
  const page = await context.newPage();
  let restore = () => Promise.resolve();
  try {
    await openAuthenticated(page);
    // This independent fixture client begins only after the app's bootstrap reads settle.
    await expect(page.locator('.worklist[aria-busy="false"]')).toBeVisible();
    await expect(page.locator('.summary-band[aria-busy="true"]')).toHaveCount(0);
    const stewardship = await ownerStewardship(page);
    ({ restore } = stewardship);
    await stewardship.enable();
    const contextReply = await request(page, "context", {});
    if (
      contextReply.outcome.kind !== "SUCCEEDED" ||
      contextReply.outcome.data.requester.kind !== "ACTIVE"
    ) {
      throw new Error("E2E_MATRIX_CONTEXT_REFUSED");
    }
    const marker = `DM-${randomUUID().slice(0, 8)}`;
    const date = contextReply.outcome.data.requester.businessDate;
    if (fixture === "limits") {
      const limitRoutes = await seedLimits(page, marker, date, stewardship.inventory.issuer);
      return {
        routes: limitRoutes,
        businessDate: date,
        cookies: await context.cookies(),
        close: async () => {
          try {
            await restore();
          } finally {
            await context.close();
          }
        },
      };
    }
    const cases = await seedCases(page, marker, date);
    restore = await setOwnerCaseWork(
      page,
      contextReply.outcome.data.requester.actorId,
      cases.references.undecided,
      contextReply.outcome.data.requester.businessDate,
      restore,
    );
    await unavailableCaseWork(
      page,
      stewardship.inventory.issuer,
      cases.references.decided,
      contextReply.outcome.data.requester.businessDate,
    );
    const actorId = await registerActor(
      page,
      stewardship.inventory.issuer,
      cases.references.undecided,
    );
    return {
      caseReferences: Object.values(cases.references),
      routes: routes({
        ...cases,
        marker,
        actorId,
      }),
      businessDate: contextReply.outcome.data.requester.businessDate,
      cookies: await context.cookies(),
      close: async () => {
        try {
          await restore();
        } finally {
          await context.close();
        }
      },
    };
  } catch (error) {
    try {
      await restore();
    } finally {
      await context.close();
    }
    throw error;
  }
};

/** Ordinary list rows for the density requirements. The design matrix separately seeds stress cases. */
export const prepareWorklistDensity = async (
  browser: Browser,
  baseURL: string,
  claimant = "Sample claimant",
) => {
  const context = await browser.newContext({ baseURL, ignoreHTTPSErrors: true });
  try {
    const page = await context.newPage();
    await openAuthenticated(page);
    await expect(page.locator('.worklist[aria-busy="false"]')).toBeVisible();
    await expect(page.locator('.summary-band[aria-busy="true"]')).toHaveCount(0);
    const { issuer } = await syntheticPrincipals();
    const observed = await request(page, "context", {});
    if (
      observed.outcome.kind !== "SUCCEEDED" ||
      observed.outcome.data.requester.kind !== "ACTIVE"
    ) {
      throw new Error("Density fixture requires an active requester.");
    }
    const { actorId, businessDate } = observed.outcome.data.requester;
    const marker = `AN-${randomUUID().slice(0, 8)}`;
    const registration = registrationInput({
      incidentDate: businessDate,
      receivedDate: businessDate,
      incidentCountry: "LV",
      policyNumber: marker,
      claimedAmount: "1234.56",
      claimedCurrency: "EUR",
    });
    const references: string[] = [];
    for (const number of [1, 2, 3, 4, 5, 6]) {
      const opened = await caseAct(page, `${marker}-${number}`, 0, {
        task: "case.open",
        inputs: {
          ...prefixedInputs("field:", registration, true),
          ...(number === 1
            ? {
                "input:parties": [{ "input:partyRole": "CLAIMANT", "input:partyName": claimant }],
              }
            : {}),
        },
      });
      references.push(issued(opened));
    }
    const [first, second] = references;
    if (first === undefined || second === undefined) {
      throw new Error("Expected issued reports for the density fixture.");
    }
    await workAct(page, first, 0, { "field:responsibleActor": actorId });
    await planReminder(page, first, businessDate, `Review ${marker}`);
    await planReminder(page, second, businessDate, `Review ${marker}`);
    await registerActor(page, issuer, first, `Analyst ${marker}`);
    return { marker, references, cookies: await context.cookies() };
  } finally {
    await context.close();
  }
};

/** The density cases plus one related-case link, so Cases, Reminders and Related cases show references. */
export const prepareReferenceLines = async (browser: Browser, baseURL: string) => {
  const prepared = await prepareWorklistDensity(browser, baseURL);
  const [first, second] = prepared.references;
  if (first === undefined || second === undefined) {
    throw new Error("Expected two density cases to relate.");
  }
  const context = await browser.newContext({ baseURL, ignoreHTTPSErrors: true });
  try {
    await context.addCookies(prepared.cookies);
    const page = await context.newPage();
    await openAuthenticated(page);
    await execute(page, {
      operationId: mintOperationId(),
      task: "link.add",
      binding: { kind: "LINK", target: { kind: "REFERENCE", caseReference: first } },
      inputs: { "input:relatedCase": { kind: "REFERENCE", caseReference: second } },
    });
    return { ...prepared, related: first, cookies: await context.cookies() };
  } finally {
    await context.close();
  }
};
