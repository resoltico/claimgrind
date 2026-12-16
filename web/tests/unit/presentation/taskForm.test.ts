import type { AuthoredGrantScope, OperationInputs_link_add } from "@contracts/client";
import { formValueText } from "../../../src/protocol/forms";
import { createDraft } from "../../../src/operation/operationDraft";
import { initialAffordanceValues } from "../../../src/operation/affordances";
import { operationAffordance } from "../../support/affordances.fixtures";
import { expect, it } from "vitest";
import { assembleTask } from "../../../src/operation/taskForm";
import { taskForCommand, taskInput } from "../../../src/protocol/taskCatalog";
import { isCaseAct } from "../../../src/operation/metadata";
const operationId = "019aa6a0-0000-7000-8000-000000000001";
const target = { kind: "ID", caseId: "00000000-0000-4000-8000-000000000002" } as const;
it("keeps reviewed selection and version outside authored inputs", () => {
  const value = assembleTask(
    "case.removePayment",
    {
      "input:expectedRevision": "999",
      "input:paymentId": "foreign",
      "field:policyNumber": "foreign",
    },
    { kind: "CASE", target, expectedRevision: 7, paymentId: operationId },
    operationId,
  );
  expect(value.command).toEqual({
    operationId,
    task: "case.removePayment",
    binding: { kind: "CASE", target, expectedRevision: 7, paymentId: operationId },
    inputs: {},
  });
});
it("preserves authored tokens, omission, null, empty text and exact money", () => {
  const value = assembleTask(
    "case.amendRegistration",
    {
      "field:policyNumber": "",
      "field:incidentDescription": null,
      "field:claimedAmount": "12.3400",
      "field:claimedCurrency": "EUR",
    },
    { kind: "CASE", target, expectedRevision: 1 },
    operationId,
  );
  expect(value.command.inputs).toEqual({
    "field:policyNumber": "",
    "field:incidentDescription": null,
    "field:claimedAmount": "12.3400",
    "field:claimedCurrency": "EUR",
  });
  expect(value.command.inputs).not.toHaveProperty("field:insurerClaimReference");
});
it("retains work omission and explicit clearing without a second intent vocabulary", () => {
  const value = assembleTask(
    "work.update",
    { "field:responsibleActor": null },
    { kind: "WORK", target, expectedRevision: 2 },
    operationId,
  );
  expect(value.command.inputs).toEqual({ "field:responsibleActor": null });
});
it("freezes submitted row ordinals separately from the business map", () => {
  const rows = [
    { key: "row-a", values: { "input:role": "CASE_READER", "input:scope": "INSTALLATION" } },
    { key: "row-b", values: { "input:role": "CASE_READER", "input:scope": "INSTALLATION" } },
  ];
  const value = assembleTask(
    "people.admit",
    {
      peopleGrants: { kind: "COLLECTION", rows },
      "input:principal.kind": "HUMAN",
      "input:principal.issuer": "https://issuer.example/",
      "input:principal.subject": "person",
      "input:profile.displayName": "Person",
    },
    { kind: "PEOPLE", expectedRevision: 0 },
    operationId,
  );
  expect(value.submittedRows.peopleGrants).toEqual(["row-a", "row-b"]);
  expect(Object.isFrozen(value.submittedRows.peopleGrants)).toBe(true);
  expect(
    value.command.task === "people.admit" ? value.command.inputs["input:grants"] : null,
  ).toEqual([
    { "input:role": "CASE_READER", "input:scope": { kind: "INSTALLATION" } },
    { "input:role": "CASE_READER", "input:scope": { kind: "INSTALLATION" } },
  ]);
  rows.reverse();
  expect(value.submittedRows.peopleGrants).toEqual(["row-a", "row-b"]);
});
it("uses task identities and declarations without a field mapping table", () => {
  expect(taskForCommand({ task: "case.open" }).id).toBe("case.open");
  expect(taskInput("field:policyNumber").key).toBe("policyNumber");
  expect(isCaseAct("case.recordPayment")).toBe(true);
  expect(isCaseAct("people.disable")).toBe(false);
});

it("rejects duplicate local row keys before correlating diagnostics", () => {
  const rows = [
    { key: "same", values: {} },
    { key: "same", values: {} },
  ];
  expect(() =>
    assembleTask(
      "people.admit",
      { peopleGrants: { kind: "COLLECTION", rows } },
      { kind: "PEOPLE", expectedRevision: 0 },
      operationId,
    ),
  ).toThrow("row keys must be unique");
});
it("excludes the retired authored reference from opening assembly", () => {
  const binding = { kind: "CASE", expectedRevision: 0 } as const;
  const automaticOnly = operationAffordance("case.open", binding, {}, ["field:policyNumber"]);
  for (const inputs of [
    {},
    { "field:caseReference": "Case-A" },
    { "field:caseReference": "" },
    { "field:caseReference": null },
  ]) {
    const value = assembleTask("case.open", inputs, binding, operationId, automaticOnly);
    expect(value.command.binding).toEqual(binding);
    expect(value.command.inputs).toEqual({});
  }
});

