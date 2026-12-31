import { busyBeforeDispatch } from "../../support/service-ui.fixtures";
import { afterEach, expect, it, vi } from "vitest";
import { useCallback, useEffect, useLayoutEffect } from "react";
import { act, waitFor } from "@testing-library/react";
import type { ApiResult, EndpointOutcome, ServiceResponse } from "../../../src/protocol/types";
import { localNotice } from "../../../src/protocol/notices";
import { readClocks, type PrivateView, type RefreshResult } from "../../../src/hooks/displayLease";
import { useEndpointCache } from "../../../src/hooks/EndpointProvider";
import { useEndpointPage } from "../../../src/hooks/useEndpointPage";
import { navigate } from "../../../src/routing/navigation";
import { requestText } from "../../support/transport-response.fixtures";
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
let endpoints: NonNullable<ReturnType<typeof useEndpointCache>> | undefined;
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
    return cache?.views.register(neighbour);
  }, [cache, refresh]);
  return null;
};
/** What the page showed after each render, and whether the cache then counted it as answered. */
const rendered: { items: string; answered: boolean | undefined }[] = [];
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
  const provided = useEndpointCache();
  // Before the page is painted, so that a test never acts on the state before the one it sees.
  useLayoutEffect(() => {
    current = page;
    endpoints = provided ?? undefined;
  }, [page, provided]);
  useEffect(() => {
    rendered.push({ items: page.items.join(","), answered: provided?.isAnswered() });
  });
  return (
    <>
      <output data-testid="items">{page.items.join(",")}</output>
      <output data-testid="error">{page.message?.kind ?? ""}</output>
      <output data-testid="place">
        {`${page.moves.number}${page.moves.restarted ? " restarted" : ""}${page.moves.listChanged ? " changed" : ""}`}
      </output>
      <output data-testid="refresh">{page.refreshFailed ? "failed" : ""}</output>
    </>
  );
};
afterEach(() => {
  navigate("/cases");
  vi.unstubAllGlobals();
  current = undefined;
  endpoints = undefined;
});
/** Turns the page and waits until the one asked for is on screen. */
const turn = async (way: "next" | "previous" | "first", shows: string) => {
  act(() => {
    current!.moves[way]!();
  });
  await waitFor(() => {
    expect(screen.getByTestId("items").textContent).toBe(shows);
    expect(current!.loading).toBe(false);
  });
};
const caseA = "00000000-0000-4000-8000-000000000001";
const caseB = "00000000-0000-4000-8000-000000000002";
const refusedPlace = (code = "INVALID_CURSOR") => ({
  representation: "HUMAN",
  outcome: {
    kind: "REJECTED",
    rejection: {
      kind: "REFUSED",
      advice: {
        message: { messageId: `diagnostic.${code}`, arguments: [] },
        action: "READ_CURRENT",
      },
    },
  },
});
type Replies = Record<string, () => unknown>;
/** Serves each page by its cursor; the first one has the empty name. A test may change them. */
const serve = (pages: Replies) => {
  const cursors: string[] = [];
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof globalThis.fetch>((_url, init) => {
      const { cursor = "" } = JSON.parse(requestText(init?.body)) as { cursor?: string };
      cursors.push(cursor);
      return Promise.resolve(response(pages[cursor]!()));
    }),
  );
  return cursors;
};
const threePages = (): Replies => ({
  "": () => reply("one", "FULL", "b"),
  b: () => reply("two", "FULL", "c"),
  c: () => reply("three"),
});

it("replaces earlier permissive pages when a successful continuation tightens disclosure", async () => {
  const fetch = vi
    .fn<typeof globalThis.fetch>()
    .mockResolvedValueOnce(response(reply("old-full", "FULL", "next")))
    .mockResolvedValueOnce(response(reply("new-summary", "SUMMARY")));
  vi.stubGlobal("fetch", fetch);
  render(<Harness actorId="00000000-0000-4000-8000-000000000001" />);
  await screen.findByText("old-full");
  await turn("next", "new-summary");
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
  act(() => {
    current!.moves.next!();
  });
  view.rerender(<Harness actorId="00000000-0000-4000-8000-000000000002" />);
  expect(screen.getByTestId("items")).not.toHaveTextContent("owner-a");
  await screen.findByText("owner-b");
  await act(async () => {
    complete(response(reply("late-a")));
    await Promise.resolve();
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
    expect(current!.view).toBeNull();
  });
});

