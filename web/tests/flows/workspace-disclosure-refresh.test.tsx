import { withReviewContext } from "../support/review-context.fixtures";
import { operationRequest, requestAddress } from "../support/transport-response.fixtures";
import type { RequesterDocument } from "../../src/protocol/types";
import { installationActions, activeRequester } from "../support/human-requester.fixtures";
import {
  caseSubject,
  caseDocumentInput,
  caseIdentityScreen,
} from "../support/case-document.fixtures";
import { operationAffordance } from "../support/affordances.fixtures";
import { humanReadReply } from "../support/human-read-reply.fixtures";

import type { TaskId } from "@contracts/client";
import {
  openPersonEditor,
  chooseAdmissionRole,
  DisclosureRefreshDriver,
} from "../support/people-dialog.fixtures";
import { reviewConfirm, waitForReviewConfirm } from "../support/review-controls";
import { timelineDocument } from "../support/timeline-document.fixtures";
import { stubViewCounts } from "../support/dashboard-context.fixtures";
import { workBasis } from "../support/inputs";
import userEvent from "@testing-library/user-event";
import { beforeEach, expect, it, vi } from "vitest";
import { act, within } from "@testing-library/react";
import { render, screen, waitFor } from "../support/presentation-test-support";
import { mockEndpoint } from "../support/endpoint-mocks";
import { peoplePreview } from "../support/people-operation.fixtures";
import { current } from "../support/presentation-state.fixtures";
import { useEndpoint } from "../../src/hooks/useEndpoint";
import { navigate } from "../../src/routing/navigation";
import { casePath, referencePath } from "../../src/routing/routes";
import { Dashboard } from "../../src/shell/Dashboard";
import { service, type ApiResult, type ServiceResponse } from "../../src/api/service";
beforeEach(() => {
  stubViewCounts();
});
const outcome = <const T,>(value: T) => ({ kind: "outcome" as const, status: 200, value });
const unavailable = {
  kind: "REJECTED",
  rejection: {
    kind: "REFUSED",
    advice: {
      message: { messageId: "diagnostic.RESOURCE_UNAVAILABLE", arguments: [] },
      action: "ASK_FOR_ACCESS",
    },
  },
} as const;
type Views = ReadonlyArray<"CASES" | "PEOPLE" | "OPERATIONS">;
const peopleTasks: ReadonlyArray<TaskId> = [
  "case.open",
  "people.admit",
  "people.list",
  "people.grants",
  "people.history",
  "people.requests",
  "people.requests.dismiss",
];
const requesterFor = (
  views: Views,
  tasks: ReadonlyArray<TaskId>,
  issuer: string | null,
): RequesterDocument => ({
  ...activeRequester,
  actions: installationActions(tasks, issuer),
  links: activeRequester.links.filter((link) =>
    views.some((view) => link.labelId === `view.${view}.label`),
  ),
  basis: { kind: "SNAPSHOT", observation: workBasis },
});
const contextFor = (
  views: Views,
  tasks: ReadonlyArray<TaskId>,
  issuer: string | null = null,
): ApiResult<ServiceResponse<"context">> =>
  outcome(humanReadReply("context", requesterFor(views, tasks, issuer)));