it("submits untouched required text controls as empty text for Core field advice", () => {
  const action = operationAffordance(
    "people.register",
    { kind: "PEOPLE", expectedRevision: 0 },
    {
      "input:principal.kind": "HUMAN",
      "input:principal.issuer": "https://issuer.example/",
    },
  );
  const values = initialAffordanceValues(action);
  expect(values["input:principal.subject"]).toBe("");
  expect(values["input:profile.displayName"]).toBe("");
  expect(values).not.toHaveProperty("input:profile.contact");
  const submitted = assembleTask("people.register", values, action.binding, operationId);
  expect(submitted.command.inputs).toMatchObject({
    "input:principal.subject": "",
    "input:profile.displayName": "",
  });
});

it("serializes exactly one active grant target", () => {
  const binding = { kind: "PEOPLE", actorId: operationId, expectedRevision: 3 } as const;
  const reference = "CC-55KW-SSJ4-8HMS-G1BH-73";
  for (const [selection, expected] of [
    [{ kind: "INSTALLATION" }, { "input:scope": { kind: "INSTALLATION" } }],
    [
      { kind: "REFERENCE", text: reference },
      {
        "input:scope": { kind: "CASE", target: { kind: "REFERENCE", caseReference: reference } },
      },
    ],
    [
      { kind: "ID", text: operationId },
      {
        "input:scope": { kind: "CASE", target: { kind: "ID", caseId: operationId } },
      },
    ],
  ] as const) {
    const value = assembleTask(
      "people.grant",
      {
        "input:role": "CASE_READER",
        "input:scope": { kind: "GRANT_TARGET", selection },
        "input:caseId": "inactive-id",
        "field:caseReference": "inactive-reference",
      },
      binding,
      operationId,
    );
    expect(value.command.inputs).toEqual({ "input:role": "CASE_READER", ...expected });
    expect(value.command.binding).toEqual(binding);
  }
});

it("preserves the exact fixed Core-seeded ID target, role, actor and reviewed version", () => {
  const binding = { kind: "PEOPLE", actorId: operationId, expectedRevision: 9 } as const;
  const action = operationAffordance(
    "people.revoke",
    binding,
    { "input:role": "CASE_READER", "input:scope": "CASE", "input:caseId": target.caseId },
    [],
  );
  const draft = createDraft(
    { subject: "PEOPLE", kind: "people.revoke" },
    operationId,
    binding,
    initialAffordanceValues(action),
    null,
    action,
  );
  expect(draft.values["input:scope"]).toEqual({
    kind: "GRANT_TARGET",
    selection: { kind: "ID", text: target.caseId },
  });
  const value = assembleTask("people.revoke", draft.values, draft.binding, operationId);
  expect(value.command).toEqual({
    operationId,
    task: "people.revoke",
    binding,
    inputs: {
      "input:role": "CASE_READER",
      "input:scope": { kind: "CASE", target: { kind: "ID", caseId: target.caseId } },
    },
  });
  expect(action.editable).toEqual([]);
});

it("keeps existing scalar-list text while structured grant drafts stay outside scalar controls", () => {
  expect(formValueText(["first", "second"])).toBe("first,second");
  expect(formValueText(null)).toBe("");
  expect(formValueText(undefined)).toBe("");
  expect(
    formValueText({ kind: "GRANT_TARGET", selection: { kind: "REFERENCE", text: "PRIVATE" } }),
  ).toBe("");
});

it("fixed Core inputs win while the explicit reviewed binding stays unchanged", () => {
  const action = operationAffordance(
    "people.grant",
    { kind: "PEOPLE", actorId: "10000000-0000-4000-8000-000000000001", expectedRevision: 2 },
    { "input:role": "CASE_READER", "input:scope": "INSTALLATION" },
    [],
  );
  const value = assembleTask(
    "people.grant",
    { "input:role": "OWNER", "input:scope": "CASE", "field:caseReference": "OTHER" },
    { kind: "PEOPLE", actorId: "10000000-0000-4000-8000-000000000099", expectedRevision: 9 },
    operationId,
    action,
  );
  expect(value.command.binding).toEqual({
    kind: "PEOPLE",
    actorId: "10000000-0000-4000-8000-000000000099",
    expectedRevision: 9,
  });
  expect(value.command.inputs).toMatchObject({
    "input:role": "CASE_READER",
    "input:scope": { kind: "INSTALLATION" },
  });
  expect(value.command.inputs).not.toHaveProperty("field:caseReference");
});
it("a noneditable UPDATE seed remains dormant during a closed-case summary edit", () => {
  const binding = { kind: "WORK" as const, target, expectedRevision: 4 };
  const action = operationAffordance(
    "work.update",
    binding,
    {
      "field:responsibleActor": "10000000-0000-4000-8000-000000000099",
      "field:handlingSummary": "Saved summary",
    },
    ["field:handlingSummary"],
  );
  expect(initialAffordanceValues(action)).not.toHaveProperty("field:responsibleActor");
  const submission = assembleTask(
    "work.update",
    { "field:handlingSummary": "Updated summary" },
    binding,
    operationId,
    action,
  );
  expect(submission.command.inputs).toEqual({ "field:handlingSummary": "Updated summary" });
});