it("goes forwards and back one page at a time and keeps the page until the next one is there", async () => {
  const cursors = serve(threePages());
  render(<Harness actorId={caseA} />);
  await screen.findByText("one");
  expect(current!.moves.previous).toBeNull();
  await turn("next", "two");
  const later = Promise.withResolvers<Response>();
  vi.mocked(globalThis.fetch).mockReturnValueOnce(later.promise);
  act(() => {
    current!.moves.next!();
  });
  expect(current!.loading).toBe(true);
  expect(screen.getByTestId("items").textContent).toBe("two");
  later.resolve(response(reply("three")));
  await screen.findByText("three");
  expect(current!.moves.next).toBeNull();
  expect(current!.moves.number).toBe(3);
  await turn("previous", "two");
  await turn("previous", "one");
  expect(cursors).toEqual(["", "b", "b", ""]);
});

it("renews the page on screen only, stays there when rows moved, and keeps it while the server fails", async () => {
  const pages = threePages();
  const cursors = serve(pages);
  render(<Harness actorId={caseA} />);
  await screen.findByText("one");
  await turn("next", "two");
  cursors.length = 0;
  pages["b"] = () => reply("moved up", "FULL", "d");
  act(() => {
    current!.refresh();
  });
  await screen.findByText("moved up");
  expect(cursors).toEqual(["b"]);
  expect(screen.getByTestId("place").textContent).toBe("2");
  vi.mocked(globalThis.fetch).mockRejectedValueOnce(new Error("offline"));
  act(() => {
    current!.refresh();
  });
  await waitFor(() => {
    expect(screen.getByTestId("refresh")).toHaveTextContent("failed");
  });
  expect(screen.getByTestId("items").textContent).toBe("moved up");
  expect(screen.getByTestId("error").textContent).toBe("");
});

it.each(["maskDisplay", "invalidate"] as const)(
  "reads the same page again after %s",
  async (change) => {
    const cursors = serve(threePages());
    render(<Harness actorId={caseA} />);
    await screen.findByText("one");
    await turn("next", "two");
    cursors.length = 0;
    act(() => {
      endpoints![change]();
    });
    expect(screen.getByTestId("items").textContent).toBe("");
    await screen.findByText("two");
    expect(cursors).toEqual(["b"]);
    expect(screen.getByTestId("place").textContent).toBe("2");
    await turn("previous", "one");
  },
);

it("renews two views of the same page with one request", async () => {
  const pages = threePages();
  const cursors = serve(pages);
  render(
    <>
      <Harness actorId={caseA} />
      <Harness actorId={caseA} />
    </>,
  );
  await waitFor(() => {
    expect(screen.getAllByText("one")).toHaveLength(2);
  });
  cursors.length = 0;
  pages[""] = () => reply("renewed");
  act(() => {
    current!.refresh();
  });
  await waitFor(() => {
    expect(screen.getAllByText("renewed")).toHaveLength(2);
  });
  expect(cursors).toEqual([""]);
  expect(screen.queryByText("failed")).toBeNull();
});

it("keeps the place when a mask takes the view away, but not when the person leaves it", async () => {
  const cursors = serve(threePages());
  const Leaving = ({ shown }: { shown: boolean }) => {
    const provided = useEndpointCache();
    useLayoutEffect(() => {
      endpoints = provided ?? undefined;
    }, [provided]);
    return shown ? <Harness actorId={caseA} /> : null;
  };
  const view = render(<Leaving shown />);
  await screen.findByText("one");
  await turn("next", "two");
  act(() => {
    endpoints!.maskDisplay();
    view.rerender(<Leaving shown={false} />);
  });
  cursors.length = 0;
  view.rerender(<Leaving shown />);
  await screen.findByText("two");
  expect(screen.getByTestId("place").textContent).toBe("2");
  view.rerender(<Leaving shown={false} />);
  view.rerender(<Leaving shown />);
  await screen.findByText("one");
  expect(cursors).toEqual(["b", ""]);
});

it.each(["while the list is masked", "in the same step"])(
  "starts at the first page after the person left the route: %s",
  async (when) => {
    const cursors = serve(threePages());
    const Visit = ({ shown }: { shown: boolean }) => (shown ? <Harness actorId={caseA} /> : null);
    const view = render(<Visit shown />);
    await screen.findByText("one");
    await turn("next", "two");
    const leave = () => {
      navigate("/people");
    };
    act(() => {
      endpoints!.maskDisplay();
      if (when === "in the same step") {
        leave();
      }
      view.rerender(<Visit shown={false} />);
    });
    if (when === "while the list is masked") {
      act(leave);
    }
    cursors.length = 0;
    view.rerender(<Visit shown />);
    await screen.findByText("one");
    expect(cursors).toEqual([""]);
  },
);

