import { operationAffordance } from "../support/affordances.fixtures";
import { setTimeout } from "node:timers/promises";
import { act, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, expect, it, vi } from "vitest";
import { consumerContractIdentity } from "@contracts/client";
import { reportSessionDoubt, reportSessionLoss } from "../../src/session/sessionLoss";
import { navigate } from "../../src/routing/navigation";
import { service } from "../../src/api/service";
import { App } from "../../src/shell/App";
import { stubDashboardContext } from "../support/dashboard-context.fixtures";
import { getEndpointMock, mockEndpoint } from "../support/endpoint-mocks";
import { humanReadReply } from "../support/human-read-reply.fixtures";
import { workBasis } from "../support/inputs";
import { render, screen, waitFor } from "../support/presentation-test-support";

vi.setConfig({ testTimeout: 60_000 });
const opening = { timeout: 30_000 };
const typed = "Typed before the refusal";

const answer = (name: string | null, token: string | null) =>
  ({
    kind: "outcome",
    status: 200,
    value: {
      outcome: {
        kind: "SUCCEEDED",
        view: { regions: [] },
        data: {
          authenticated: name !== null,
          contractIdentity: consumerContractIdentity,
          antiforgeryToken: token,
          sessionName: name === null ? null : name.repeat(64),
        },
      },
    },
  }) as const;
const unanswered = {
  kind: "deliveryFailure",
  notice: { kind: "local", reason: "unreachable" },
} as const;

const askSession = () => vi.spyOn(service, "session");
let session: ReturnType<typeof askSession>;
beforeEach(() => {
  window.sessionStorage.clear();
  navigate("/", true);
  session = askSession().mockResolvedValue(answer("a", "first"));
  stubDashboardContext();
  mockEndpoint("case.list").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: humanReadReply("case.list", {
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
  });
});

const policy = () => screen.queryByRole("textbox", { name: "Policy number" });
const refuse = (status: 401 | 403, credential: string) =>
  act(async () => {
    (status === 401 ? reportSessionLoss : reportSessionDoubt)(credential);
    await Promise.resolve();
  });
const typeText = async () => {
  const user = userEvent.setup();
  render(<App />);
  await user.click(await screen.findByRole("link", { name: "Open a case" }, opening));
  await user.type(await screen.findByRole("textbox", { name: "Policy number" }, opening), typed);
  return user;
};
const credentials = () => getEndpointMock("context").mock.calls.map(([credential]) => credential);

it("goes on with the new credential of the same session and keeps the typed text in its form", async () => {
  await typeText();
  const field = policy();
  session.mockResolvedValue(answer("a", "second"));
  await refuse(403, "first");
  await waitFor(() => {
    expect(credentials()).toEqual(["first", "second"]);
  });
  await waitFor(() => {
    expect(policy()).toHaveValue(typed);
  });
  expect(policy()).toBe(field);
  expect(policy()).toBeEnabled();
  expect(session).toHaveBeenCalledTimes(2);
});

it("keeps the refused credential's text away until the replacing session shows whose it is", async () => {
  await typeText();
  session.mockResolvedValue(answer("b", "second"));
  const context = getEndpointMock("context");
  const [granted] = context.mock.results;
  const requester = Promise.withResolvers<Awaited<ReturnType<typeof context>>>();
  context.mockReturnValueOnce(requester.promise);
  await refuse(403, "first");
  await waitFor(() => {
    expect(credentials()).toEqual(["first", "second"]);
  });
  expect(document.body).not.toHaveTextContent(typed);
  expect(policy()).toBeNull();
  await act(async () => {
    requester.resolve(await (granted?.value as typeof requester.promise));
    await requester.promise;
  });
  await waitFor(() => {
    expect(policy()).toHaveValue(typed);
  }, opening);
});

it("removes the typed text when the session has ended and returns it to the same account", async () => {
  await typeText();
  session.mockResolvedValue(answer(null, null));
  await refuse(401, "first");
  await screen.findByRole("heading", { name: "Your session ended" });
  expect(policy()).toBeNull();
  expect(screen.queryByDisplayValue(typed)).toBeNull();
  session.mockResolvedValue(answer("b", "second"));
  act(() => {
    window.dispatchEvent(new Event("focus"));
  });
  await waitFor(() => {
    expect(policy()).toHaveValue(typed);
  }, opening);
});

it("keeps the page and the typed text when the question about the session has no answer", async () => {
  await typeText();
  const field = policy();
  session.mockResolvedValue(unanswered);
  await refuse(403, "first");
  await waitFor(() => {
    expect(session).toHaveBeenCalledTimes(2);
  });
  expect(policy()).toBe(field);
  expect(field).toHaveValue(typed);
  expect(credentials()).toEqual(["first"]);
});

it.each([
  { reply: "cannot be read", next: unanswered, token: "first" },
  { reply: "goes on", next: answer("a", "second"), token: "second" },
])(
  "asks once and keeps the page when ending the own sessions is refused and the session $reply",
  async ({ next, token }) => {
    stubDashboardContext([
      {
        task: "session.terminateOwn",
        labelId: "endpoint.session.terminateOwn.label",
        binding: { kind: "COMMAND", request: { command: "session.terminateOwn" } },
        seeds: {},
        editable: [],
        choices: {},
        blocked: null,
      },
    ]);
    const user = userEvent.setup();
    navigate("/settings", true);
    render(<App />);
    const label = "End my ClaimGrind browser sessions";
    await user.click(await screen.findByRole("button", { name: label }, opening));
    session.mockResolvedValue(next);
    const refusal = vi
      .fn<typeof fetch>()
      .mockImplementation(() =>
        Promise.resolve(
          new Response(
            JSON.stringify({ hostFailure: { code: "ANTIFORGERY_REJECTED", phase: "NOT_STARTED" } }),
            { status: 403, headers: { "Content-Type": "application/json" } },
          ),
        ),
      );
    vi.stubGlobal("fetch", refusal);
    try {
      await user.click(
        within(screen.getByRole("dialog", { name: label })).getByRole("button", { name: label }),
      );
      await within(screen.getByRole("dialog", { name: label })).findByRole("alert");
      await waitFor(() => {
        expect(credentials().at(-1)).toBe(token);
      });
      await act(() => setTimeout(100));
      expect(screen.getByRole("dialog", { name: label })).toBeVisible();
      expect(document.querySelector("#settings-browser-sessions")).toBeInTheDocument();
      expect(session).toHaveBeenCalledTimes(2);
      expect(refusal.mock.calls.map(([path]) => path)).toEqual(["/api/session.terminateOwn"]);
    } finally {
      vi.unstubAllGlobals();
    }
  },
);