const deferred = <T,>() => {
  let finish: (value: T) => void = () => undefined;
  const promise = new Promise<T>((resolve) => {
    finish = resolve;
  });
  return { promise, finish };
};
const beginUnknownPeople = async (user: ReturnType<typeof userEvent.setup>) => {
  await user.click(await screen.findByRole("link", { name: "Accounts and access" }));
  await screen.findByText("PREVIOUS_ACTOR_CANARY");
  await openPersonEditor();
  await waitFor(() => {
    expect(document.querySelector('[name="input:principal.subject"]')).not.toBeNull();
  });
  for (const [name, value] of [
    ["input:principal.subject", "pending-target"],
    ["input:profile.displayName", "Synthetic pending person"],
  ]) {
    await user.type(document.querySelector<HTMLInputElement>(`[name="${name}"]`)!, value!);
  }
  await chooseAdmissionRole();
  await user.click(screen.getByRole("button", { name: "Review changes" }));
  await waitForReviewConfirm();
  await user.type(
    screen.getByRole("textbox", { name: "Enter the exact sign-in ID." }),
    "pending-target",
  );
  await user.click(reviewConfirm());
  await screen.findByRole("button", { name: "Send again" });
};
const peopleReads = () => {
  mockEndpoint("case.list").mockResolvedValue(
    outcome({
      ...humanReadReply("case.list", {
        screen: { regions: [] },
        subject: { kind: "LIST" },
        actions: [],
        links: [],
        history: null,
        nextCursor: null,
        basis: { kind: "SNAPSHOT", observation: workBasis },
        disclosure: "CURRENT",
      }),
    }),
  );
  mockEndpoint("people.list")
    .mockResolvedValueOnce(
      outcome({
        ...humanReadReply("people.list", {
          screen: {
            regions: [
              {
                role: "RESULTS",
                content: {
                  kind: "TABLE",
                  columns: [
                    {
                      key: "actor",
                      labelId: "field.profile.displayName.label",
                      prominence: "PRIMARY",
                      joins: null,
                      isMoney: false,
                    },
                  ],
                  rows: [
                    {
                      key: "00000000-0000-4000-8000-000000000001",
                      link: {
                        endpoint: "people.grants",
                        input: {
                          actorId: {
                            actorId: "00000000-0000-4000-8000-000000000001",
                            displayName: { kind: "NAMED", value: "PREVIOUS_ACTOR_CANARY" },
                            principalKind: "HUMAN",
                            availability: "AVAILABLE",
                          }.actorId,
                          limit: 20,
                        },
                      },
                      values: [
                        {
                          kind: "ACTOR",
                          value: {
                            actorId: "00000000-0000-4000-8000-000000000001",
                            displayName: { kind: "NAMED", value: "PREVIOUS_ACTOR_CANARY" },
                            principalKind: "HUMAN",
                            availability: "AVAILABLE",
                          },
                        },
                      ],
                    },
                  ],
                },
              },
            ],
          },
          subject: { kind: "LIST" },
          actions: [],
          links: [],
          history: null,
          nextCursor: null,
          basis: { kind: "SNAPSHOT", observation: workBasis },
          disclosure: "CURRENT",
        }),
      }),
    )
    .mockResolvedValue(outcome({ representation: "HUMAN", outcome: unavailable }));
};
it("retains the exact uncertain people request when delayed context removes its navigation view", async () => {
  const delayed = deferred<ApiResult<ServiceResponse<"context">>>();
  const metadata = mockEndpoint("context")
    .mockResolvedValueOnce(
      contextFor(["CASES", "PEOPLE", "OPERATIONS"], peopleTasks, "https://issuer.example/"),
    )
    .mockReturnValue(delayed.promise);
  peopleReads();
  peoplePreview();
  const execute = vi
    .spyOn(service, "execute")
    .mockResolvedValueOnce({
      kind: "deliveryFailure",
      notice: { kind: "local", reason: "unreachable" },
      dispatched: true,
    })
    .mockImplementation((prepared) =>
      Promise.resolve(
        outcome({
          representation: "HUMAN",
          operationId: prepared.input.operationId,
          outcome: unavailable,
        }),
      ),
    );
  const user = userEvent.setup();
  render(<Dashboard />);
  await beginUnknownPeople(user);
  const original = execute.mock.calls[0]![0].bytes;
  await user.click(screen.getByRole("button", { name: "Send again" }));
  await waitFor(() => {
    expect(metadata.mock.calls.length).toBeGreaterThan(1);
  });
  await act(async () => {
    delayed.finish(contextFor(["CASES", "OPERATIONS"], ["case.open"]));
    await delayed.promise;
  });
  const behind = { name: "Accounts and access", hidden: true };
  expect(screen.getByRole("heading", { ...behind, level: 1 })).toBeInTheDocument();
  expect(screen.queryByRole("link", behind)).toBeNull();
  expect(document.body).not.toHaveTextContent("PREVIOUS_ACTOR_CANARY");
  // The unfinished request stays open.
  await user.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Send again" }));
  expect(execute.mock.calls.map(([prepared]) => prepared.bytes)).toEqual([
    original,
    original,
    original,
  ]);
});
const RefreshDisclosure = () => {
  const context = useEndpoint("context", {});
  return (
    <button
      type="button"
      onClick={() => {
        context.reload();
      }}
    >
      Refresh disclosure
    </button>
  );
};
it("keeps the requested case route while an actual read refusal removes every current fact", async () => {
  await import("../../src/features/case/CaseDetail");
  let stage: "visible" | "hidden" | "denied" = "visible";
  mockEndpoint("context").mockImplementation(() =>
    Promise.resolve(
      stage === "hidden"
        ? contextFor(["OPERATIONS"], [])
        : contextFor(["CASES", "PEOPLE", "OPERATIONS"], peopleTasks, "https://issuer.example/"),
    ),
  );
  const visible = caseDocumentInput(
    {
      subject: { ...caseSubject, caseId: current.subject.caseId },
      actions: [
        operationAffordance(
          "case.close",
          {
            kind: "CASE",
            target: { kind: "ID", caseId: current.subject.caseId },
            expectedRevision: 1,
          },
          {},
          undefined,
          {},
        ),
      ],
      history: "FULL",
    },
    {
      regions: [
        ...caseIdentityScreen.regions,
        {
          role: "FACTS",
          content: {
            kind: "ENTRIES",
            entries: [
              {
                key: "policyNumber",
                labelId: "field.policyNumber.label",
                prominence: "PRIMARY",
                value: { kind: "PARTY", value: "CURRENT_FACT_CANARY" },
              },
            ],
          },
        },
      ],
    },
  );
  const refusal = deferred<ApiResult<ServiceResponse<"case.get">>>();
  const caseRead = mockEndpoint("case.get").mockImplementation(() =>
    stage === "denied"
      ? refusal.promise
      : Promise.resolve(outcome(humanReadReply("case.get", visible))),
  );
  mockEndpoint("case.timeline").mockResolvedValue(
    outcome({
      ...humanReadReply("case.timeline", timelineDocument()),
    }),
  );
  const path = casePath(current.subject.caseId);
  navigate(path);
  const user = userEvent.setup();
  render(
    <>
      <Dashboard />
      <RefreshDisclosure />
    </>,
  );
  const visibleFact = () => screen.findByText("CURRENT_FACT_CANARY", {}, { timeout: 5_000 });
  expect(await visibleFact()).toBeVisible();
  const submitted = caseRead.mock.calls.length;
  stage = "hidden";
  await user.click(screen.getByRole("button", { name: "Refresh disclosure" }));
  await waitFor(() => {
    expect(screen.queryByRole("link", { name: "Cases" })).toBeNull();
  });
  expect(document.body).not.toHaveTextContent("CURRENT_FACT_CANARY");
  expect(caseRead).toHaveBeenCalledTimes(submitted);
  expect(screen.getByRole("heading", { name: "Case detail", level: 1 })).toBeVisible();
  expect(window.location.pathname).toBe(path);

  stage = "visible";
  await user.click(screen.getByRole("button", { name: "Refresh disclosure" }));
  expect(await visibleFact()).toBeVisible();
  expect(screen.getByRole("button", { name: "More actions" })).toBeVisible();
  const beforeRefusal = caseRead.mock.calls.length;
  stage = "denied";
  await user.click(screen.getByRole("button", { name: "Refresh disclosure" }));
  await waitFor(() => {
    expect(caseRead).toHaveBeenCalledTimes(beforeRefusal + 1);
  });
  expect(caseRead.mock.calls[beforeRefusal]?.[1]).toEqual({
    target: { kind: "ID", caseId: current.subject.caseId },
  });
  expect(caseRead.mock.results[beforeRefusal]?.value).toBe(refusal.promise);
  expect(window.location.pathname).toBe(path);
  await act(async () => {
    refusal.finish(outcome({ representation: "HUMAN", outcome: unavailable }));
    await refusal.promise;
  });
  expect(await screen.findByRole("alert")).toHaveTextContent(
    "This item does not exist, or you do not have access to it.",
  );
  expect(window.location.pathname).toBe(path);
  expect(
    screen.getByRole("heading", {
      name: (_name, element) => element.id === "case-detail-title",
      level: 1,
    }),
  ).toBeVisible();
  expect(document.body).not.toHaveTextContent("CURRENT_FACT_CANARY");
  expect(document.querySelector('.record-view [data-entry="policyNumber"]')).toBeNull();
  expect(screen.queryByRole("button", { name: "More actions" })).toBeNull();
});