it("keeps the place when only the address of the list on screen changes", async () => {
  const cursors = serve(threePages());
  const Visit = ({ shown }: { shown: boolean }) => (shown ? <Harness actorId={caseA} /> : null);
  const view = render(<Visit shown />);
  await screen.findByText("one");
  await turn("next", "two");
  act(() => {
    navigate("/cases?selected=1");
  });
  act(() => {
    endpoints!.maskDisplay();
    view.rerender(<Visit shown={false} />);
  });
  cursors.length = 0;
  view.rerender(<Visit shown />);
  await screen.findByText("two");
  expect(cursors).toEqual(["b"]);
});

/** Answers each request only when the test says so. */
const answerLater = () => {
  const requests: { cursor: string; reply: (value: Response) => void }[] = [];
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof globalThis.fetch>((_url, init) => {
      const { cursor = "" } = JSON.parse(requestText(init?.body)) as { cursor?: string };
      const { promise, resolve } = Promise.withResolvers<Response>();
      requests.push({ cursor, reply: resolve });
      return promise;
    }),
  );
  const asked = async (count: number) => {
    await waitFor(() => {
      expect(requests).toHaveLength(count);
    });
  };
  /** Lets everything run that needs no answer. */
  const settle = () =>
    act(async () => {
      await new Promise((resolve) => {
        setTimeout(resolve, 5);
      });
    });
  const answer = async (index: number, value: Response) => {
    requests[index]!.reply(value);
    await settle();
  };
  return { requests, asked, answer, settle };
};

it("lets a failed page be tried again although an earlier refresh waited for the one before", async () => {
  const { requests, asked, answer, settle } = answerLater();
  render(<Harness actorId={caseA} />);
  await asked(1);
  await answer(0, response(reply("one", "FULL", "b")));
  act(() => {
    current!.moves.next!();
  });
  await asked(2);
  act(() => {
    void endpoints!.refreshes.revalidate();
  });
  await settle();
  act(() => {
    endpoints!.invalidate();
  });
  await asked(3);
  await answer(1, response(reply("late")));
  // The refresh of the list before the change asks for nothing more.
  expect(requests).toHaveLength(3);
  // The transport asks a busy server once more by itself.
  await answer(2, busyBeforeDispatch());
  await asked(4);
  await answer(3, busyBeforeDispatch());
  await waitFor(() => {
    expect(current!.loading).toBe(false);
  });
  act(() => {
    current!.retry();
  });
  await asked(5);
  await answer(4, response(reply("two")));
  expect(current!.loading).toBe(false);
  expect(screen.getByTestId("items").textContent).toBe("two");
  expect(requests.map(({ cursor }) => cursor)).toEqual(["", "b", "b", "b", "b"]);
});

it("shows the page asked for during a refresh, whichever answer comes last", async () => {
  const { asked, answer } = answerLater();
  render(<Harness actorId={caseA} />);
  await asked(1);
  await answer(0, response(reply("one", "FULL", "b")));
  act(() => {
    void endpoints!.refreshes.revalidate();
  });
  await asked(2);
  act(() => {
    current!.moves.next!();
  });
  await asked(3);
  await answer(2, response(reply("two")));
  await answer(1, response(reply("one again", "FULL", "b")));
  expect(screen.getByTestId("items").textContent).toBe("two");
  expect(screen.getByTestId("place").textContent).toBe("2");
  expect(current!.loading).toBe(false);
});

it("lets a page be asked for while two refreshes wait for the one before", async () => {
  const { requests, asked, answer, settle } = answerLater();
  render(<Harness actorId={caseA} />);
  await asked(1);
  await answer(0, response(reply("one", "FULL", "b")));
  act(() => {
    current!.moves.next!();
  });
  await asked(2);
  act(() => {
    void endpoints!.refreshes.revalidate();
    void endpoints!.refreshes.revalidate();
  });
  await settle();
  act(() => {
    current!.moves.first();
  });
  await asked(3);
  await answer(1, response(reply("two")));
  // The page asked for last comes first too.
  expect(requests).toHaveLength(3);
  await answer(2, response(reply("one", "FULL", "b")));
  await asked(4);
  await answer(3, response(reply("one", "FULL", "b")));
  await asked(5);
  await answer(4, response(reply("one renewed", "FULL", "b")));
  expect(screen.getByTestId("items").textContent).toBe("one renewed");
  expect(current!.loading).toBe(false);
  expect(requests.map(({ cursor }) => cursor)).toEqual(["", "b", "", "", ""]);
});

