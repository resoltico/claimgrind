import { act } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { OperationPanel } from "../../src/features/operation/OperationPanel";
import { announceApprovalEnd } from "../../src/operation/approvalWindow";
import type { RequestByEndpoint } from "@contracts/client";
import { useOperation } from "../../src/operation/useOperation";
import { prepareRequest } from "../../src/protocol/preparedRequest";
import { useCredential } from "../../src/session/SessionContext";
import { expectReviewedRequest } from "../support/approved-request";
import { operationAffordance } from "../support/affordances.fixtures";
import { response } from "../support/catalog-transport.fixtures";
import { peopleAcceptance, peopleReview } from "../support/people-operation.fixtures";
import { getButton, render, screen, waitFor } from "../support/presentation-test-support";
import { reviewConfirm, waitForReviewConfirm } from "../support/review-controls";
import { withReviewContext } from "../support/review-context.fixtures";
import { requestAddress } from "../support/transport-response.fixtures";

vi.unmock("../../src/operation/approval");

type PeopleInput = Extract<RequestByEndpoint["operation.execute"], { binding: { kind: "PEOPLE" } }>;
const actorId = "10000000-0000-4000-8000-000000000001";
const binding = { kind: "PEOPLE", expectedRevision: 1, actorId } as const;
const provider = "https://identity.example.test/authorize?nonce=fingerprint";
const ApprovedChange = () => {
  const model = useOperation({
    subject: "PEOPLE",
    kind: "people.disable",
    affordances: [operationAffordance("people.disable", binding)],
    binding,
    current: null,
    observedCase: null,
    selectedPerson: { actorId, observed: true },
    credential: useCredential(),
    onLockChange: () => undefined,
  });
  return (
    <>
      <OperationPanel model={model} current={null} offered={["people.disable"]} />
      {model.phase === "RECORDED" ? <p>Recorded once</p> : null}
    </>
  );
};

let sent: { path: string; body: string }[];
let start: () => Response;
/** What the server answers instead of recording, for each send in turn. */
let unrecorded: (() => Response | Promise<Response>)[];
let replace: ReturnType<typeof vi.fn>;
let close: ReturnType<typeof vi.fn>;
let open: ReturnType<typeof vi.fn>;
const bodies = (path: string) => sent.filter((call) => call.path === path).map(({ body }) => body);
const executed = () => bodies("/api/operation.execute");

beforeEach(() => {
  sent = [];
  unrecorded = [];
  start = () =>
    response("approval.start", {
      outcome: { kind: "SUCCEEDED", data: { location: provider }, view: { regions: [] } },
    });
  replace = vi.fn();
  close = vi.fn();
  open = vi.fn(() => ({ location: { replace }, close }));
  vi.stubGlobal("open", open);
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof globalThis.fetch>().mockImplementation((address, init) => {
      const path = requestAddress(address);
      const { body } = init ?? {};
      if (typeof body !== "string") {
        throw new Error("Expected a request with a body.");
      }
      sent.push({ path, body });
      if (path === "/api/approval.start") {
        return Promise.resolve(start());
      }
      const request = JSON.parse(body) as PeopleInput;
      if (path === "/api/operation.preview") {
        return Promise.resolve(
          response("operation.preview", {
            representation: "HUMAN",
            operationId: request.operationId,
            outcome: { kind: "REVIEWED", review: withReviewContext(peopleReview(request)) },
          }),
        );
      }
      const instead = path === "/api/operation.execute" ? unrecorded.shift() : undefined;
      if (instead !== undefined) {
        return Promise.resolve(instead());
      }
      const reply = peopleAcceptance(prepareRequest("operation.execute", request));
      if (reply.kind !== "outcome") {
        throw new Error("People acceptance fixture required");
      }
      return Promise.resolve(response("operation.execute", reply.value));
    }),
  );
});
afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

/** Long enough for a request that must not come. */
const pause = () =>
  act(async () => {
    await new Promise((resolve) => {
      setTimeout(resolve, 50);
    });
  });
/** Reviews the change and confirms it. */
const confirm = async () => {
  render(<ApprovedChange />);
  const user = userEvent.setup();
  await user.click(await screen.findByRole("button", { name: "Review changes" }));
  await waitForReviewConfirm();
  await user.click(reviewConfirm());
  return user;
};
const waiting = () => screen.findByText(/^Sign in again in the window that opened/u);
/** The request that approvals were asked for last. */
const approving = () =>
  (JSON.parse(bodies("/api/approval.start").at(-1)!) as { request: { submission: PeopleInput } })
    .request.submission;

it("sends the reviewed request once, and only after the window for it came back", async () => {
  await confirm();
  await waiting();
  expect(open).toHaveBeenCalledOnce();
  expect(replace).toHaveBeenCalledExactlyOnceWith(provider);
  const request = approving();
  const { operationId } = request;
  expect(JSON.parse(bodies("/api/approval.start")[0]!)).toEqual({
    request: { kind: "CHANGE", submission: request },
    language: "en",
  });
  expectReviewedRequest(JSON.stringify(request), bodies("/api/operation.preview")[0]!);
  announceApprovalEnd("10000000-0000-4000-8000-00000000ffff");
  await pause();
  expect(executed()).toEqual([]);
  announceApprovalEnd(operationId);
  await screen.findByText("Recorded once");
  announceApprovalEnd(operationId);
  await pause();
  expect(executed()).toEqual([JSON.stringify(request)]);
});

