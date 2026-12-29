import userEvent from "@testing-library/user-event";
import { selectRowAction } from "../support/workspace-actions";
import { withRecommendation, operationAffordance } from "../support/affordances.fixtures";
import { installationActions, requesterLinks } from "../support/human-requester.fixtures";

import { humanReadReply } from "../support/human-read-reply.fixtures";
import {
  chooseAdmissionRole,
  closePersonDetails,
  DisclosureRefreshDriver,
} from "../support/people-dialog.fixtures";
import { workBasis } from "../support/inputs";
import { reviewConfirm, waitForReviewConfirm } from "../support/review-controls";
import { stubViewCounts } from "../support/dashboard-context.fixtures";
import { navigate } from "../../src/routing/navigation";
import { mockEndpoint, getEndpointMock } from "../support/endpoint-mocks";
import { peoplePreview, peopleAcceptance } from "../support/people-operation.fixtures";
import { act, fireEvent, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { render, screen } from "../support/presentation-test-support";
import { Dashboard } from "../../src/shell/Dashboard";
import { PeoplePanel } from "../../src/features/people/PeoplePanel";
import { PeopleGrants } from "../../src/features/people/PeopleGrants";
import { service, type ApiResult, type ServiceResponse } from "../../src/api/service";
import type { RegionRow } from "@contracts/client";
import { wireReply } from "../support/reply.fixtures";
beforeEach(() => {
  stubViewCounts();
});
const first = "10000000-0000-4000-8000-000000000001";
const second = "10000000-0000-4000-8000-000000000002";
const grants = (
  actorId: string,
  nextCursor: string | null = null,
  reference = `GRANT-${actorId}`,
  caseId = "20000000-0000-4000-8000-000000000001",
): ApiResult<ServiceResponse<"people.grants">> => ({
  kind: "outcome",
  status: 200,
  value: humanReadReply(
    "people.grants",
    withRecommendation(
      {
        screen: {
          regions: [
            {
              role: "ACCOUNT",
              content: {
                kind: "ENTRIES",
                entries: [
                  {
                    key: "actor",
                    labelId: "field.profile.displayName.label",
                    prominence: "PRIMARY",
                    value: {
                      kind: "ACTOR",
                      value: {
                        actorId,
                        displayName: { kind: "NAMED", value: `header-${actorId}` },
                        principalKind: "SERVICE",
                        availability: "DISABLED",
                      },
                    },
                  },
                  {
                    key: "state",
                    labelId: "label.accountState",
                    prominence: "PRIMARY",
                    value: { kind: "CODE", vocabulary: "accountState", token: "DISABLED" },
                  },
                ],
              },
            },
            {
              role: "ACCESS",
              content: {
                kind: "TABLE",
                columns: [
                  {
                    key: "role",
                    labelId: "field.role.label",
                    prominence: "PRIMARY",
                    joins: null,
                    isMoney: false,
                  },
                  {
                    key: "scope",
                    labelId: "field.caseReference.label",
                    prominence: "PRIMARY",
                    joins: null,
                    isMoney: false,
                  },
                  {
                    key: "at",
                    labelId: "label.recordedAt",
                    prominence: "SECONDARY",
                    joins: null,
                    isMoney: false,
                  },
                  {
                    key: "who",
                    labelId: "label.recordedBy",
                    prominence: "SECONDARY",
                    joins: null,
                    isMoney: false,
                  },
                ],
                rows: [
                  {
                    key: "grant-row",
                    link: { endpoint: "case.get", input: { target: { kind: "ID", caseId } } },
                    actions: [
                      operationAffordance(
                        "people.revoke",
                        { kind: "PEOPLE", actorId, expectedRevision: 1 },
                        {
                          "input:role": "CASE_READER",
                          "input:scope": "CASE",
                          "field:caseReference": reference,
                        },
                        [],
                      ),
                    ],
                    values: [
                      { kind: "CODE", vocabulary: "role", token: "CASE_READER" },
                      { kind: "REFERENCE", value: reference },
                      { kind: "INSTANT", value: "2026-11-04T12:00:00.000000Z" },
                      {
                        kind: "ACTOR",
                        value: {
                          actorId: "10000000-0000-4000-8000-000000000099",
                          displayName: { kind: "NAMED", value: "Grant recorder" },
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
        subject: { kind: "PERSON", actorId },
        actions: [
          operationAffordance(
            "people.grant",
            { kind: "PEOPLE", actorId, expectedRevision: 1 },
            {},
            undefined,
            {},
          ),
          operationAffordance(
            "people.revoke",
            { kind: "PEOPLE", actorId, expectedRevision: 1 },
            {},
            undefined,
            {},
          ),
          operationAffordance(
            "people.enable",
            { kind: "PEOPLE", actorId, expectedRevision: 1 },
            {},
            undefined,
            {},
          ),
        ],
        links: [],
        history: null,
        nextCursor,
        basis: { kind: "SNAPSHOT", observation: workBasis },
        disclosure: "CURRENT",
      },
      "people.grant",
    ),
  ),
});
const pending = <T,>() => {
  let finish: (value: T) => void = () => undefined;
  const promise = new Promise<T>((resolve) => {
    finish = resolve;
  });
  return { promise, finish };
};
const actorPage = (
  ids: string[],
  nextCursor: string | null = null,
  linksAllowed = true,
): ApiResult<ServiceResponse<"people.list">> => ({
  kind: "outcome",
  status: 200,
  value: humanReadReply("people.list", {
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
            rows: ids.map((actorId): RegionRow => ({
              key: actorId,
              ...(linksAllowed
                ? { link: { endpoint: "people.grants" as const, input: { actorId, limit: 20 } } }
                : {}),
              values: [
                {
                  kind: "ACTOR",
                  value: {
                    actorId,
                    displayName: { kind: "NAMED", value: `listed-${actorId}` },
                    principalKind: "SERVICE",
                    availability: "DISABLED",
                  },
                },
              ],
            })),
          },
        },
      ],
    },
    subject: { kind: "LIST" },
    actions: [],
    links: [],
    history: null,
    nextCursor,
    basis: { kind: "SNAPSHOT", observation: workBasis },
    disclosure: "CURRENT",
  }),
});
const focusedBack = closePersonDetails;

const reads = (offered = true) => {
  navigate("/people", true);
  const context = wireReply("context");
  if (
    context.outcome.kind !== "SUCCEEDED" ||
    context.outcome.document.subject.kind !== "REQUESTER" ||
    context.outcome.document.subject.state !== "ACTIVE"
  ) {
    throw new Error("Context fixture absent.");
  }
  mockEndpoint("context").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: {
      ...context,
      outcome: {
        kind: "SUCCEEDED",
        document: {
          ...context.outcome.document,
          actions: installationActions([
            "people.admit",
            "people.grant",
            "people.list",
            "people.grants",
          ]),
          links: requesterLinks(offered ? ["PEOPLE"] : [], [
            "people.admit",
            "people.grant",
            "people.list",
            "people.grants",
          ]),
        },
      },
    },
  });
  mockEndpoint("people.list").mockResolvedValue(actorPage([first, second], null, offered));
};
beforeEach(() => {
  peoplePreview();
});
afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});
it("loads no grants without explicit core-offered selection and discards a late prior target", async () => {
  reads();
  const old = pending<Awaited<ReturnType<typeof service.peopleGrants>>>();
  const request = mockEndpoint("people.grants")
    .mockImplementationOnce(() => old.promise)
    .mockResolvedValueOnce(grants(second));
  render(<PeoplePanel onLockChange={vi.fn()} />);
  const buttons = await screen.findAllByRole("link", { name: /listed-/u });
  expect(request).not.toHaveBeenCalled();
  fireEvent.click(buttons[0]!);
  await waitFor(() => {
    expect(request).toHaveBeenCalledTimes(1);
  });
  await closePersonDetails();
  fireEvent.click(buttons[1]!);
  await screen.findByText(`GRANT-${second}`);
  expect(request.mock.calls[0]?.[2]?.aborted).toBe(true);
  await act(() =>
    Promise.resolve().then(() => {
      old.finish(grants(first));
    }),
  );
  expect(screen.queryByText(`GRANT-${first}`)).toBeNull();
  expect(screen.getAllByText(`header-${second}`)[0]).toBeVisible();
  await waitFor(() => {
    expect(
      within(screen.getByRole("dialog", { name: `header-${second}` })).getByRole("heading", {
        name: `header-${second}`,
      }),
    ).toHaveFocus();
  });
});
it("uses the Core row link rather than inferring a destination from actor facts", async () => {
  reads(false);
  const request = mockEndpoint("people.grants");
  render(<PeoplePanel onLockChange={vi.fn()} />);
  await screen.findByText(`listed-${first}`);
  expect(screen.queryByRole("link", { name: /listed-/u })).toBeNull();
  expect(request).not.toHaveBeenCalled();
});
it("masks roles on a transient error and reloads the same page", async () => {
  const request = mockEndpoint("people.grants")
    .mockResolvedValueOnce(grants(first, "next"))
    .mockResolvedValueOnce({
      kind: "deliveryFailure",
      notice: { kind: "local", reason: "unreachable" },
    })
    .mockResolvedValueOnce(
      grants(first, null, "SECOND-PAGE", "20000000-0000-4000-8000-000000000002"),
    );
  render(<PeopleGrants actorId={first} onBack={vi.fn()} onDisclosureRefused={vi.fn()} />);
  fireEvent.click(await screen.findByRole("button", { name: "Next page" }));
  await screen.findByRole("alert");
  expect(screen.queryByText(`GRANT-${first}`)).not.toBeInTheDocument();
  fireEvent.click(screen.getByRole("button", { name: "Reload roles" }));
  await screen.findByText("SECOND-PAGE");
  expect(screen.getByText("Only some roles are shown.")).toBeVisible();
  expect(request.mock.calls.map((call) => call[1].cursor ?? null)).toEqual([null, "next", "next"]);
});

it("loads and clears the selected grant page without request-per-row reads", async () => {
  reads();
  const reload = pending<Awaited<ReturnType<typeof service.peopleGrants>>>();
  const request = mockEndpoint("people.grants")
    .mockResolvedValueOnce(grants(first, "next"))
    .mockResolvedValueOnce(grants(first, null, "SECOND", "20000000-0000-4000-8000-000000000002"))
    .mockImplementationOnce(() => reload.promise);
  render(<PeoplePanel onLockChange={vi.fn()} />);
  const actors = await screen.findAllByRole("link", { name: /listed-/u });
  expect(request).not.toHaveBeenCalled();
  fireEvent.click(actors[0]!);
  await screen.findByText("Only some roles are shown.");
  expect(document.querySelectorAll('[role="dialog"] .table-view tbody > tr')).toHaveLength(1);
  expect(request).toHaveBeenCalledTimes(1);
  fireEvent.click(screen.getByRole("button", { name: "Next page" }));
  await screen.findByText("SECOND");
  expect(document.querySelectorAll('[role="dialog"] .table-view tbody > tr')).toHaveLength(1);
  expect(request).toHaveBeenCalledTimes(2);
  fireEvent.click(screen.getByRole("button", { name: "Previous page" }));
  await waitFor(() => {
    expect(request).toHaveBeenCalledTimes(3);
  });
  expect(screen.getByText("SECOND")).toBeVisible();
  await act(() =>
    Promise.resolve().then(() => {
      reload.finish(grants(first));
    }),
  );
  await screen.findByText(`GRANT-${first}`);
  expect(document.querySelectorAll('[role="dialog"] .table-view tbody > tr')).toHaveLength(1);
  expect(screen.queryByText("SECOND")).toBeNull();
  expect(request).toHaveBeenCalledTimes(3);
  await closePersonDetails();
  expect(document.querySelector(".actor-grant-items")).toBeNull();
});

const refused = (kind: string): ApiResult<ServiceResponse<"people.grants">> =>
  kind === "access"
    ? {
        kind: "outcome",
        status: 200,
        value: {
          representation: "HUMAN",
          outcome: {
            kind: "REJECTED",
            rejection: {
              kind: "REFUSED",
              advice: {
                message: { messageId: "diagnostic.RESOURCE_UNAVAILABLE", arguments: [] },
                action: "ASK_FOR_ACCESS",
              },
            },
          },
        },
      }
    : {
        kind: "hostFailure",
        status: 401,
        failure: { code: "SESSION_REJECTED", phase: "NOT_STARTED" },
      };
it.each(["session", "access"])(
  "clears all selected disclosures on %s refusal while preserving exact uncertain mutation bytes",
  async (kind) => {
    reads();
    const late = pending<Awaited<ReturnType<typeof service.peopleGrants>>>();
    const grant = mockEndpoint("people.grants")
      .mockResolvedValueOnce(grants(first, "next"))
      .mockReturnValueOnce(late.promise);
    const execute = vi.spyOn(service, "execute").mockResolvedValue({
      kind: "deliveryFailure",
      notice: { kind: "local", reason: "unreachable" },
    });
    render(<PeoplePanel onLockChange={vi.fn()} />);
    fireEvent.click((await screen.findAllByRole("link", { name: /listed-/u }))[0]!);
    await screen.findByText(`GRANT-${first}`);
    fireEvent.click(screen.getByRole("button", { name: "Next page" }));
    fireEvent.click(screen.getByRole("button", { name: /^Grant role/u }));
    await chooseAdmissionRole();
    fireEvent.click(screen.getByRole("button", { name: "Review changes" }));
    await waitForReviewConfirm();
    fireEvent.click(reviewConfirm());
    await screen.findByRole("button", { name: "Send again" });
    const original = execute.mock.calls[0]?.[0];
    await act(() =>
      Promise.resolve().then(() => {
        late.finish(refused(kind));
      }),
    );
    await waitFor(() => {
      expect(getEndpointMock("people.list")).toHaveBeenCalledTimes(2);
    });
    expect(screen.queryByRole("dialog", { name: `header-${first}` })).toBeNull();
    expect(screen.queryByText(`GRANT-${first}`)).toBeNull();
    expect(grant).toHaveBeenCalledTimes(2);
    fireEvent.click(screen.getByRole("button", { name: "Continue current request" }));
    fireEvent.click(await screen.findByRole("button", { name: "Send again" }));
    await waitFor(() => {
      expect(execute).toHaveBeenCalledTimes(2);
    });
    expect(execute.mock.calls[1]?.[0]).toBe(original);
    expect(execute.mock.calls[1]?.[0].bytes).toBe(original?.bytes);
  },
);
it("ignores an in-flight grant page after an accepted people mutation resets selection", async () => {
  reads();
  const old = pending<Awaited<ReturnType<typeof service.peopleGrants>>>();
  const request = mockEndpoint("people.grants")
    .mockResolvedValueOnce(grants(first, "next"))
    .mockReturnValueOnce(old.promise);
  vi.spyOn(service, "execute").mockImplementation((prepared) =>
    Promise.resolve(peopleAcceptance(prepared)),
  );
  render(<PeoplePanel onLockChange={vi.fn()} />);
  fireEvent.click((await screen.findAllByRole("link", { name: /listed-/u }))[0]!);
  await screen.findByText(`GRANT-${first}`);
  fireEvent.click(screen.getByRole("button", { name: "Next page" }));
  fireEvent.click(screen.getByRole("button", { name: /^Grant role/u }));
  await chooseAdmissionRole();
  fireEvent.click(screen.getByRole("button", { name: "Review changes" }));
  await waitForReviewConfirm();
  fireEvent.click(reviewConfirm());
  await waitFor(() => {
    expect(getEndpointMock("people.list")).toHaveBeenCalledTimes(2);
  });
  expect(request.mock.calls[1]?.[2]?.aborted).toBe(true);
  await act(() =>
    Promise.resolve().then(() => {
      old.finish(grants(first));
    }),
  );
  expect(screen.queryByRole("dialog", { name: `header-${first}` })).toBeNull();
  expect(screen.queryByText(`GRANT-${first}`)).toBeNull();
  expect(request).toHaveBeenCalledTimes(2);
});

it("clears pending pagination on back and never restores it on late completion", async () => {
  reads();
  const late = pending<Awaited<ReturnType<typeof service.peopleGrants>>>();
  const request = mockEndpoint("people.grants")
    .mockResolvedValueOnce(grants(first, "next"))
    .mockReturnValueOnce(late.promise);
  render(<PeoplePanel onLockChange={vi.fn()} />);
  fireEvent.click((await screen.findAllByRole("link", { name: /listed-/u }))[0]!);
  fireEvent.click(await screen.findByRole("button", { name: "Next page" }));
  await closePersonDetails();
  expect(request.mock.calls[1]?.[2]?.aborted).toBe(true);
  await act(() =>
    Promise.resolve().then(() => {
      late.finish(grants(first));
    }),
  );
  expect(screen.queryByRole("heading", { name: `header-${first}` })).toBeNull();
  expect(screen.queryByText(`GRANT-${first}`)).toBeNull();
});

it("starts at the first grant page when the place in the list is refused", async () => {
  const request = mockEndpoint("people.grants")
    .mockResolvedValueOnce(grants(first, "old"))
    .mockResolvedValueOnce({
      kind: "outcome",
      status: 200,
      value: {
        representation: "HUMAN",
        outcome: {
          kind: "REJECTED",
          rejection: {
            kind: "REFUSED",
            advice: {
              message: { messageId: "diagnostic.INVALID_CURSOR", arguments: [] },
              action: "READ_CURRENT",
            },
          },
        },
      },
    })
    .mockResolvedValueOnce(grants(first));
  const onRefused = vi.fn();
  render(<PeopleGrants actorId={first} onBack={vi.fn()} onDisclosureRefused={onRefused} />);
  fireEvent.click(await screen.findByRole("button", { name: "Next page" }));
  await screen.findByText(/no longer valid. This is the first page/u);
  expect(screen.getByText(`GRANT-${first}`)).toBeVisible();
  expect(screen.queryByRole("alert")).toBeNull();
  expect(request).toHaveBeenCalledTimes(3);
  expect(request.mock.calls[2]?.[1].cursor ?? null).toBeNull();
  expect(onRefused).not.toHaveBeenCalled();
});

it("returns focus to the originating grant control when it is still present", async () => {
  reads();
  mockEndpoint("people.grants").mockResolvedValue(grants(first));
  render(<Dashboard />);
  const origin = (await screen.findAllByRole("link", { name: /listed-/u }))[0]!;
  fireEvent.click(origin);
  await screen.findByText(`GRANT-${first}`);
  await focusedBack();
  await waitFor(() => {
    expect(origin).toHaveFocus();
  });
});
it("focuses the stable actors heading during a pending reload and keeps it after the late page", async () => {
  reads();
  mockEndpoint("people.grants").mockResolvedValue(grants(first));
  const late = pending<Awaited<ReturnType<typeof service.peopleList>>>();
  let refresh: () => void = () => {
    throw new Error("Refresh driver not mounted");
  };
  render(
    <>
      <DisclosureRefreshDriver
        capture={(invalidate) => {
          refresh = invalidate;
        }}
      />
      <Dashboard />
    </>,
  );
  fireEvent.click((await screen.findAllByRole("link", { name: /listed-/u }))[0]!);
  await screen.findByText(`GRANT-${first}`);
  getEndpointMock("people.list").mockReturnValueOnce(late.promise);
  await act(() => Promise.resolve().then(refresh));
  expect(screen.queryByRole("link", { name: /listed-/u })).toBeNull();
  await focusedBack();
  const heading = screen.getByRole("heading", { name: "Accounts and access" });
  await waitFor(() => {
    expect(heading).toHaveFocus();
  });
  await act(() =>
    Promise.resolve().then(() => {
      late.finish(actorPage([first]));
    }),
  );
  await screen.findByRole("link", { name: /listed-/u });
  await waitFor(() => {
    expect(heading).toHaveFocus();
  });
});
it("focuses the actors heading when the origin is absent from its refreshed page", async () => {
  reads();
  getEndpointMock("people.list")
    .mockResolvedValueOnce(actorPage([first], "second"))
    .mockResolvedValueOnce(actorPage([second]))
    .mockResolvedValueOnce(actorPage([first]));
  mockEndpoint("people.grants").mockResolvedValue(grants(second));
  let refresh: () => void = () => {
    throw new Error("Refresh driver not mounted");
  };
  render(
    <>
      <DisclosureRefreshDriver
        capture={(invalidate) => {
          refresh = invalidate;
        }}
      />
      <Dashboard />
    </>,
  );
  fireEvent.click(await screen.findByRole("button", { name: "Next page" }));
  await screen.findByText(`listed-${second}`);
  fireEvent.click(screen.getByRole("link", { name: /listed-/u }));
  await screen.findByText(`GRANT-${second}`);
  await act(() => Promise.resolve().then(refresh));
  await screen.findByText(`listed-${first}`);
  expect(screen.queryByText(`listed-${second}`)).toBeNull();
  expect(getEndpointMock("people.list").mock.calls.at(-1)?.[1]).toMatchObject({ cursor: "second" });
  await focusedBack();
  await waitFor(() => {
    expect(screen.getByRole("heading", { name: "Accounts and access" })).toHaveFocus();
  });
});
it("keeps the search of the directory while access is checked again", async () => {
  reads();
  let refresh: () => void = () => {
    throw new Error("Refresh driver not mounted");
  };
  render(
    <>
      <DisclosureRefreshDriver
        capture={(invalidate) => {
          refresh = invalidate;
        }}
      />
      <Dashboard />
    </>,
  );
  await screen.findByText(`listed-${first}`);
  const search = () => document.querySelector<HTMLInputElement>("#people-search")!;
  fireEvent.change(search(), { target: { value: "synthetic" } });
  fireEvent.keyDown(search(), { key: "Enter" });
  await waitFor(() => {
    expect(getEndpointMock("people.list").mock.calls.at(-1)?.[1]).toMatchObject({
      text: "synthetic",
    });
  });
  const asked = getEndpointMock("people.list").mock.calls.length;
  await act(() => Promise.resolve().then(refresh));
  await waitFor(() => {
    expect(getEndpointMock("people.list").mock.calls.length).toBeGreaterThan(asked);
  });
  await screen.findByText(`listed-${first}`);
  expect(getEndpointMock("people.list").mock.calls.at(-1)?.[1]).toMatchObject({
    text: "synthetic",
  });
  expect(search()).toHaveValue("synthetic");
});
it("does not restore actor focus when global disclosure refusal removes the selected pane", async () => {
  reads();
  mockEndpoint("people.grants")
    .mockResolvedValueOnce(grants(first, "next"))
    .mockResolvedValueOnce(refused("session"));
  render(<PeoplePanel onLockChange={vi.fn()} />);
  fireEvent.click((await screen.findAllByRole("link", { name: /listed-/u }))[0]!);
  await screen.findByText(`GRANT-${first}`);
  screen.getAllByRole("button", { name: "Close" })[0]!.focus();
  const focus = vi.spyOn(HTMLElement.prototype, "focus");
  fireEvent.click(screen.getByRole("button", { name: "Next page" }));
  await waitFor(() => {
    expect(getEndpointMock("people.list")).toHaveBeenCalledTimes(2);
  });
  await screen.findByText(`listed-${first}`);
  expect(screen.queryByRole("heading", { name: `header-${first}` })).toBeNull();
  // Only the start of the roles was focused, when the next page was asked for.
  expect(focus).toHaveBeenCalledOnce();
  expect(document.body).toHaveFocus();
});
it("focuses the people route heading without restoring an actor after disclosure refusal", async () => {
  reads();
  mockEndpoint("people.grants")
    .mockResolvedValueOnce(grants(first, "next"))
    .mockResolvedValueOnce(refused("session"));
  render(<Dashboard />);
  const origin = (await screen.findAllByRole("link", { name: /listed-/u }))[0]!;
  fireEvent.click(origin);
  await screen.findByText(`GRANT-${first}`);
  screen.getAllByRole("button", { name: "Close" })[0]!.focus();
  const focus = vi.spyOn(HTMLElement.prototype, "focus");
  fireEvent.click(screen.getByRole("button", { name: "Next page" }));
  await waitFor(() => {
    expect(screen.queryByRole("heading", { name: `header-${first}` })).toBeNull();
    expect(screen.getByRole("heading", { name: "Accounts and access", level: 1 })).toHaveFocus();
  });
  expect(
    focus.mock.contexts.some((target) => target instanceof HTMLElement && target.id === origin.id),
  ).toBe(false);
  expect(origin).not.toHaveFocus();
});

it("binds a repeated page-local grant key to the selected page's case scope", async () => {
  mockEndpoint("people.grants")
    .mockResolvedValueOnce(grants(first, "next", "FIRST-SCOPE"))
    .mockResolvedValueOnce(
      grants(first, null, "SECOND-SCOPE", "20000000-0000-4000-8000-000000000002"),
    );
  const revoke = vi.fn();
  render(
    <PeopleGrants
      actorId={first}
      onBack={vi.fn()}
      onDisclosureRefused={vi.fn()}
      onRevoke={revoke}
    />,
  );
  fireEvent.click(await screen.findByRole("button", { name: "Next page" }));
  await screen.findByText("SECOND-SCOPE");
  await selectRowAction(
    userEvent.setup(),
    screen.getByRole("row", { name: /SECOND-SCOPE/u }),
    "Revoke role",
  );
  expect(revoke).toHaveBeenCalledExactlyOnceWith(
    expect.objectContaining({
      task: "people.revoke",
      binding: { kind: "PEOPLE", expectedRevision: 1, actorId: first },
      seeds: {
        "input:role": "CASE_READER",
        "input:scope": "CASE",
        "field:caseReference": "SECOND-SCOPE",
      },
      editable: [],
    }),
  );
});
