import { busyBeforeDispatch } from "../../../support/service-ui.fixtures";
import { InsideDialog } from "../../../../src/ui/Dialog";
import { ScreenView } from "../../../../src/ui/ScreenView";
import type { HumanDocument } from "@contracts/client";
import { afterEach, expect, it, vi } from "vitest";
import {
  render,
  screen,
  waitFor,
  fireEvent,
  TestSession,
} from "../../../support/presentation-test-support";
import { useAcceptedOperation } from "../../../../src/hooks/useAcceptedOperation";
import { useEndpointCache } from "../../../../src/hooks/EndpointProvider";
import { RequesterContext } from "../../../../src/hooks/useRequesterContext";
import { activeRequester } from "../../../support/human-requester.fixtures";
import { ObservedReceipt } from "../../../../src/features/operation/ObservedReceipt";
const operationId = "00000000-0000-4000-8000-000000000777";
const document = (caption: string): HumanDocument => ({
  screen: {
    regions: [
      {
        role: "FACTS",
        content: {
          kind: "ENTRIES",
          entries: [
            {
              key: "outcome",
              labelId: "label.details",
              prominence: "PRIMARY",
              value: { kind: "TEXT", value: caption },
            },
          ],
        },
      },
    ],
  },
  subject: { kind: "RECEIPT", operationId: "10000000-0000-7000-8000-000000000001" },
  actions: [],
  links: [],
  history: null,
  nextCursor: null,
  basis: {
    kind: "SNAPSHOT",
    observation: {
      observedAt: "2026-11-09T12:00:00.000000Z",
      businessDate: "2026-11-09",
      timeZone: "Etc/UTC",
    },
  },
  disclosure: "CURRENT",
});
const response = (caption: string) =>
  new Response(
    JSON.stringify({
      representation: "HUMAN",
      operationId,
      outcome: { kind: "ACCEPTED", byRequester: true, document: document(caption) },
    }),
    { status: 200, headers: { "Content-Type": "application/json" } },
  );
const withDetails = (caption: string) => {
  const receipt = document(caption);
  const technical: HumanDocument["screen"]["regions"][number] = {
    role: "DETAILS",
    content: {
      kind: "ENTRIES",
      entries: [
        {
          key: "operationId",
          labelId: "label.details",
          prominence: "DETAIL",
          value: { kind: "TEXT", value: `${caption} details` },
        },
      ],
    },
  };
  return new Response(
    JSON.stringify({
      representation: "HUMAN",
      operationId,
      outcome: {
        kind: "ACCEPTED",
        byRequester: true,
        document: { ...receipt, screen: { regions: [...receipt.screen.regions, technical] } },
      },
    }),
    { status: 200, headers: { "Content-Type": "application/json" } },
  );
};
const Feedback = () => {
  const accepted = useAcceptedOperation();
  const cache = useEndpointCache();
  return (
    <>
      <button
        onClick={() => {
          accepted.accept(operationId);
        }}
      >
        Retain accepted identity
      </button>
      <button onClick={() => cache?.invalidate()}>Invalidate observations</button>
      {accepted.operationId === null ? null : (
        <ObservedReceipt key={accepted.operationId} operationId={accepted.operationId} />
      )}
    </>
  );
};
const workspace = (
  actorId: string | null = activeRequester.subject.actorId,
  credential = "owner-a",
  epoch = 0,
) => (
  <TestSession credential={credential} epoch={epoch}>
    <RequesterContext
      value={
        actorId === null
          ? null
          : { ...activeRequester, subject: { ...activeRequester.subject, actorId } }
      }
    >
      <Feedback />
    </RequesterContext>
  </TestSession>
);
afterEach(() => vi.unstubAllGlobals());
it("masks invalidated receipts immediately and publishes only the current operation observation", async () => {
  let finish: ((value: Response) => void) | undefined;
  const fetch = vi
    .fn<typeof globalThis.fetch>()
    .mockResolvedValueOnce(response("Original private receipt"))
    .mockImplementationOnce(
      () =>
        new Promise<Response>((resolve) => {
          finish = resolve;
        }),
    );
  vi.stubGlobal("fetch", fetch);
  render(workspace());
  fireEvent.click(screen.getByRole("button", { name: "Retain accepted identity" }));
  expect(await screen.findByText("Original private receipt")).toBeVisible();
  fireEvent.click(screen.getByRole("button", { name: "Invalidate observations" }));
  expect(screen.queryByText("Original private receipt")).toBeNull();
  await waitFor(() => {
    expect(finish).toBeDefined();
  });
  finish!(response("Current authorized receipt"));
  expect(await screen.findByText("Current authorized receipt")).toBeVisible();
  expect(fetch).toHaveBeenCalledTimes(2);
});
it("does not carry retained receipt identity into another verified actor or credential", async () => {
  const fetch = vi
    .fn<typeof globalThis.fetch>()
    .mockResolvedValue(response("Owner private receipt"));
  vi.stubGlobal("fetch", fetch);
  const view = render(workspace());
  fireEvent.click(screen.getByRole("button", { name: "Retain accepted identity" }));
  expect(await screen.findByText("Owner private receipt")).toBeVisible();
  view.rerender(workspace("00000000-0000-4000-8000-000000000888"));
  expect(screen.queryByText("Owner private receipt")).toBeNull();
  expect(fetch).toHaveBeenCalledTimes(1);
  view.rerender(workspace());
  expect(screen.queryByText("Owner private receipt")).toBeNull();
  expect(fetch).toHaveBeenCalledTimes(1);
  view.rerender(workspace(activeRequester.subject.actorId, "owner-b", 1));
  expect(screen.queryByText("Owner private receipt")).toBeNull();
  expect(fetch).toHaveBeenCalledTimes(1);
});