it("offers a link where the browser opened no window, and moves the focus to the wait", async () => {
  open.mockReturnValue(null);
  await confirm();
  expect(await waiting()).toHaveFocus();
  expect(screen.getByRole("link", { name: "Open the sign-in window" })).toHaveAttribute(
    "href",
    provider,
  );
  announceApprovalEnd(approving().operationId);
  await screen.findByText("Recorded once");
});

it("sends nothing after the person cancels, and returns to the form", async () => {
  const user = await confirm();
  await waiting();
  const { operationId } = approving();
  await user.click(getButton("Cancel"));
  expect(await screen.findByText(/You cancelled this request/u)).toBeVisible();
  await waitFor(() => {
    expect(getButton("Review changes")).toHaveFocus();
  });
  announceApprovalEnd(operationId);
  await pause();
  expect(executed()).toEqual([]);
});

it("stops waiting after five minutes without sending", async () => {
  const ending = new AbortController();
  const timeout = vi.spyOn(AbortSignal, "timeout").mockReturnValue(ending.signal);
  await confirm();
  await waiting();
  expect(timeout).toHaveBeenCalledExactlyOnceWith(300_000);
  act(() => {
    ending.abort();
  });
  expect(await screen.findByText(/^No approval arrived within 5 minutes/u)).toBeVisible();
  await waitFor(() => {
    expect(getButton("Review changes")).toHaveFocus();
  });
  expect(executed()).toEqual([]);
});

it("closes the window and says why when no approval can be started", async () => {
  start = () =>
    new Response(
      JSON.stringify({
        hostFailure: {
          code: "IDENTITY_PROVIDER_UNAVAILABLE",
          phase: "NOT_STARTED",
        },
      }),
      { status: 503, headers: { "content-type": "application/json" } },
    );
  await confirm();
  await waitFor(() => {
    expect(close).toHaveBeenCalledOnce();
  });
  expect((await screen.findByRole("alert")).textContent).not.toBe("");
  await waitFor(() => {
    expect(getButton("Review changes")).toHaveFocus();
  });
  expect(replace).not.toHaveBeenCalled();
  expect(executed()).toEqual([]);
});

const lost = () => Promise.reject(new TypeError("The reply was lost."));
const refusal = (messageId: "APPROVAL_REQUIRED" | "OPERATION_ID_OUT_OF_WINDOW") => () =>
  response("operation.execute", {
    representation: "HUMAN",
    operationId: approving().operationId,
    outcome: {
      kind: "REJECTED",
      rejection: {
        kind: "REFUSED",
        advice: {
          message: { messageId: `diagnostic.${messageId}`, arguments: [] },
          action: messageId === "APPROVAL_REQUIRED" ? "APPROVE" : "CORRECT_INPUT",
        },
      },
    },
  });
/** Approves a change whose reply is lost, and sends it again. Answers with the request it was. */
const sendAgain = async () => {
  const user = await confirm();
  await waiting();
  const request = JSON.stringify(approving());
  announceApprovalEnd(approving().operationId);
  await user.click(await screen.findByRole("button", { name: "Send again" }));
  return { user, request };
};

it("sends a change that was recorded again without another approval", async () => {
  unrecorded = [lost];
  const { request } = await sendAgain();
  await screen.findByText("Recorded once");
  expect(executed()).toEqual([request, request]);
  expect(open).toHaveBeenCalledOnce();
  expect(bodies("/api/approval.start")).toHaveLength(1);
});

it("asks for no approval of a request that is refused for another reason", async () => {
  unrecorded = [lost, refusal("OPERATION_ID_OUT_OF_WINDOW")];
  const { request } = await sendAgain();
  expect(await screen.findByText(/^This change was prepared too long ago/u)).toBeVisible();
  await pause();
  expect(executed()).toEqual([request, request]);
  expect(open).toHaveBeenCalledOnce();
  expect(bodies("/api/approval.start")).toHaveLength(1);
});

it("asks once where a change sent again needs an approval, through the link if no window opens", async () => {
  unrecorded = [lost, refusal("APPROVAL_REQUIRED")];
  const user = await confirm();
  await waiting();
  const request = JSON.stringify(approving());
  // So long after the click the browser may open none.
  open.mockReturnValue(null);
  announceApprovalEnd(approving().operationId);
  await user.click(await screen.findByRole("button", { name: "Send again" }));
  expect(await waiting()).toHaveFocus();
  expect(screen.getByRole("link", { name: "Open the sign-in window" })).toHaveAttribute(
    "href",
    provider,
  );
  expect(JSON.stringify(approving())).toBe(request);
  expect(executed()).toEqual([request, request]);
  announceApprovalEnd(approving().operationId);
  await screen.findByText("Recorded once");
  expect(executed()).toEqual([request, request, request]);
  expect(bodies("/api/approval.start")).toHaveLength(2);
});

it("still offers to send again after the person cancels the approval", async () => {
  unrecorded = [lost, refusal("APPROVAL_REQUIRED")];
  const { user, request } = await sendAgain();
  await waiting();
  await user.click(getButton("Cancel"));
  expect(await screen.findByRole("button", { name: "Send again" })).toBeEnabled();
  expect(executed()).toEqual([request, request]);
  await waitFor(() => {
    expect(screen.getByRole("heading", { name: /^We could not confirm whether/u })).toHaveFocus();
  });
});
