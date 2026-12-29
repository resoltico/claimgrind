import { caseReference as fixtureReference } from "../support/service-foundation.fixtures";
import { timelineDocument, openedTimelineEntry } from "../support/timeline-document.fixtures";
import { caseDocumentInput, caseIdentityScreen } from "../support/case-document.fixtures";
import userEvent from "@testing-library/user-event";
import { act } from "@testing-library/react";
import { expect, it, vi } from "vitest";
import { CaseDetail } from "../../src/features/case/CaseDetail";
import { render, screen, TestSession, waitFor } from "../support/presentation-test-support";
import { definition, fields } from "../support/service-ui.fixtures";
import { humanReadHttpReply as response } from "../support/human-read-reply.fixtures";
import { endpointResponse } from "../support/transport-response.fixtures";
const deferred = () => {
  let release!: (value: Response) => void;
  const promise = new Promise<Response>((resolve) => {
    release = resolve;
  });
  return {
    promise,
    release,
  };
};
const detail = (token = "token", reloadSignal = 0, epoch = 0) => (
  <TestSession credential={token} epoch={epoch}>
    <CaseDetail
      target={{ kind: "REFERENCE", caseReference: fixtureReference }}
      reloadSignal={reloadSignal}
      definition={definition.catalog}
      onBack={vi.fn()}
      onAct={vi.fn()}
    />
  </TestSession>
);
const readable = (historyDetails: "NONE" | "SUMMARY" | "FULL" = "FULL") =>
  response(
    "case.get",
    caseDocumentInput(
      { history: historyDetails },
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
                  value: { kind: "PARTY", value: fields.registration.policyNumber! },
                },
              ],
            },
          },
        ],
      },
    ),
  );
const history = (nextCursor: string | null = null, page = 1) =>
  response(
    "case.timeline",
    timelineDocument([{ ...openedTimelineEntry, key: `${page}/0` }], nextCursor),
  );
const refusal = (kind: string) =>
  kind === "access"
    ? endpointResponse("case.get", {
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
      })
    : new Response(
        JSON.stringify({
          hostFailure: {
            code: "SESSION_REJECTED",
            phase: "NOT_STARTED",
          },
        }),
        {
          status: 401,
          headers: {
            "content-type": "application/json",
          },
        },
      );
it.each(["access", "session"])(
  "does not launch history before current advice or after %s refusal",
  async (kind) => {
    const current = deferred();
    const oldHistory = deferred();
    const fetch = vi
      .fn<typeof globalThis.fetch>()
      .mockImplementation((url) =>
        typeof url === "string" && url.endsWith("case.get") ? current.promise : oldHistory.promise,
      );
    vi.stubGlobal("fetch", fetch);
    render(detail());
    await waitFor(() => {
      expect(fetch).toHaveBeenCalledTimes(1);
    });
    await act(async () => {
      current.release(refusal(kind));
      await current.promise;
    });
    await screen.findByRole("alert");
    await act(async () => {
      oldHistory.release(history());
      await oldHistory.promise;
    });
    expect(
      screen.queryByRole("heading", {
        name: "Activity",
      }),
    ).toBeNull();
    expect(fetch).toHaveBeenCalledTimes(1);
  },
);
it("does not invent SUMMARY access for a readable case without history advice", async () => {
  const fetch = vi.fn<typeof globalThis.fetch>().mockResolvedValueOnce(readable("NONE"));
  vi.stubGlobal("fetch", fetch);
  render(detail());
  await screen.findAllByText(fields.registration.policyNumber!);
  expect(
    screen.queryByRole("heading", {
      name: "Activity",
    }),
  ).toBeNull();
  expect(fetch).toHaveBeenCalledTimes(1);
});
for (const replacement of ["session", "refresh"]) {
  it(`discards earlier history while aborting when ${replacement} current advice is refused`, async () => {
    const oldHistory = deferred();
    const nextCurrent = deferred();
    const fetch = vi
      .fn<typeof globalThis.fetch>()
      .mockResolvedValueOnce(readable())
      .mockReturnValueOnce(oldHistory.promise)
      .mockReturnValueOnce(nextCurrent.promise);
    vi.stubGlobal("fetch", fetch);
    const view = render(detail());
    await waitFor(() => {
      expect(fetch).toHaveBeenCalledTimes(2);
    });
    const oldSignal = fetch.mock.calls[1]?.[1]?.signal;
    view.rerender(
      detail(
        replacement === "session" ? "replacement" : "token",
        replacement === "refresh" ? 1 : 0,
        replacement === "session" ? 1 : 0,
      ),
    );
    expect(screen.queryByText(fields.registration.policyNumber!)).toBeNull();
    expect(oldSignal?.aborted).toBe(true);
    await act(async () => {
      nextCurrent.release(
        endpointResponse("case.get", {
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
        }),
      );
      oldHistory.release(history());
      await Promise.all([nextCurrent.promise, oldHistory.promise]);
    });
    await screen.findByRole("alert");
    expect(
      screen.queryByRole("heading", {
        name: "Activity",
      }),
    ).toBeNull();
    expect(screen.queryByText(fields.registration.policyNumber!)).toBeNull();
    expect(fetch).toHaveBeenCalledTimes(3);
  });
}
it("keeps authorized history pagination and discards a late page on session replacement", async () => {
  const nextPage = deferred();
  const fetch = vi
    .fn<typeof globalThis.fetch>()
    .mockResolvedValueOnce(readable())
    .mockResolvedValueOnce(history("continuation"))
    .mockReturnValueOnce(nextPage.promise)
    .mockResolvedValueOnce(refusal("session"));
  vi.stubGlobal("fetch", fetch);
  const user = userEvent.setup();
  const view = render(detail());
  await user.click(
    await screen.findByRole("button", {
      name: "Next page",
    }),
  );
  expect(document.querySelectorAll(".case-timeline-panel .region-timeline > li")).toHaveLength(1);
  const signal = fetch.mock.calls[2]?.[1]?.signal;
  const body = fetch.mock.calls[2]?.[1]?.body;
  if (typeof body !== "string") {
    throw new Error("History request body is required.");
  }
  const request = JSON.parse(body) as {
    cursor: string;
  };
  expect(request.cursor).toBe("continuation");
  view.rerender(detail("replacement", 0, 1));
  expect(document.querySelectorAll(".case-timeline-panel .region-timeline > li")).toHaveLength(0);
  expect(signal?.aborted).toBe(true);
  await act(async () => {
    nextPage.release(history());
    await nextPage.promise;
  });
  await screen.findByRole("alert");
  expect(document.querySelectorAll(".case-timeline-panel .region-timeline > li")).toHaveLength(0);
  expect(fetch).toHaveBeenCalledTimes(4);
});
it("replaces the history page with an authorized next one without dropping current advice", async () => {
  const fetch = vi
    .fn<typeof globalThis.fetch>()
    .mockResolvedValueOnce(readable())
    .mockResolvedValueOnce(history("continuation"))
    .mockResolvedValueOnce(history(null, 2));
  vi.stubGlobal("fetch", fetch);
  const user = userEvent.setup();
  render(detail());
  await user.click(
    await screen.findByRole("button", {
      name: "Next page",
    }),
  );
  await waitFor(() => {
    expect(screen.getByRole("button", { name: "Next page" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Previous page" })).toBeEnabled();
  });
  expect(document.querySelectorAll(".case-timeline-panel .region-timeline > li")).toHaveLength(1);
  expect(screen.getAllByText(fields.registration.policyNumber!)[0]).toBeVisible();
  expect(fetch).toHaveBeenCalledTimes(3);
});
