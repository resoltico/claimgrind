import { useEffect } from "react";
import { operationAffordance } from "../../../support/affordances.fixtures";
import {
  caseSubject,
  caseDocumentInput,
  caseIdentityScreen,
  correctionChoices,
} from "../../../support/case-document.fixtures";
import { humanReadHttpReply as response } from "../../../support/human-read-reply.fixtures";
import { timelineDocument } from "../../../support/timeline-document.fixtures";
import userEvent from "@testing-library/user-event";
import { within } from "@testing-library/react";

import { beforeEach, it, expect, vi } from "vitest";
import { render, screen } from "../../../support/presentation-test-support";
import { CaseDetail } from "../../../../src/features/case/CaseDetail";
import { definition } from "../../../support/service-ui.fixtures";
beforeEach(() => vi.stubGlobal("fetch", vi.fn()));
const linkTarget = { kind: "ID", caseId: caseSubject.caseId } as const;
const UnsupportedAction = ({ unavailable }: { unavailable: () => void }) => {
  useEffect(unavailable, [unavailable]);
  return null;
};

it("erased cases retain their exact reference and revision but expose no facts or acts", async () => {
  vi.mocked(fetch)
    .mockResolvedValueOnce(
      response("case.get", {
        ...caseDocumentInput(
          { subject: { ...caseSubject, revision: 4 }, history: "SUMMARY" },
          {
            regions: [
              {
                role: "IDENTITY",
                content: {
                  kind: "ENTRIES",
                  entries: [
                    {
                      key: "caseReference",
                      labelId: "field.caseReference.label",
                      prominence: "PRIMARY",
                      value: { kind: "REFERENCE", value: "CC-KJF5-1B4Z-8Y0G-05TZ-09" },
                    },
                  ],
                },
              },
              {
                role: "NOTICE",
                content: {
                  kind: "NOTICE",
                  notices: [{ messageId: "lifecycle.ERASED.meaning", tone: "FINAL" }],
                },
              },
            ],
          },
        ),
        disclosure: "ERASED",
      }),
    )
    .mockResolvedValueOnce(response("case.timeline", timelineDocument([], null, "SUMMARY")));
  render(
    <CaseDetail
      target={{ kind: "REFERENCE", caseReference: "CC-KJF5-1B4Z-8Y0G-05TZ-09" }}
      reloadSignal={0}
      definition={definition.catalog}
      onBack={vi.fn()}
      onAct={vi.fn()}
    />,
  );
  expect(await screen.findByText(/Case erased\. The case ID/u)).toBeVisible();
  expect(document.body).toHaveTextContent("CC-KJF5-1B4Z-8Y0G-05TZ-09");
  expect(document.querySelector('.record-view [data-entry="policyNumber"]')).toBeNull();
  expect(screen.queryByText("Available acts")).toBeNull();
});

it("shows Core-offered alternatives when an unavailable act has no recommendation", async () => {
  const user = userEvent.setup();
  const current = caseDocumentInput(
    {
      subject: { ...caseSubject, revision: 4 },
      actions: [
        operationAffordance(
          "case.correct",
          {
            kind: "CASE",
            target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
            expectedRevision: 4,
          },
          {},
          undefined,
          {
            "group:decision": correctionChoices.decision,
          },
        ),
        operationAffordance(
          "case.reopen",
          {
            kind: "CASE",
            target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
            expectedRevision: 4,
          },
          {},
          undefined,
          {
            "group:decision": correctionChoices.decision,
          },
        ),
      ],
      history: "NONE",
    },
    {
      regions: [...caseIdentityScreen.regions, ...[]],
    },
  );
  vi.mocked(fetch).mockResolvedValueOnce(response("case.get", current));
  const onAct = vi.fn();
  render(
    <CaseDetail
      target={{ kind: "REFERENCE", caseReference: "CC-DHJF-QSDF-HE09-9QQQ-40" }}
      operation={{
        act: "case.decide",
        key: "unsupported",
        render: (_current, _reload, unavailable) => <UnsupportedAction unavailable={unavailable} />,
      }}
      reloadSignal={0}
      definition={definition.catalog}
      onBack={vi.fn()}
      onAct={onAct}
    />,
  );
  const callout = await screen.findByRole("alert");
  expect(callout).toHaveTextContent("This action is not currently offered for this case.");
  await user.click(within(callout).getByRole("button", { name: "More actions" }));
  expect(screen.getByRole("menuitem", { name: /Correct case facts/u })).toBeVisible();
  await user.click(screen.getByRole("menuitem", { name: /Reopen/u }));
  expect(onAct).toHaveBeenCalledWith(
    expect.objectContaining<{ subject: unknown }>({
      subject: expect.objectContaining({ revision: 4 }),
    }),
    expect.objectContaining({ task: "case.reopen" }),
    expect.any(String),
  );
  expect(callout.querySelector(".primary")).toBeNull();
});

it.each([
  ["without", []],
  ["with", [operationAffordance("note.add", { kind: "NOTE", target: linkTarget })]],
])("offers what a link offers to someone %s the right to add notes", async (_name, actions) => {
  const linkId = "80000000-0000-4000-8000-000000000001";
  const current = caseDocumentInput(
    { actions, history: "NONE" },
    {
      regions: [
        ...caseIdentityScreen.regions,
        {
          role: "RELATED_CASES",
          content: {
            kind: "TABLE",
            columns: [
              {
                key: "reference",
                labelId: "label.details",
                prominence: "PRIMARY",
                joins: null,
                isMoney: false,
              },
            ],
            rows: [
              {
                key: linkId,
                actions: [
                  operationAffordance("link.remove", { kind: "LINK", target: linkTarget, linkId }),
                ],
                values: [{ kind: "TEXT", value: "Related" }],
              },
            ],
          },
        },
      ],
    },
  );
  vi.mocked(fetch).mockResolvedValueOnce(response("case.get", current));
  render(
    <CaseDetail
      target={linkTarget}
      reloadSignal={0}
      definition={definition.catalog}
      onBack={vi.fn()}
      onAct={vi.fn()}
    />,
  );
  await userEvent.click(await screen.findByRole("button", { name: "Actions for Related" }));
  expect(screen.getByRole("menuitem", { name: /Remove/u })).not.toHaveAttribute("aria-disabled");
});