it("keeps tagged selectors closed in the generated client", () => {
  // @ts-expect-error -- A related case is mandatory.
  const missingLink: OperationInputs_link_add = {};
  const mixedLink: OperationInputs_link_add = {
    "input:relatedCase": {
      kind: "REFERENCE",
      caseReference: "CC-55KW-SSJ4-8HMS-G1BH-73",
      // @ts-expect-error -- A reference variant cannot also carry an ID.
      caseId: operationId,
    },
  };
  // @ts-expect-error -- A case scope requires a selector.
  const missingCase: AuthoredGrantScope = { kind: "CASE" };
  // @ts-expect-error -- An installation scope has no case selector.
  const mixedScope: AuthoredGrantScope = { kind: "INSTALLATION", target };
  expect([missingLink, mixedLink, missingCase, mixedScope]).toHaveLength(4);
});

it("uses Core input keys for invalid standalone scopes and stable admission rows", () => {
  const binding = { kind: "PEOPLE", actorId: operationId, expectedRevision: 3 } as const;
  const scenarios = [
    [{ kind: "UNSELECTED" }, "input:scope", "CHOICE_REQUIRED"],
    [{ kind: "ID", text: "" }, "input:caseId", "CASE_ID_REQUIRED"],
    [{ kind: "ID", text: "bad-id" }, "input:caseId", "CASE_ID_REQUIRED"],
    [{ kind: "REFERENCE", text: "" }, "field:caseReference", "REFERENCE_FORMAT.gui"],
    [{ kind: "REFERENCE", text: "bad reference" }, "field:caseReference", "REFERENCE_FORMAT.gui"],
  ] as const;
  for (const [selection, input, code] of scenarios) {
    const values = {
      "input:role": "CASE_READER",
      "input:scope": { kind: "GRANT_TARGET", selection },
    } as const;
    expect(() => assembleTask("people.grant", values, binding, operationId)).toThrow(
      expect.objectContaining({
        submittedRows: {},
        issues: [{ input, row: null, message: { messageId: `diagnostic.${code}`, arguments: [] } }],
      }),
    );
    expect(() =>
      assembleTask(
        "people.admit",
        {
          peopleGrants: {
            kind: "COLLECTION",
            rows: [
              {
                key: "first",
                values: { "input:role": "CASE_READER", "input:scope": "INSTALLATION" },
              },
              { key: "second", values },
            ],
          },
        },
        { kind: "PEOPLE", expectedRevision: 0 },
        operationId,
      ),
    ).toThrow(
      expect.objectContaining({
        submittedRows: { peopleGrants: ["first", "second"] },
        issues: [{ input, row: 1, message: { messageId: `diagnostic.${code}`, arguments: [] } }],
      }),
    );
  }
});

it("reports all invalid admission selectors in draft order with the original row keys", () => {
  const values = {
    peopleGrants: {
      kind: "COLLECTION",
      rows: [
        { key: "missing", values: { "input:role": "CASE_READER" } },
        { key: "valid", values: { "input:role": "CASE_READER", "input:scope": "INSTALLATION" } },
        {
          key: "bad/id",
          values: { "input:role": "CASE_READER", "input:scope": "CASE", "input:caseId": "bad-id" },
        },
        {
          key: "bad reference",
          values: {
            "input:role": "CASE_READER",
            "input:scope": "CASE",
            "field:caseReference": "bad reference",
          },
        },
      ],
    },
  } as const;
  expect(() =>
    assembleTask("people.admit", values, { kind: "PEOPLE", expectedRevision: 0 }, operationId),
  ).toThrow(
    expect.objectContaining({
      submittedRows: { peopleGrants: ["missing", "valid", "bad/id", "bad reference"] },
      issues: [
        {
          input: "input:scope",
          row: 0,
          message: { messageId: "diagnostic.CHOICE_REQUIRED", arguments: [] },
        },
        {
          input: "input:caseId",
          row: 2,
          message: { messageId: "diagnostic.CASE_ID_REQUIRED", arguments: [] },
        },
        {
          input: "field:caseReference",
          row: 3,
          message: { messageId: "diagnostic.REFERENCE_FORMAT.gui", arguments: [] },
        },
      ],
    }),
  );
});
