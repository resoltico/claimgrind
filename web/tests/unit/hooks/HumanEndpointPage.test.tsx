import { busyBeforeDispatch } from "../../support/service-ui.fixtures";
import { afterEach, expect, it, vi } from "vitest";
import { useCallback, useEffect } from "react";
import { act, waitFor } from "@testing-library/react";
import type { ApiResult, EndpointOutcome, ServiceResponse } from "../../../src/protocol/types";
import { localNotice } from "../../../src/protocol/notices";
import { readClocks, type PrivateView, type RefreshResult } from "../../../src/hooks/displayLease";
import { useEndpointCache } from "../../../src/hooks/EndpointProvider";
import { useEndpointPage } from "../../../src/hooks/useEndpointPage";
import { render, screen } from "../../support/presentation-test-support";

const basis = {
  kind: "SNAPSHOT",
  observation: {
    observedAt: "2026-11-09T12:00:00.000000Z",
    businessDate: "2026-11-09",
    timeZone: "Etc/UTC",
  },
} as const;
const reply = (
  caption: string,
  disclosure: "FULL" | "SUMMARY" = "FULL",
  nextCursor: string | null = null,
) => ({
  representation: "HUMAN",
  outcome: {
    kind: "SUCCEEDED",
    document: {
      screen: {
        regions: [
          {
            role: "ACTIVITY",
            content: {
              kind: "TABLE",
              columns: [
                {
                  key: "caption",
                  labelId: "label.details",
                  prominence: "PRIMARY",
                  joins: null,
                  isMoney: false,
                },
              ],
              rows:
                caption === ""
                  ? []
                  : [{ key: caption, values: [{ kind: "TEXT", value: caption }] }],
            },
          },
        ],
      },
      subject: { kind: "LIST" },
      actions: [],
      links: [],
      history: null,
      nextCursor,
      basis,
      disclosure,
    },
  },
});
const response = (value: unknown) =>
  new Response(JSON.stringify(value), {
    status: 200,
    headers: { "Content-Type": "application/json" },
  });
const select = (value: ServiceResponse<"case.timeline">) => {
  if (value.outcome.kind !== "SUCCEEDED" || value.outcome.document.basis.kind !== "SNAPSHOT") {
    return null;
  }
  const doc = value.outcome.document;
  return {
    items: doc.screen.regions.flatMap((region) =>
      region.content.kind === "TABLE" ? region.content.rows.map((row) => row.key) : [],
    ),
    nextCursor: doc.nextCursor,
    basis: value.outcome.document.basis.observation,
    screen: doc.screen,
    disclosure: doc.disclosure,
  };
};
type Page = NonNullable<ReturnType<typeof select>>;
let current: ReturnType<typeof useEndpointPage<"case.timeline", string, Page>> | undefined;
/** Another private view of the same page. */
const Neighbour = ({ refresh }: { refresh: () => Promise<RefreshResult> }) => {
  const cache = useEndpointCache();
  useEffect(() => {
    const sent = readClocks();
    const neighbour: PrivateView = {
      key: Symbol("neighbour"),
      leads: false,
      answer: () => ({ sent, facts: true }),
      refresh,
    };
    return cache?.registerView(neighbour);
  }, [cache, refresh]);
  return null;
};
const Harness = ({ actorId }: { actorId: string }) => {
  const input = useCallback(
    (cursor: string | null) => ({
      target: { kind: "ID" as const, caseId: actorId },
      limit: 50,
      ...(cursor === null ? {} : { cursor }),
    }),
    [actorId],
  );
  const page = useEndpointPage<"case.timeline", string, Page>("case.timeline", input, select);
  useEffect(() => {
    current = page;
  }, [page]);
  return (
    <>
      <output data-testid="items">{page.items.join(",")}</output>
      <output data-testid="error">{page.message?.kind ?? ""}</output>
      <output data-testid="refresh">{page.refreshFailed ? "failed" : ""}</output>
    </>
  );
};
afterEach(() => {
  vi.unstubAllGlobals();
  current = undefined;
});

it("replaces earlier permissive pages when a successful continuation tightens disclosure", async () => {
  const fetch = vi
    .fn<typeof globalThis.fetch>()
    .mockResolvedValueOnce(response(reply("old-full", "FULL", "next")))
    .mockResolvedValueOnce(response(reply("new-summary", "SUMMARY")));
  vi.stubGlobal("fetch", fetch);
  render(<Harness actorId="00000000-0000-4000-8000-000000000001" />);
  await screen.findByText("old-full");
  await act(() => current!.load("next"));
  expect(screen.getByTestId("items")).toHaveTextContent("new-summary");
  expect(screen.getByTestId("items")).not.toHaveTextContent("old-full");
  expect(current!.views).toHaveLength(1);
  expect(fetch.mock.calls[0]![1]?.headers).toMatchObject({ "ClaimGrind-Representation": "HUMAN" });
});

