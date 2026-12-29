import { act } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import type { RequestByEndpoint } from "@contracts/client";
import { DisclosureTrail } from "../../src/features/people/DisclosureTrail";
import { announceApprovalEnd } from "../../src/operation/approvalWindow";
import { response } from "../support/catalog-transport.fixtures";
import { humanReadReply } from "../support/human-read-reply.fixtures";
import { workBasis } from "../support/inputs";
import { fireEvent, render, screen, waitFor } from "../support/presentation-test-support";
import { requestAddress } from "../support/transport-response.fixtures";

vi.unmock("../../src/operation/approval");

const provider = "https://identity.example.test/authorize?nonce=fingerprint";
const observedMs = Date.parse(workBasis.observedAt);
const proofFor = (seconds: number, name = "proof") =>
  `${Math.floor(observedMs / 1000) + seconds}.${name}`;

const page = (row: string, nextCursor: string | null, proof: string) => {
  const reply = response(
    "disclosure.trail",
    humanReadReply("disclosure.trail", {
      screen: {
        regions: [
          {
            role: "RESULTS",
            emptyId: "empty.disclosureTrail",
            content: {
              kind: "TABLE",
              rows: [{ key: row, values: [{ kind: "IDENTIFIER", value: row }], actions: [] }],
              columns: [
                {
                  key: "caseId",
                  labelId: "input.caseId.label",
                  prominence: "PRIMARY",
                  joins: null,
                  isMoney: false,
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
      nextCursor,
      basis: { kind: "SNAPSHOT", observation: workBasis },
      disclosure: "CURRENT",
    }),
  );
  reply.headers.set("ClaimGrind-Approval-Proof", proof);
  return reply;
};
const refused = () =>
  response("disclosure.trail", {
    representation: "HUMAN",
    outcome: {
      kind: "REJECTED",
      rejection: {
        kind: "REFUSED",
        advice: {
          message: { messageId: "diagnostic.APPROVAL_REQUIRED", arguments: [] },
          action: "APPROVE",
        },
      },
    },
  });

type Read = {
  approvalId: string | null;
  proof: string | null;
  body: RequestByEndpoint["disclosure.trail"];
};
let reads: Read[];
let starts: RequestByEndpoint["approval.start"][];
/** What the server says; it refuses a read that shows nothing. */
let answer: (read: Read) => Response;

beforeEach(() => {
  reads = [];
  starts = [];
  answer = ({ approvalId, proof, body }) =>
    approvalId === null && proof === null
      ? refused()
      : page(body.cursor ?? "first-row", "second-row", proof ?? proofFor(1800));
  vi.stubGlobal(
    "open",
    vi.fn(() => ({ location: { replace: vi.fn() }, close: vi.fn() })),
  );
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof globalThis.fetch>().mockImplementation((address, init) => {
      if (typeof init?.body !== "string") {
        throw new Error("Expected a request with a body.");
      }
      if (requestAddress(address) === "/api/approval.start") {
        starts.push(JSON.parse(init.body) as RequestByEndpoint["approval.start"]);
        return Promise.resolve(
          response("approval.start", {
            outcome: { kind: "SUCCEEDED", data: { location: provider }, view: { regions: [] } },
          }),
        );
      }
      const headers = new Headers(init.headers);
      const read = {
        approvalId: headers.get("ClaimGrind-Approval-Id"),
        proof: headers.get("ClaimGrind-Approval-Proof"),
        body: JSON.parse(init.body) as Read["body"],
      };
      reads.push(read);
      return Promise.resolve(answer(read));
    }),
  );
});
afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

const show = () => screen.findByRole("button", { name: "Approve and show" });
const approvalOf = (index: number) => {
  const { request } = starts[index]!;
  if (request.kind !== "DISCLOSURE_TRAIL") {
    throw new Error("Expected an approval of the trail.");
  }
  return request;
};
/** Presses the button and lets the window for that approval come back. */
const approve = async (user: ReturnType<typeof userEvent.setup>) => {
  const before = starts.length;
  await user.click(await show());
  await screen.findByText(/^Sign in again in the window that opened/u);
  const { approvalId } = approvalOf(before);
  act(() => {
    announceApprovalEnd(approvalId);
  });
  return approvalId;
};

it("asks the free read first, then once for an approval that covers further pages", async () => {
  const user = userEvent.setup();
  render(<DisclosureTrail />);
  await show();
  expect(screen.queryByRole("alert")).toBeNull();
  expect(starts).toEqual([]);
  const approvalId = await approve(user);
  expect(await screen.findByText("first-row")).toBeVisible();
  expect(screen.getByRole("heading", { level: 1 })).toHaveFocus();
  expect(approvalOf(0)).toEqual({ kind: "DISCLOSURE_TRAIL", approvalId, request: { limit: 50 } });
  await user.click(screen.getByRole("button", { name: "Next page" }));
  expect(await screen.findByText("second-row")).toBeVisible();
  expect(reads).toEqual([
    { approvalId: null, proof: null, body: { limit: 50 } },
    { approvalId, proof: null, body: { limit: 50 } },
    { approvalId: null, proof: proofFor(1800), body: { limit: 50, cursor: "second-row" } },
  ]);
  expect(starts).toHaveLength(1);
});

it("shows nothing beyond the approval's end, asks again, and goes on at the same page", async () => {
  const user = userEvent.setup();
  render(<DisclosureTrail />);
  await approve(user);
  await screen.findByText("first-row");
  answer = ({ proof, approvalId, body }) => {
    if (approvalId !== null) {
      return page(`again-${body.cursor}`, null, proofFor(1800, "later"));
    }
    return proof === null ? refused() : page("second-row", null, proofFor(2));
  };
  await user.click(screen.getByRole("button", { name: "Next page" }));
  await screen.findByText("second-row");
  await waitFor(
    () => {
      expect(screen.queryByText("second-row")).toBeNull();
    },
    { timeout: 4_000 },
  );
  await show();
  // The ended proof is not sent, and nothing is asked again without a pause.
  expect(reads.at(-1)).toMatchObject({ proof: null, approvalId: null });
  expect(reads.length).toBeLessThan(6);
  await approve(user);
  expect(await screen.findByText("again-second-row")).toBeVisible();
  expect(starts).toHaveLength(2);
  expect(approvalOf(1).approvalId).not.toBe(approvalOf(0).approvalId);
}, 10_000);

it("drops an approval that the server refuses instead of sending it again", async () => {
  const user = userEvent.setup();
  render(<DisclosureTrail />);
  answer = refused;
  const approvalId = await approve(user);
  await waitFor(() => {
    expect(reads.at(-1)?.approvalId).toBe(approvalId);
  });
  await show();
  await user.click(screen.getByRole("button", { name: "Refresh" }));
  await waitFor(() => {
    expect(reads.at(-1)).toMatchObject({ approvalId: null, proof: null });
  });
});

it("asks for another approval when the filters change, and not when they stay the same", async () => {
  const user = userEvent.setup();
  render(<DisclosureTrail />);
  await approve(user);
  await screen.findByText("first-row");
  const apply = () => user.click(screen.getByRole("button", { name: "Apply filters" }));
  await apply();
  await screen.findByText("first-row");
  expect(reads.at(-1)).toMatchObject({ proof: proofFor(1800) });
  fireEvent.change(screen.getByLabelText("From business date"), {
    target: { value: "2026-11-04" },
  });
  await apply();
  await show();
  expect(screen.queryByText("first-row")).toBeNull();
  expect(reads.at(-1)).toMatchObject({ approvalId: null, proof: null });
  await approve(user);
  expect(approvalOf(1).request).toEqual({ fromDate: "2026-11-04", limit: 50 });
});

it("keeps the page after Cancel and returns to the button, and reads nothing", async () => {
  const user = userEvent.setup();
  render(<DisclosureTrail />);
  await user.click(await show());
  expect(await screen.findByText(/The entries are shown after that/u)).toHaveFocus();
  expect(screen.getByRole("link", { name: "Open the sign-in window" })).toHaveAttribute(
    "href",
    provider,
  );
  await user.click(screen.getByRole("button", { name: "Cancel" }));
  expect(await show()).toHaveFocus();
  announceApprovalEnd(approvalOf(0).approvalId);
  await new Promise((resolve) => {
    setTimeout(resolve, 50);
  });
  expect(reads).toHaveLength(1);
});