it.each(["INVALID_CURSOR", "TRAVERSAL_CHANGED"])(
  "shows the first page and says so when a refresh finds the place refused: %s",
  async (code) => {
    const pages = threePages();
    const cursors = serve(pages);
    render(<Harness actorId={caseA} />);
    await screen.findByText("one");
    await turn("next", "two");
    pages["b"] = () => refusedPlace(code);
    pages[""] = () => reply("new one", "FULL", "x");
    pages["x"] = () => reply("new two");
    cursors.length = 0;
    const shown: string[] = [];
    const observer = new MutationObserver(() => {
      shown.push(screen.getByTestId("items").textContent);
    });
    observer.observe(screen.getByTestId("items"), {
      childList: true,
      characterData: true,
      subtree: true,
    });
    act(() => {
      current!.refresh();
    });
    await screen.findByText("new one");
    observer.disconnect();
    // The page is replaced, not masked first.
    expect(new Set(shown)).toEqual(new Set(["new one"]));
    expect(cursors).toEqual(["b", ""]);
    expect(screen.getByTestId("place").textContent).toBe("1 restarted");
    expect(screen.getByTestId("error").textContent).toBe("");
    // A refresh of the first page does not take the notice away; moving on does.
    act(() => {
      endpoints!.maskDisplay();
    });
    await screen.findByText("new one");
    expect(screen.getByTestId("place").textContent).toBe("1 restarted");
    await turn("next", "new two");
    await turn("previous", "new one");
    expect(screen.getByTestId("place").textContent).toBe("1");
  },
);

it("says that the list changed until the person returns to the first page", async () => {
  const pages = threePages();
  serve(pages);
  render(<Harness actorId={caseA} />);
  await screen.findByText("one");
  await turn("next", "two");
  const changed = reply("two", "FULL", "c");
  changed.outcome.document.screen.regions.push({
    role: "NOTICE",
    content: { kind: "NOTICE", notices: [{ messageId: "notice.listChanged", tone: "INFO" }] },
  } as never);
  pages["b"] = () => changed;
  act(() => {
    current!.refresh();
  });
  await waitFor(() => {
    expect(screen.getByTestId("place").textContent).toBe("2 changed");
  });
  // The footer says it, so the page does not say it a second time.
  expect(current!.view!.view.regions.map(({ role }) => role)).toEqual(["ACTIVITY"]);
  await turn("first", "one");
  expect(screen.getByTestId("place").textContent).toBe("1");
});

it("asks for the same page again after a failure, and starts at the first for another list", async () => {
  const pages = threePages();
  const cursors = serve(pages);
  const view = render(<Harness actorId={caseA} />);
  await screen.findByText("one");
  vi.mocked(globalThis.fetch).mockRejectedValueOnce(new Error("offline"));
  act(() => {
    current!.moves.next!();
  });
  await waitFor(() => {
    expect(screen.getByTestId("error").textContent).not.toBe("");
  });
  expect(screen.getByTestId("items").textContent).toBe("");
  act(() => {
    current!.retry();
  });
  await screen.findByText("two");
  cursors.length = 0;
  view.rerender(<Harness actorId={caseB} />);
  await screen.findByText("one");
  expect(cursors).toEqual([""]);
  expect(screen.getByTestId("place").textContent).toBe("1");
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

it("counts as unanswered from the invalidation of its page until the next answer", async () => {
  const next = Promise.withResolvers<Response>();
  const fetch = vi.fn<typeof globalThis.fetch>().mockResolvedValueOnce(response(reply("before")));
  fetch.mockReturnValueOnce(next.promise);
  vi.stubGlobal("fetch", fetch);
  render(<Harness actorId={caseA} />);
  await waitFor(() => {
    expect(screen.getByTestId("items")).toHaveTextContent("before");
  });
  rendered.length = 0;
  act(() => {
    endpoints!.invalidate();
  });
  expect(rendered).toContainEqual({ items: "", answered: false });
  expect(rendered).not.toContainEqual({ items: "", answered: true });
  await act(async () => {
    next.resolve(response(reply("after")));
    await next.promise;
  });
  await waitFor(() => {
    expect(endpoints!.isAnswered()).toBe(true);
  });
  expect(screen.getByTestId("items")).toHaveTextContent("after");
});