it("masks prior pages immediately on query identity change and ignores an old continuation", async () => {
  let complete: (value: Response) => void = () => {
    throw new Error("No pending request");
  };
  const fetch = vi
    .fn<typeof globalThis.fetch>()
    .mockResolvedValueOnce(response(reply("owner-a", "FULL", "next")))
    .mockImplementationOnce(
      () =>
        new Promise<Response>((resolve) => {
          complete = resolve;
        }),
    )
    .mockResolvedValueOnce(response(reply("owner-b", "SUMMARY")));
  vi.stubGlobal("fetch", fetch);
  const view = render(<Harness actorId="00000000-0000-4000-8000-000000000001" />);
  await screen.findByText("owner-a");
  let pending: Promise<void> = Promise.resolve();
  act(() => {
    pending = current!.load("next");
  });
  view.rerender(<Harness actorId="00000000-0000-4000-8000-000000000002" />);
  expect(screen.getByTestId("items")).not.toHaveTextContent("owner-a");
  await screen.findByText("owner-b");
  await act(async () => {
    complete(response(reply("late-a")));
    await pending;
  });
  expect(screen.getByTestId("items")).toHaveTextContent("owner-b");
  expect(screen.getByTestId("items")).not.toHaveTextContent("late-a");
});

it("publishes failure feedback for a new identity instead of retaining old pages or loading forever", async () => {
  const fetch = vi
    .fn<typeof globalThis.fetch>()
    .mockResolvedValueOnce(response(reply("owner-a")))
    .mockResolvedValueOnce(busyBeforeDispatch())
    .mockResolvedValueOnce(busyBeforeDispatch());
  vi.stubGlobal("fetch", fetch);
  const view = render(<Harness actorId="00000000-0000-4000-8000-000000000001" />);
  await screen.findByText("owner-a");
  view.rerender(<Harness actorId="00000000-0000-4000-8000-000000000002" />);
  await waitFor(() => {
    expect(screen.getByTestId("error")).toHaveTextContent("diagnostic");
    expect(current!.loading).toBe(false);
    expect(current!.views).toEqual([]);
  });
});

it("refreshes every loaded page in one step and keeps them while the server fails", async () => {
  const later = Promise.withResolvers<Response>();
  const fetch = vi
    .fn<typeof globalThis.fetch>()
    .mockResolvedValueOnce(response(reply("first", "FULL", "next")))
    .mockResolvedValueOnce(response(reply("second")))
    .mockResolvedValueOnce(response(reply("first again", "FULL", "newer")))
    .mockReturnValueOnce(later.promise)
    .mockRejectedValueOnce(new Error("offline"));
  vi.stubGlobal("fetch", fetch);
  render(<Harness actorId="00000000-0000-4000-8000-000000000001" />);
  await screen.findByText("first");
  await act(() => current!.load("next"));
  expect(screen.getByTestId("items")).toHaveTextContent("first,second");

  act(() => {
    current!.refresh();
  });
  await waitFor(() => {
    expect(fetch).toHaveBeenCalledTimes(4);
  });
  expect(screen.getByTestId("items")).toHaveTextContent(/^first,second$/u);
  expect(current!.loading).toBe(false);
  later.resolve(response(reply("second again")));
  await waitFor(() => {
    expect(screen.getByTestId("items")).toHaveTextContent("first again,second again");
  });

  act(() => {
    current!.refresh();
  });
  await waitFor(() => {
    expect(fetch).toHaveBeenCalledTimes(5);
  });
  await act(() => Promise.resolve());
  expect(screen.getByTestId("items")).toHaveTextContent("first again,second again");
  expect(screen.getByTestId("error")).toHaveTextContent("");
});

it.each([
  { own: "renewed", failed: "" },
  { own: "failed", failed: "failed" },
])(
  "reports a failed refresh for its own rows only: $own list, failing neighbour",
  async (sample) => {
    const lost: ApiResult<EndpointOutcome> = {
      kind: "deliveryFailure",
      notice: localNotice("incomplete"),
    };
    const refresh = vi.fn(() => Promise.resolve<RefreshResult>({ kind: "FAILED", reply: lost }));
    const fetch = vi
      .fn<typeof globalThis.fetch>()
      .mockResolvedValueOnce(response(reply("first")))
      .mockImplementationOnce(() =>
        sample.own === "renewed"
          ? Promise.resolve(response(reply("renewed")))
          : Promise.reject(new Error("Synthetic loss")),
      );
    vi.stubGlobal("fetch", fetch);
    render(
      <>
        <Harness actorId="00000000-0000-4000-8000-000000000001" />
        <Neighbour refresh={refresh} />
      </>,
    );
    await screen.findByText("first");
    await act(async () => {
      current!.refresh();
      await vi.waitFor(() => {
        expect(fetch).toHaveBeenCalledTimes(2);
        expect(refresh).toHaveBeenCalledOnce();
      });
    });
    await screen.findByText(sample.own === "renewed" ? "renewed" : "first");
    await waitFor(() => {
      expect(screen.getByTestId("refresh")).toHaveTextContent(sample.failed);
    });
    // Every reply has settled by now, so a later report would show too.
    await act(async () => {
      const settled = Promise.withResolvers<void>();
      setTimeout(settled.resolve, 20);
      await settled.promise;
    });
    expect(screen.getByTestId("refresh").textContent).toBe(sample.failed);
  },
);
