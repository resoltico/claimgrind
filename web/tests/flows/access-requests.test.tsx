import {
  isEndpointResponse,
  type Principal,
  type Affordance,
  type RegionRow,
} from "@contracts/client";
import { operationAffordance } from "../support/affordances.fixtures";
import { humanReadReply } from "../support/human-read-reply.fixtures";
import { act, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";

import { AccessRequests } from "../../src/features/people/AccessRequests";
import { useEndpointCache } from "../../src/hooks/EndpointProvider";
import { SessionContext } from "../../src/session/SessionContext";
import type { SessionState } from "../../src/session/useSession";
import { leaseClock } from "../support/lease-clock";
import { mockEndpoint } from "../support/endpoint-mocks";
import { render, screen, waitFor, TestSession } from "../support/presentation-test-support";
import { workBasis } from "../support/inputs";
import type { ApiResult, ServiceResponse } from "../../src/api/service";
type RequestFixture = {
  key: string;
  principal: Principal;
  profileSeed: { displayName: string; contact: string | null };
  row: RegionRow;
};
const request: RequestFixture = {
  key: "0",
  principal: { kind: "SERVICE", issuer: "https://issuer.example/", subject: "shared-subject" },
  profileSeed: { displayName: "Unverified hint", contact: "hint@example.test" },
  row: {
    key: "0",
    values: [
      { kind: "TEXT", value: "Unverified hint" },
      { kind: "TEXT", value: "hint@example.test" },
      { kind: "CODE", vocabulary: "principalKind", token: "SERVICE" },
      { kind: "INSTANT", value: "2026-11-01T10:00:00.000000Z" },
      { kind: "INSTANT", value: "2026-11-02T12:00:00.000000Z" },
    ],
  },
};
const succeeded = (
  items: ReadonlyArray<RequestFixture>,
  nextCursor: string | null = null,
): ApiResult<ServiceResponse<"people.requests">> => ({
  kind: "outcome",
  status: 200,
  value: humanReadReply("people.requests", {
    screen: {
      regions: [
        {
          role: "RESULTS",
          content: {
            kind: "TABLE",
            columns: [
              {
                key: "name",
                labelId: "label.requestedName",
                prominence: "PRIMARY",
                joins: null,
                isMoney: false,
              },
              {
                key: "email",
                labelId: "field.profile.contact.label",
                prominence: "PRIMARY",
                joins: null,
                isMoney: false,
              },
              {
                key: "kind",
                labelId: "field.principal.kind.label",
                prominence: "SECONDARY",
                joins: null,
                isMoney: false,
              },
              {
                key: "first",
                labelId: "label.firstSeen",
                prominence: "SECONDARY",
                joins: null,
                isMoney: false,
              },
              {
                key: "last",
                labelId: "label.lastSeen",
                prominence: "SECONDARY",
                joins: null,
                isMoney: false,
              },
            ],
            rows: items.map((item) => ({
              ...item.row,
              actions: [
                operationAffordance(
                  "people.admit",
                  { kind: "PEOPLE", expectedRevision: 0 },
                  {
                    "input:principal.kind": item.principal.kind,
                    "input:principal.issuer": item.principal.issuer,
                    "input:principal.subject": item.principal.subject,
                    "input:profile.displayName": item.profileSeed.displayName,
                    "input:profile.contact": item.profileSeed.contact,
                  },
                  ["input:profile.displayName", "input:profile.contact", "input:grants"],
                ),
                {
                  task: "people.requests.dismiss",
                  labelId: "endpoint.people.requests.dismiss.label",
                  binding: {
                    kind: "COMMAND",
                    request: {
                      command: "people.requests.dismiss",
                      "input:principal.kind": item.principal.kind,
                      "input:principal.issuer": item.principal.issuer,
                      "input:principal.subject": item.principal.subject,
                    },
                  },
                  seeds: {},
                  editable: [],
                  choices: {},

                  blocked: null,
                } satisfies Affordance,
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
const setup = (available = true, busy = false) => {
  const onAdmit = vi.fn();
  const onDisclosureRefused = vi.fn();
  const props = { available, busy, onAdmit, onDisclosureRefused };
  const view = render(<AccessRequests {...props} />);
  return { ...view, props, onAdmit, onDisclosureRefused };
};
it("admits the maximum outer Access Requests continuation and refuses one over", () => {
  const admits = (length: number) => {
    const reply = succeeded([], "A".repeat(length));
    return reply.kind === "outcome" && isEndpointResponse("people.requests", reply.value);
  };
  expect(admits(32_768)).toBe(true);
  expect(admits(32_769)).toBe(false);
});

it("never reads requests without the supplied disclosure gate", async () => {
  const read = mockEndpoint("people.requests");
  setup(false);
  await act(() => Promise.resolve());
  expect(read).not.toHaveBeenCalled();
  expect(screen.queryByRole("heading", { name: "Access requests" })).toBeNull();
});
it("pages with the actual cursor and binds admission to the exact principal and hints", async () => {
  const read = mockEndpoint("people.requests");
  read.mockResolvedValueOnce(succeeded([request], "next-request-page"));
  read.mockResolvedValueOnce(
    succeeded([{ ...request, principal: { ...request.principal, kind: "HUMAN" } }]),
  );
  const { onAdmit } = setup();
  await screen.findByText("Unverified hint");
  expect(screen.getByText("Name hint", { selector: "dt" })).toBeVisible();
  expect(onAdmit).not.toHaveBeenCalled();
  const user = userEvent.setup();
  await user.click(screen.getByRole("button", { name: "Load more" }));
  await waitFor(() => {
    expect(screen.getAllByText("Unverified hint")).toHaveLength(2);
  });
  expect(read.mock.calls.map((call) => call[1])).toEqual([
    { limit: 50 },
    { limit: 50, cursor: "next-request-page" },
  ]);
  await user.click(screen.getAllByRole("button", { name: "Add from access request" })[0]!);
  expect(onAdmit).toHaveBeenCalledExactlyOnceWith(
    expect.objectContaining({
      task: "people.admit",
      binding: { kind: "PEOPLE", expectedRevision: 0 },
      seeds: {
        "input:principal.kind": "SERVICE",
        "input:principal.issuer": request.principal.issuer,
        "input:principal.subject": request.principal.subject,
        "input:profile.displayName": "Unverified hint",
        "input:profile.contact": "hint@example.test",
      },
    }),
  );
  onAdmit.mockClear();
  await user.click(screen.getAllByRole("button", { name: "Add from access request" })[1]!);
  expect(onAdmit).toHaveBeenCalledExactlyOnceWith(
    expect.objectContaining({
      task: "people.admit",
      seeds: {
        "input:principal.kind": "HUMAN",
        "input:principal.issuer": request.principal.issuer,
        "input:principal.subject": request.principal.subject,
        "input:profile.displayName": "Unverified hint",
        "input:profile.contact": "hint@example.test",
      },
    }),
  );
});
it("restarts access requests at page one when a refresh changes ordering", async () => {
  const read = mockEndpoint("people.requests");
  read.mockResolvedValueOnce(succeeded([request], "old-page"));
  read.mockResolvedValueOnce({
    kind: "outcome",
    status: 200,
    value: {
      representation: "HUMAN",
      outcome: {
        kind: "REJECTED",
        rejection: {
          kind: "REFUSED",
          advice: {
            action: "READ_CURRENT",
            message: { messageId: "diagnostic.TRAVERSAL_CHANGED", arguments: [] },
          },
        },
      },
    },
  });
  read.mockResolvedValueOnce(succeeded([]));
  setup();
  const user = userEvent.setup();

  await user.click(await screen.findByRole("button", { name: "Load more" }));
  expect(await screen.findByRole("alert")).toHaveTextContent("Start again from the first page");
  expect(screen.queryByRole("button", { name: "Load more" })).toBeNull();
  await user.click(screen.getByRole("button", { name: "Try again" }));
  await waitFor(() => {
    expect(read.mock.calls.map((call) => call[1])).toEqual([
      { limit: 50 },
      { limit: 50, cursor: "old-page" },
      { limit: 50 },
    ]);
  });
  expect(screen.queryByText("Unverified hint")).toBeNull();
});
it("requires dismiss confirmation and sends the actual principal kind, issuer and subject", async () => {
  mockEndpoint("people.requests").mockResolvedValue(succeeded([request]));
  const dismiss = mockEndpoint("people.requests.dismiss");
  dismiss.mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: {
      ...humanReadReply("people.requests.dismiss", {
        screen: {
          regions: [
            {
              role: "NOTICE",
              content: {
                kind: "NOTICE",
                notices: [{ messageId: "endpoint.people.requests.dismiss.done", tone: "INFO" }],
              },
            },
          ],
        },
        subject: { kind: "LIST" },
        actions: [],
        links: [],
        history: null,
        nextCursor: null,
        basis: { kind: "UNAVAILABLE" },
        disclosure: "NONE",
      }),
    },
  });
  setup();
  const user = userEvent.setup();
  await user.click(await screen.findByRole("button", { name: "Dismiss access request" }));
  let dialog = screen.getByRole("dialog", { name: "Dismiss access request" });
  expect(dismiss).not.toHaveBeenCalled();
  await user.click(within(dialog).getByRole("button", { name: "Close" }));
  expect(dismiss).not.toHaveBeenCalled();
  await user.click(screen.getByRole("button", { name: "Dismiss access request" }));
  dialog = screen.getByRole("dialog", { name: "Dismiss access request" });
  await user.click(within(dialog).getByRole("button", { name: "Dismiss access request" }));
  await screen.findByText("Access request dismissed.");
  expect(dismiss).toHaveBeenCalledExactlyOnceWith(
    "token",
    {
      "input:principal.kind": request.principal.kind,
      "input:principal.issuer": request.principal.issuer,
      "input:principal.subject": request.principal.subject,
    },
    expect.any(AbortSignal),
  );
});
it("keeps a retained people draft from being overwritten or dismissed", async () => {
  mockEndpoint("people.requests").mockResolvedValue(succeeded([request]));
  const { onAdmit } = setup(true, true);
  await screen.findByText("Unverified hint");
  expect(screen.getByRole("button", { name: "Add from access request" })).toBeDisabled();
  expect(screen.getByRole("button", { name: "Dismiss access request" })).toBeDisabled();
  expect(onAdmit).not.toHaveBeenCalled();
});
it("clears disclosed requests when availability is lost and ignores a late read", async () => {
  let resolve!: (result: ApiResult<ServiceResponse<"people.requests">>) => void;
  const read = mockEndpoint("people.requests").mockImplementation(
    () =>
      new Promise((done) => {
        resolve = done;
      }),
  );
  const { rerender, props } = setup();
  await waitFor(() => {
    expect(read).toHaveBeenCalledOnce();
  });
  rerender(<AccessRequests {...props} available={false} />);
  await act(async () => {
    resolve(succeeded([request]));
    await Promise.resolve();
  });
  expect(screen.queryByText("Unverified hint")).toBeNull();
});
it("aborts dismissal and forgets request hints on a session change", async () => {
  mockEndpoint("people.requests")
    .mockResolvedValueOnce(succeeded([request]))
    .mockResolvedValue(succeeded([]));
  let resolve!: (result: ApiResult<ServiceResponse<"people.requests.dismiss">>) => void;
  const dismiss = mockEndpoint("people.requests.dismiss").mockImplementation(
    () =>
      new Promise((done) => {
        resolve = done;
      }),
  );
  const props = { available: true, busy: false, onAdmit: vi.fn(), onDisclosureRefused: vi.fn() };
  const { rerender } = render(
    <TestSession credential="first-session">
      <AccessRequests {...props} />
    </TestSession>,
  );
  const user = userEvent.setup();
  await user.click(await screen.findByRole("button", { name: "Dismiss access request" }));
  await user.click(
    within(screen.getByRole("dialog")).getByRole("button", { name: "Dismiss access request" }),
  );
  rerender(
    <TestSession credential="other-session">
      <AccessRequests {...props} />
    </TestSession>,
  );
  expect(dismiss.mock.calls[0]?.[2]?.aborted).toBe(true);
  await act(async () => {
    resolve({
      kind: "outcome",
      status: 200,
      value: {
        ...humanReadReply("people.requests.dismiss", {
          screen: {
            regions: [
              {
                role: "NOTICE",
                content: {
                  kind: "NOTICE",
                  notices: [{ messageId: "endpoint.people.requests.dismiss.done", tone: "INFO" }],
                },
              },
            ],
          },
          subject: { kind: "LIST" },
          actions: [],
          links: [],
          history: null,
          nextCursor: null,
          basis: { kind: "UNAVAILABLE" },
          disclosure: "NONE",
        }),
      },
    });
    await Promise.resolve();
  });
  expect(screen.queryByText("Access request dismissed.")).toBeNull();
});
it("does not retry an uncertain dismissal or remove its row optimistically", async () => {
  mockEndpoint("people.requests").mockResolvedValue(succeeded([request]));
  const dismiss = mockEndpoint("people.requests.dismiss").mockResolvedValue({
    kind: "deliveryFailure",
    notice: { kind: "local", reason: "responseTimeout" },
    dispatched: true,
  });
  setup();
  const user = userEvent.setup();
  await user.click(await screen.findByRole("button", { name: "Dismiss access request" }));
  await user.click(
    within(screen.getByRole("dialog")).getByRole("button", { name: "Dismiss access request" }),
  );
  await waitFor(() => {
    expect(screen.queryByRole("dialog")).toBeNull();
  });
  expect(dismiss).toHaveBeenCalledOnce();
  expect(screen.getByText("Unverified hint")).toBeVisible();
  expect(screen.getByRole("alert")).toBeVisible();
});
it("clears requests immediately on a dismissal disclosure refusal", async () => {
  mockEndpoint("people.requests").mockResolvedValue(succeeded([request]));
  mockEndpoint("people.requests.dismiss").mockResolvedValue({
    kind: "hostFailure",
    status: 401,
    failure: { code: "SESSION_REJECTED", phase: "NOT_STARTED" },
  });
  const { onDisclosureRefused } = setup();
  const user = userEvent.setup();
  await user.click(await screen.findByRole("button", { name: "Dismiss access request" }));
  await user.click(
    within(screen.getByRole("dialog")).getByRole("button", { name: "Dismiss access request" }),
  );
  await waitFor(() => {
    expect(onDisclosureRefused).toHaveBeenCalledOnce();
  });
  expect(screen.queryByText("Unverified hint")).toBeNull();
});

it("clears an open dismissal dialog on a paging disclosure refusal before a parent update", async () => {
  let resolve!: (result: ApiResult<ServiceResponse<"people.requests">>) => void;
  const read = mockEndpoint("people.requests").mockResolvedValueOnce(succeeded([request], "next"));
  read.mockImplementationOnce(
    () =>
      new Promise((done) => {
        resolve = done;
      }),
  );
  const { onDisclosureRefused } = setup();
  const user = userEvent.setup();
  await user.click(await screen.findByRole("button", { name: "Load more" }));
  await user.click(screen.getByRole("button", { name: "Dismiss access request" }));
  expect(screen.getByRole("dialog")).toBeVisible();
  await act(async () => {
    resolve({
      kind: "hostFailure",
      status: 401,
      failure: { code: "SESSION_REJECTED", phase: "NOT_STARTED" },
    });
    await Promise.resolve();
  });
  await waitFor(() => {
    expect(onDisclosureRefused).toHaveBeenCalledOnce();
  });
  expect(screen.queryByRole("dialog")).toBeNull();
  expect(screen.queryByText("Unverified hint")).toBeNull();
});

it("reviews and dismisses the selected page-local request without reusing an earlier caption or principal", async () => {
  const later: RequestFixture = {
    ...request,
    // The key names the account, so another account never has the same one.
    key: "1",
    principal: { ...request.principal, kind: "HUMAN" },
    row: {
      ...request.row,
      key: "1",
      values: [{ kind: "TEXT", value: "LATER_REQUEST_CAPTION" }, ...request.row.values.slice(1)],
    },
  };
  mockEndpoint("people.requests")
    .mockResolvedValueOnce(succeeded([request], "next"))
    .mockResolvedValueOnce(succeeded([later]))
    .mockResolvedValueOnce(succeeded([]));
  const dismiss = mockEndpoint("people.requests.dismiss").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: humanReadReply("people.requests.dismiss", {
      screen: {
        regions: [
          {
            role: "NOTICE",
            content: {
              kind: "NOTICE",
              notices: [{ messageId: "endpoint.people.requests.dismiss.done", tone: "INFO" }],
            },
          },
        ],
      },
      subject: { kind: "LIST" },
      actions: [],
      links: [],
      history: null,
      nextCursor: null,
      basis: { kind: "UNAVAILABLE" },
      disclosure: "NONE",
    }),
  });
  setup();
  const user = userEvent.setup();
  await user.click(await screen.findByRole("button", { name: "Load more" }));
  await screen.findByText("LATER_REQUEST_CAPTION");
  await user.click(screen.getAllByRole("button", { name: "Dismiss access request" })[1]!);
  const dialog = screen.getByRole("dialog");
  expect(dialog).toHaveTextContent("LATER_REQUEST_CAPTION");
  expect(dialog).not.toHaveTextContent("Unverified hint");
  await user.click(within(dialog).getByRole("button", { name: "Dismiss access request" }));
  await waitFor(() => {
    expect(dismiss).toHaveBeenCalledOnce();
  });
  expect(dismiss.mock.calls[0]?.[1]).toEqual({
    "input:principal.kind": later.principal.kind,
    "input:principal.issuer": later.principal.issuer,
    "input:principal.subject": later.principal.subject,
  });
});

describe("the request chosen for dismissal", () => {
  const sessionRejected: ApiResult<ServiceResponse<"people.requests">> = {
    kind: "hostFailure",
    status: 401,
    failure: { code: "SESSION_REJECTED", phase: "NOT_STARTED" },
  };
  const other = (key: string): RequestFixture => ({
    ...request,
    key,
    principal: { ...request.principal, subject: `subject-${key}` },
    row: {
      ...request.row,
      key,
      values: [{ kind: "TEXT", value: `Request ${key}` }, ...request.row.values.slice(1)],
    },
  });
  /** Serves the listed pages, each by its cursor. A test may change them between two reads. */
  const servePages = (pages: RequestFixture[][]) =>
    mockEndpoint("people.requests").mockImplementation((_credential, { cursor }) => {
      const index = cursor === undefined || cursor === null ? 0 : Number(cursor);
      return Promise.resolve(
        succeeded(pages[index] ?? [], index + 1 < pages.length ? `${index + 1}` : null),
      );
    });
  const choose = async (
    read = mockEndpoint("people.requests").mockResolvedValue(succeeded([request])),
    pages = 1,
  ) => {
    let cache!: NonNullable<ReturnType<typeof useEndpointCache>>;
    const Cache = () => {
      cache = useEndpointCache()!;
      return null;
    };
    const page = (session: SessionState, available = true) => (
      <SessionContext
        value={{
          state: session,
          logout: () => Promise.resolve(),
          refresh: () => Promise.resolve(),
          refreshAfterTermination: vi.fn(),
        }}
      >
        <Cache />
        <AccessRequests
          available={available}
          busy={false}
          onAdmit={vi.fn()}
          onDisclosureRefused={vi.fn()}
        />
      </SessionContext>
    );
    const first: SessionState = { kind: "authenticated", token: "first", epoch: 0 };
    const { rerender } = render(page(first));
    for (let shown = 1; shown < pages; shown += 1) {
      await userEvent.click(await screen.findByRole("button", { name: "Load more" }));
    }
    await screen.findByText("Unverified hint");
    await userEvent.click(
      screen.getAllByRole("button", { name: "Dismiss access request" }).at(-1)!,
    );
    expect(screen.getByRole("dialog")).toHaveTextContent("Unverified hint");
    return {
      read,
      first,
      mask: () => {
        act(() => {
          cache.maskDisplay();
        });
        expect(document.body).not.toHaveTextContent("Unverified hint");
      },
      show: (session: SessionState, available = true) => {
        rerender(page(session, available));
      },
    };
  };
  const listed = () => screen.findByText("Unverified hint", { selector: "main *, section *" });

  it("is still chosen once a masked list is granted again", async () => {
    const { mask } = await choose();
    mask();
    await waitFor(() => {
      expect(screen.getByRole("dialog")).toHaveTextContent("Unverified hint");
    });
  });

  it("is found again on the second page after a mask", async () => {
    const pages = [[other("1")], [request], [other("2")]];
    const { mask } = await choose(servePages(pages), 2);
    mask();
    await waitFor(() => {
      expect(screen.getByRole("dialog")).toHaveTextContent("Unverified hint");
    });
    expect(screen.queryByText("This record has changed", { exact: false })).toBeNull();
  });

  it("is found again after newer requests moved it to the next page", async () => {
    const pages = [[other("1")], [request]];
    const { mask } = await choose(servePages(pages), 2);
    pages.unshift([other("3")]);
    mask();
    await waitFor(() => {
      expect(screen.getByRole("dialog")).toHaveTextContent("Unverified hint");
    });
  });

  it("counts as gone once the pages it could be on were read, and not before", async () => {
    const pages = [[other("1")], [request], [other("2")], [other("3")], [other("4")]];
    const { read, mask } = await choose(servePages(pages), 2);
    pages[1] = [other("5")];
    read.mockClear();
    mask();
    expect(screen.queryByText("This record has changed", { exact: false })).toBeNull();
    await screen.findByText("This record has changed", { exact: false });
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(read.mock.calls.map(([, { cursor }]) => cursor ?? null)).toEqual([null, "1", "2"]);
  });

  it("is forgotten after a refusal, even if the list is granted later", async () => {
    const { read, first, mask, show } = await choose();
    read.mockResolvedValueOnce(sessionRejected);
    const reads = read.mock.calls.length;
    mask();
    await waitFor(() => {
      expect(read.mock.calls.length).toBeGreaterThan(reads);
      expect(screen.queryByRole("dialog")).toBeNull();
    });
    // The page takes the section away after a refusal and puts it back once access is confirmed.
    show(first, false);
    show(first);
    await listed();
    expect(screen.queryByRole("dialog")).toBeNull();
  });

  it("is forgotten when another requester takes over", async () => {
    const { show } = await choose();
    show({ kind: "authenticated", token: "second", epoch: 1 });
    await listed();
    expect(screen.queryByRole("dialog")).toBeNull();
  });

  it("is forgotten at sign-out", async () => {
    const { first, show } = await choose();
    show({ kind: "anonymous", token: null, message: null, epoch: 1 });
    expect(screen.queryByRole("dialog")).toBeNull();
    show(first);
    await listed();
    expect(screen.queryByRole("dialog")).toBeNull();
  });
});

describe("the reason for a refused dismissal", () => {
  const registered = "This account is already registered.";
  const refuse = async () => {
    const read = mockEndpoint("people.requests").mockResolvedValue(succeeded([request]));
    mockEndpoint("people.requests.dismiss").mockResolvedValue({
      kind: "outcome",
      status: 200,
      value: {
        representation: "HUMAN",
        outcome: {
          kind: "REJECTED",
          rejection: {
            kind: "REFUSED",
            advice: {
              message: { messageId: "diagnostic.ACTOR_ALREADY_REGISTERED", arguments: [] },
              action: "REVIEW_LATEST",
            },
          },
        },
      },
    });
    let cache!: NonNullable<ReturnType<typeof useEndpointCache>>;
    const Cache = () => {
      cache = useEndpointCache()!;
      return null;
    };
    render(
      <>
        <Cache />
        <AccessRequests available busy={false} onAdmit={vi.fn()} onDisclosureRefused={vi.fn()} />
      </>,
    );
    await userEvent.click(await screen.findByRole("button", { name: "Dismiss access request" }));
    const dialog = screen.getByRole("dialog");
    await userEvent.click(within(dialog).getByRole("button", { name: "Dismiss access request" }));
    expect(await screen.findByText(registered)).toBeVisible();
    return {
      read,
      mask: () => {
        act(() => {
          cache.maskDisplay();
        });
        expect(screen.queryByText(registered)).toBeNull();
      },
    };
  };

  it("stays while the list is renewed, past the deadline of the reply", async () => {
    const clock = leaseClock();
    const { read } = await refuse();
    const renewed = async () => {
      const reads = read.mock.calls.length;
      clock.pass(12_500);
      await waitFor(
        () => {
          expect(read.mock.calls.length).toBeGreaterThan(reads);
        },
        { timeout: 4_000 },
      );
    };
    await renewed();
    await renewed();
    expect(screen.getByText(registered)).toBeVisible();
  });

  it("is hidden by a mask until the list is granted again", async () => {
    const { mask } = await refuse();
    mask();
    expect(await screen.findByText(registered)).toBeVisible();
  });

  it("does not return after a refused read", async () => {
    const { read, mask } = await refuse();
    read.mockResolvedValueOnce({
      kind: "hostFailure",
      status: 401,
      failure: { code: "SESSION_REJECTED", phase: "NOT_STARTED" },
    });
    mask();
    await waitFor(() => {
      expect(read).toHaveBeenCalledTimes(2);
    });
    await act(() => Promise.resolve());
    expect(screen.queryByText(registered)).toBeNull();
  });
});