it("masks feedback during requester revalidation and reads it again for the same verified owner", async () => {
  const fetch = vi
    .fn<typeof globalThis.fetch>()
    .mockResolvedValueOnce(response("Initially verified receipt"))
    .mockResolvedValueOnce(response("Reverified receipt"));
  vi.stubGlobal("fetch", fetch);
  const view = render(workspace());
  fireEvent.click(screen.getByRole("button", { name: "Retain accepted identity" }));
  expect(await screen.findByText("Initially verified receipt")).toBeVisible();
  view.rerender(workspace(null));
  expect(screen.queryByText("Initially verified receipt")).toBeNull();
  expect(fetch).toHaveBeenCalledTimes(1);
  view.rerender(workspace());
  expect(await screen.findByText("Reverified receipt")).toBeVisible();
  expect(fetch).toHaveBeenCalledTimes(2);
});

it("keeps embedded receipt sections distinct from the current resource's landmarks", async () => {
  const receipt: HumanDocument = {
    ...document(""),
    screen: {
      regions: [
        {
          role: "PAYMENTS",
          titleId: "label.payments",
          content: { kind: "TABLE", columns: [], rows: [] },
        },
      ],
    },
  };
  vi.stubGlobal(
    "fetch",
    vi.fn().mockResolvedValue(
      new Response(
        JSON.stringify({
          representation: "HUMAN",
          operationId,
          outcome: { kind: "ACCEPTED", byRequester: true, document: receipt },
        }),
        { status: 200, headers: { "Content-Type": "application/json" } },
      ),
    ),
  );
  render(
    <>
      <ScreenView view={receipt.screen} />
      <ObservedReceipt operationId={operationId} />
    </>,
  );
  expect(await screen.findByRole("group", { name: "Payments" })).toBeVisible();
  expect(screen.getAllByRole("region", { name: "Payments" })).toHaveLength(1);
});

it("retries a rate-limited receipt read explicitly without resubmitting the recorded change", async () => {
  const fetch = vi
    .fn<typeof globalThis.fetch>()
    .mockResolvedValueOnce(busyBeforeDispatch())
    .mockResolvedValueOnce(busyBeforeDispatch())
    .mockResolvedValueOnce(response("Observed after explicit retry"));
  vi.stubGlobal("fetch", fetch);
  render(<ObservedReceipt operationId={operationId} />);
  const retry = await screen.findByRole("button", { name: "Try again" });
  expect(fetch).toHaveBeenCalledTimes(2);
  fireEvent.click(retry);
  expect(await screen.findByText("Observed after explicit retry")).toBeVisible();
  expect(fetch).toHaveBeenCalledTimes(3);
  for (const [url, init] of fetch.mock.calls) {
    expect(url).toBe("/api/operation.get");
    if (typeof init?.body !== "string") {
      throw new Error("Expected a JSON lookup request.");
    }
    expect(JSON.parse(init.body)).toMatchObject({ operationId });
  }
});

const identity = () =>
  screen.getByText(
    (_, element) => element?.tagName === "BDI" && element.textContent === operationId,
  );
it.each([
  { place: "a dialog", inDialog: true },
  { place: "the page", inDialog: false },
])(
  "keeps opened technical details open in $place when answers arrive and leave",
  async ({ inDialog }) => {
    const replies: ((value: Response) => void)[] = [];
    vi.stubGlobal(
      "fetch",
      vi.fn(
        () =>
          new Promise<Response>((resolve) => {
            replies.push(resolve);
          }),
      ),
    );
    render(
      <InsideDialog value={inDialog ? { current: new Set() } : null}>{workspace()}</InsideDialog>,
    );
    const invalidate = screen.getByText("Invalidate observations");
    fireEvent.click(screen.getByText("Retain accepted identity"));
    const opener = screen.getByText("Technical details");
    if (inDialog) {
      opener.closest("details")!.open = true;
    } else {
      fireEvent.click(opener);
    }
    expect(identity()).toBeVisible();
    await waitFor(() => {
      expect(replies).toHaveLength(1);
    });
    replies[0]!(withDetails("First"));
    expect(await screen.findByText("First details")).toBeVisible();
    fireEvent.click(invalidate);
    expect(screen.queryByText("First details")).toBeNull();
    expect(identity()).toBeVisible();
    await waitFor(() => {
      expect(replies).toHaveLength(2);
    });
    replies[1]!(withDetails("Second"));
    expect(await screen.findByText("Second details")).toBeVisible();
  },
);
