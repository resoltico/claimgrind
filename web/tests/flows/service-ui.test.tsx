import { workspaceSignOut } from "../support/workspace-actions";
import { markSignedOut } from "../../src/routing/signInAttempt";
import { caseSubject, caseDocumentInput } from "../support/case-document.fixtures";
import { operationAffordance } from "../support/affordances.fixtures";

import { reviewConfirm, waitForReviewConfirm } from "../support/review-controls";
import { stubWorklistSummary } from "../support/worklist-summary.fixtures";
import { workBasis } from "../support/inputs";
import { stubDashboardContext } from "../support/dashboard-context.fixtures";

import { getButton, render, screen } from "../support/presentation-test-support";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { createPresenter } from "../../src/presentation/presenter";
import { defaults } from "../../src/presentation/preferences";
import { App } from "../../src/shell/App";
import type { CurrentCase } from "../../src/api/service";
import { ScreenView } from "../../src/ui/ScreenView";
import { CatalogField } from "../../src/components/CatalogField";
import { OperationEditor } from "../../src/features/operation/OperationEditor";
import { wireReply } from "../support/reply.fixtures";
import { previewReply, draftAt } from "../support/presentation-state.fixtures";
import { endpointResponse } from "../support/transport-response.fixtures";
import { humanReadHttpReply } from "../support/human-read-reply.fixtures";
import { definition } from "../support/service-ui.fixtures";
const current: CurrentCase = caseDocumentInput({
  subject: { ...caseSubject, caseId: "20000000-0000-4000-8000-000000000001", revision: 1 },
  actions: [
    operationAffordance(
      "case.close",
      {
        kind: "CASE",
        target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
        expectedRevision: 1,
      },
      {},
      undefined,
      {},
    ),
  ],
  history: "FULL",
});
describe("catalog rendering", () => {
  it("renders catalog labels and all supplied field values without client-side normalization", () => {
    const changed = vi.fn();
    const incident = definition.catalog.fields.find((field) => field.name === "incidentDate");
    if (incident === undefined) {
      throw new Error("Incident catalog entry is required.");
    }
    render(
      <>
        <CatalogField field={incident} value="2026-09-01" onChange={changed} />
        <ScreenView
          view={{
            regions: (
              [
                {
                  titleId: "subject.CASE.label",
                  entries: [
                    {
                      key: "arbitrary-server-key",
                      labelId: "field.caseReference.label",
                      prominence: "PRIMARY",
                      value: { kind: "REFERENCE", value: "CC-55KW-SSJ4-8HMS-G1BH-73" },
                    },
                  ],
                },
              ] as const
            ).map((section) => ({
              role: "FACTS" as const,
              titleId: section.titleId,
              content: { kind: "ENTRIES" as const, entries: section.entries },
            })),
          }}
        />
      </>,
    );
    const input = screen.getByRole("group", { name: "Incident date" });
    expect(document.querySelector('input[name="incidentDate"]')).toHaveValue("2026-09-01");
    const descriptionId = input.getAttribute("aria-describedby");
    expect(descriptionId).not.toBeNull();
    expect(document.getElementById(descriptionId?.split(" ").at(-1) ?? "")).toHaveTextContent(
      createPresenter(defaults).fieldHint(incident.name),
    );
    expect(screen.getAllByText(createPresenter(defaults).fieldHint(incident.name))).toHaveLength(1);
    expect(screen.getByText("CC-55KW-SSJ4-8HMS-G1BH-73")).toBeVisible();
  });
});
const queueClosePreview = () => {
  vi.mocked(globalThis.fetch).mockImplementationOnce(() => Promise.resolve(previewReply()));
};
const sessionReply = (authenticated: boolean, antiforgeryToken: string) => {
  const reply = wireReply("session");
  if (reply.outcome.kind !== "SUCCEEDED") {
    throw new Error("Session fixture required");
  }
  return endpointResponse("session", {
    outcome: {
      ...reply.outcome,
      data: {
        ...reply.outcome.data,
        authenticated,
        antiforgeryToken,
        sessionName: authenticated ? "a".repeat(64) : null,
      },
    },
  });
};
const acceptsOperation = async (): Promise<void> => {
  const user = userEvent.setup();
  const fetch = vi.mocked(globalThis.fetch);
  queueClosePreview();
  fetch.mockImplementationOnce(() => {
    const reply = wireReply("operation.execute");
    if (reply.outcome.kind !== "ACCEPTED") {
      throw new Error("Receipt fixture required");
    }
    return Promise.resolve(
      endpointResponse("operation.execute", {
        ...reply,
        outcome: {
          kind: "ACCEPTED",
          document: {
            ...reply.outcome.document,
            screen: {
              regions: [
                {
                  role: "NOTICE",
                  content: {
                    kind: "NOTICE",
                    notices: [{ tone: "INFO", messageId: "task.case.close.done" }],
                  },
                },
                {
                  role: "DETAILS",
                  titleId: "label.technicalDetails",
                  content: {
                    kind: "ENTRIES",
                    entries: [
                      {
                        key: "operationId",
                        labelId: "field.operationId.label",
                        prominence: "DETAIL",
                        value: { kind: "IDENTIFIER", value: draftAt(1).operationId },
                      },
                    ],
                  },
                },
              ],
            },
          },
        },
      }),
    );
  });
  const committed = vi.fn();
  render(
    <OperationEditor
      definition={definition}
      current={current}
      observedCase={current}
      initialAct="case.close"
      onClose={vi.fn()}
      onCommitted={committed}
      onMutationLockChange={vi.fn()}
    />,
  );
  await user.click(getButton("Review changes"));
  expect(await screen.findByRole("dialog", { name: "Close the case" })).toBeVisible();
  await waitForReviewConfirm();
  await user.click(reviewConfirm());
  expect(
    await screen.findByRole("heading", {
      name: "Recorded change",
    }),
  ).toBeVisible();
  expect(screen.getByText("Case closed.")).toBeVisible();
  expect(screen.getByRole("button", { name: "Technical details" })).toBeVisible();
  expect(committed).toHaveBeenCalledOnce();
};
describe("metadata-driven operation acceptance", () => {
  beforeEach(() => vi.stubGlobal("fetch", vi.fn()));
  it(
    "prepares, reviews, and accepts an operation with React Aria modal semantics",
    acceptsOperation,
  );
});
const sessionLifecycle = async () => {
  markSignedOut();
  const user = userEvent.setup();
  const fetch = vi.mocked(globalThis.fetch);
  fetch.mockResolvedValueOnce(sessionReply(false, "anonymous"));
  const anonymous = render(<App />);
  const signIn = await screen.findByRole("link", {
    name: "Sign in again",
  });
  expect(signIn).toHaveAttribute("href", "/auth/login?language=en");
  expect(fetch).toHaveBeenCalledTimes(1);
  anonymous.unmount();
  fetch.mockResolvedValueOnce(sessionReply(true, "authenticated"));
  fetch.mockResolvedValueOnce(
    humanReadHttpReply("case.list", {
      screen: { regions: [] },
      subject: { kind: "LIST" },
      actions: [
        operationAffordance("case.open", { kind: "CASE", expectedRevision: 0 }, {}, undefined, {}),
      ],
      links: [],
      history: null,
      nextCursor: null,
      basis: { kind: "SNAPSHOT", observation: workBasis },
      disclosure: "CURRENT",
    }),
  );
  render(<App />);
  expect(
    await screen.findByRole("heading", {
      name: "Cases",
    }),
  ).toBeVisible();
  const signOut = await workspaceSignOut(user);
  const providerLanding = "#provider-logout";
  // A same-document target makes the provider handoff observable in jsdom.
  const location = new URL(providerLanding, window.location.href).href;
  fetch.mockResolvedValueOnce(
    endpointResponse("session.logout", {
      outcome: {
        kind: "SUCCEEDED",
        data: { kind: "PROVIDER", location },
        view: { regions: [] },
      },
    }),
  );
  await user.click(signOut);
  expect(
    await screen.findByRole("heading", {
      name: "You signed out",
    }),
  ).toBeVisible();
  expect(window.location.hash).toBe(providerLanding);
};
describe("service session lifecycle", () => {
  beforeEach(() => {
    stubDashboardContext();
  });
  beforeEach(() => vi.stubGlobal("fetch", vi.fn()));
  it("offers OIDC sign-in, then hydrates an authenticated return and signs out", sessionLifecycle);
});

beforeEach(() => {
  stubWorklistSummary();
});