it.each(["NO_ROLES", "DISABLED"] as const)(
  "keeps an uncertain operation from resuming a private draft after %s",
  async (kind) => {
    const active = contextFor(
      ["CASES", "PEOPLE", "OPERATIONS"],
      peopleTasks,
      "https://issuer.example/",
    );
    if (
      active.kind !== "outcome" ||
      active.value.outcome.kind !== "SUCCEEDED" ||
      active.value.outcome.document.subject.kind !== "REQUESTER" ||
      active.value.outcome.document.subject.state !== "ACTIVE"
    ) {
      throw new Error("Expected active requester fixture.");
    }
    const self = active.value.outcome.document.subject;
    const inactive: RequesterDocument = {
      screen: {
        regions: [
          {
            role: "IDENTITY",
            titleId: kind === "DISABLED" ? "label.accessDisabled" : "label.accessPending",
            content: { kind: "ENTRIES", entries: [] },
          },
        ],
      },
      subject: {
        kind: "REQUESTER",
        state: kind,
        authorityVersion: null,
        installationId: kind === "NO_ROLES" ? self.installationId : null,
        actorId: self.actorId,
      },
      actions: [],
      links: [],
      history: null,
      nextCursor: null,
      basis: { kind: "UNAVAILABLE" },
      disclosure: "CURRENT",
    };
    mockEndpoint("context")
      .mockResolvedValueOnce(active)
      .mockResolvedValueOnce(
        outcome({
          ...humanReadReply("context", inactive),
        }),
      )
      .mockResolvedValue(active);
    peopleReads();
    peoplePreview();
    const execute = vi.spyOn(service, "execute").mockResolvedValue({
      kind: "deliveryFailure",
      notice: { kind: "local", reason: "unreachable" },
      dispatched: true,
    });
    const user = userEvent.setup();
    let refresh: () => void = () => {
      throw new Error("Refresh driver not mounted");
    };
    render(
      <>
        <Dashboard />
        <DisclosureRefreshDriver
          capture={(invalidate) => {
            refresh = invalidate;
          }}
        />
      </>,
    );
    await beginUnknownPeople(user);
    await act(() => Promise.resolve().then(refresh));
    await screen.findByRole("heading", {
      name: kind === "DISABLED" ? "This account is disabled" : "You don’t have access yet",
    });
    expect(screen.queryByRole("button", { name: "Send again" })).toBeNull();
    expect(execute).toHaveBeenCalledOnce();
    await user.click(screen.getByRole("button", { name: "Check access" }));
    await screen.findByRole("link", { name: "Accounts and access" });
    expect(screen.queryByRole("button", { name: "Send again" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Continue current request" })).toBeNull();
    expect(execute).toHaveBeenCalledOnce();
  },
);

it.each(["actor", "installation"] as const)(
  "does not retain a previous workspace for a NO_ROLES requester with a different %s",
  async (difference) => {
    const active = contextFor(
      ["CASES", "PEOPLE", "OPERATIONS"],
      peopleTasks,
      "https://issuer.example/",
    );
    if (
      active.kind !== "outcome" ||
      active.value.outcome.kind !== "SUCCEEDED" ||
      active.value.outcome.document.subject.kind !== "REQUESTER" ||
      active.value.outcome.document.subject.state !== "ACTIVE"
    ) {
      throw new Error("Expected active requester fixture.");
    }
    const source = active.value.outcome.document.subject;
    const requester: RequesterDocument = {
      screen: {
        regions: [
          {
            role: "IDENTITY",
            titleId: "label.accessPending",
            content: { kind: "ENTRIES", entries: [] },
          },
        ],
      },
      subject: {
        kind: "REQUESTER",
        state: "NO_ROLES",
        authorityVersion: null,
        installationId:
          difference === "installation"
            ? "90000000-0000-4000-8000-000000000099"
            : source.installationId,
        actorId: difference === "actor" ? "10000000-0000-4000-8000-000000000099" : source.actorId,
      },
      actions: [],
      links: [],
      history: null,
      nextCursor: null,
      basis: { kind: "UNAVAILABLE" },
      disclosure: "CURRENT",
    };
    mockEndpoint("context")
      .mockResolvedValueOnce(active)
      .mockResolvedValueOnce(
        outcome({
          ...humanReadReply("context", requester),
        }),
      )
      .mockResolvedValue(active);
    peopleReads();
    peoplePreview();
    const execute = vi.spyOn(service, "execute").mockResolvedValue({
      kind: "deliveryFailure",
      notice: { kind: "local", reason: "unreachable" },
      dispatched: true,
    });
    const user = userEvent.setup();
    let refresh: () => void = () => {
      throw new Error("Refresh driver not mounted");
    };
    render(
      <>
        <Dashboard />
        <DisclosureRefreshDriver
          capture={(invalidate) => {
            refresh = invalidate;
          }}
        />
      </>,
    );
    await beginUnknownPeople(user);
    await act(() => Promise.resolve().then(refresh));
    await screen.findByRole("heading", { name: "You don’t have access yet" });
    expect(document.querySelector(".workspace-shell")).toBeNull();
    expect(execute).toHaveBeenCalledOnce();
    await user.click(screen.getByRole("button", { name: "Check access" }));
    await screen.findByRole("heading", { name: "Accounts and access", level: 1 });
    expect(screen.queryByRole("button", { name: "Send again" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Continue current request" })).toBeNull();
    expect(execute).toHaveBeenCalledOnce();
  },
);

const caseWithInlineNotes = () =>
  caseDocumentInput(
    {
      subject: { ...caseSubject, caseId: current.subject.caseId },
      actions: [
        operationAffordance("note.add", {
          kind: "NOTE",
          target: { kind: "ID", caseId: current.subject.caseId },
        }),
      ],
      history: "NONE",
    },
    {
      regions: [
        ...caseIdentityScreen.regions,
        {
          role: "NOTES",
          titleId: "section.notes.label",
          content: {
            kind: "TABLE",
            columns: [
              {
                key: "noteText",
                labelId: "field.noteText.label",
                prominence: "PRIMARY",
                joins: null,
                isMoney: false,
              },
            ],
            rows: [
              { key: "server-note", values: [{ kind: "NARRATIVE", value: "SERVER_NOTE_CANARY" }] },
            ],
          },
        },
      ],
    },
  );
it("retains exact inline notes through full Dashboard context loading and a replaced case disclosure", async () => {
  const initial = contextFor(["CASES", "OPERATIONS"], ["case.open"]);
  const delayed = deferred<ApiResult<ServiceResponse<"context">>>();
  const metadata = mockEndpoint("context")
    .mockResolvedValueOnce(initial)
    .mockReturnValueOnce(delayed.promise)
    .mockResolvedValue(initial);
  const visible = caseWithInlineNotes();
  const reads = mockEndpoint("case.get").mockResolvedValue(
    outcome(humanReadReply("case.get", visible)),
  );
  const user = userEvent.setup();
  navigate(referencePath("CC-55KW-SSJ4-8HMS-G1BH-73"), true);
  render(
    <>
      <Dashboard />
      <RefreshDisclosure />
    </>,
  );
  await screen.findByText("SERVER_NOTE_CANARY");
  const composer = await screen.findByRole("textbox", { name: "Note" });
  await user.type(composer, "Retained exact{Enter}ثانٍ");
  await user.click(screen.getByRole("button", { name: "Refresh disclosure" }));
  await waitFor(() => {
    expect(metadata).toHaveBeenCalledTimes(2);
  });
  expect(screen.getByRole("textbox", { name: "Note" })).toBe(composer);
  expect(document.body).not.toHaveTextContent("SERVER_NOTE_CANARY");
  expect(screen.getByRole("button", { name: "Add note" })).toBeDisabled();
  composer.focus();
  await user.keyboard(" continued");
  await act(async () => {
    delayed.finish(initial);
    await delayed.promise;
  });
  expect(await screen.findByRole("textbox", { name: "Note" })).toBe(composer);
  expect(composer).toHaveFocus();
  expect(composer).toHaveValue("Retained exact\nثانٍ continued");
  await waitFor(() => {
    expect(reads.mock.calls.length).toBeGreaterThan(1);
  });
});

it("keeps the recorded note ID available during scoped case refresh and subsequent denial", async () => {
  const initial = contextFor(["CASES", "OPERATIONS"], ["case.open"]);
  const deferredContext = deferred<ApiResult<ServiceResponse<"context">>>();
  const metadata = mockEndpoint("context")
    .mockResolvedValueOnce(initial)
    .mockReturnValue(deferredContext.promise);
  const visible = caseWithInlineNotes();
  const note = visible.actions[0]!;
  const deferredCase = deferred<ApiResult<ServiceResponse<"case.get">>>();
  const revalidated = vi.fn();
  const submitted: string[] = [];
  mockEndpoint("case.get").mockImplementation(() => {
    if (submitted.length > 0) {
      revalidated();
      return deferredCase.promise;
    }
    return Promise.resolve(outcome(humanReadReply("case.get", visible)));
  });
  mockEndpoint("case.timeline").mockResolvedValue(
    outcome(humanReadReply("case.timeline", timelineDocument())),
  );
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof fetch>().mockImplementation((url, options) => {
      const endpoint = requestAddress(url);
      if (!endpoint.endsWith("operation.preview") && !endpoint.endsWith("operation.execute")) {
        return Promise.resolve(
          Response.json(
            { hostFailure: { code: "RUNTIME_STOPPING", phase: "NOT_STARTED" } },
            { status: 503 },
          ),
        );
      }
      const request = operationRequest(options?.body);
      let response: unknown;
      if (endpoint.endsWith("operation.preview")) {
        response = {
          kind: "REVIEWED",
          review: withReviewContext(
            {
              presentation: { changes: [] },
              document: {
                screen: { regions: [] },
                subject: {
                  kind: "REVIEW",
                  confirmation: { kind: "ACKNOWLEDGEMENT" },
                  consequence: "ROUTINE",
                },
                actions: [note],
                links: [],
                history: null,
                nextCursor: null,
                basis: visible.basis,
                disclosure: "CURRENT",
              },
            },
            request,
          ),
        };
      } else {
        submitted.push(request.operationId);
        response = { kind: "RECEIPT_UNAVAILABLE" };
      }
      return Promise.resolve(
        Response.json({
          representation: "HUMAN",
          operationId: request.operationId,
          outcome: response,
        }),
      );
    }),
  );
  try {
    navigate(casePath(current.subject.caseId), true);
    render(<Dashboard />);
    const user = userEvent.setup();
    const composer = await screen.findByRole("textbox", { name: "Note" });
    await user.type(composer, "A note recorded without a disclosed receipt");
    await user.click(screen.getByRole("button", { name: "Add note" }));
    await waitFor(() => {
      expect(revalidated).toHaveBeenCalledTimes(1);
    });
    expect(
      await screen.findByText(/look up the operation using its original operation ID/iu),
    ).toBeVisible();
    expect(metadata).toHaveBeenCalledTimes(1);
    expect(screen.getByText(submitted[0]!)).toBeVisible();
    expect(screen.getByRole("button", { name: /copy operation id/iu })).toBeVisible();
    await act(async () => {
      deferredCase.finish(outcome({ representation: "HUMAN", outcome: unavailable }));
      await deferredCase.promise;
    });
    expect(screen.getByText(submitted[0]!)).toBeVisible();
    expect(screen.getByRole("button", { name: /copy operation id/iu })).toBeVisible();
    expect(submitted).toHaveLength(1);
  } finally {
    deferredContext.finish(initial);
    deferredCase.finish(outcome(humanReadReply("case.get", visible)));
    vi.unstubAllGlobals();
  }
});
