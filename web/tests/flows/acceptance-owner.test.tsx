import { Page } from "../../src/ui/Page";
import { requesterLinks, activeRequester } from "../support/human-requester.fixtures";
import { stubViewCounts } from "../support/dashboard-context.fixtures";
import { beforeEach, expect, it, vi, afterEach } from "vitest";
import { act, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { render } from "../support/presentation-test-support";
import { Dashboard } from "../../src/shell/Dashboard";
import { SessionContext } from "../../src/session/SessionContext";

import type { ActiveRequester } from "../../src/hooks/useRequesterContext";
import { linkedCaseReceipt, type CaseLinkedReceipt } from "../../src/protocol/types";
import { wireReply } from "../support/reply.fixtures";
import { navigate } from "../../src/routing/navigation";
import { casePath } from "../../src/routing/routes";
import type { SessionState } from "../../src/session/useSession";

beforeEach(() => {
  stubViewCounts();
});
const audit = vi.hoisted(() => ({
  context: null as ActiveRequester | null,
  refused: false,
  receipt: null as CaseLinkedReceipt | null,
  callbacks: [] as ((receipt: CaseLinkedReceipt, operationId: string) => void)[],
}));
vi.mock("../../src/hooks/useEndpoint", () => ({
  useEndpoint: (endpoint: string) => ({
    loading: false,
    result: audit.refused
      ? {
          kind: "hostFailure",
          status: 401,
          failure: { code: "SESSION_REJECTED", phase: "NOT_STARTED" },
        }
      : null,
    message: null,
    previous: null,
    reload: vi.fn(),
    value:
      endpoint !== "context" || audit.context === null
        ? null
        : {
            representation: "HUMAN",
            outcome: { kind: "SUCCEEDED", document: audit.context },
          },
  }),
}));
vi.mock("../../src/shell/RoutedContent", () => ({
  RoutedContent: ({
    committed,
  }: {
    committed: (receipt: CaseLinkedReceipt, operationId: string) => void;
  }) => {
    audit.callbacks.push(committed);
    return (
      <Page id="acceptance-test-title" title="Case">
        <button
          onClick={() => {
            committed(audit.receipt!, "10000000-0000-7000-8000-000000000001");
          }}
        >
          Simulate admitted acceptance
        </button>
      </Page>
    );
  },
}));
afterEach(() => {
  vi.clearAllMocks();
  audit.callbacks = [];
  audit.refused = false;
});
const sessionView = (state: SessionState) => (
  <SessionContext
    value={{
      state,
      logout: () => Promise.resolve(),
      refreshAfterTermination: vi.fn(),
      refresh: () => Promise.resolve(),
    }}
  >
    <Dashboard />
  </SessionContext>
);
const shown = (token: string, epoch: number) =>
  sessionView({ kind: "authenticated", token, epoch });
const start = async () => {
  const example = wireReply("operation.execute");
  if (example.outcome.kind !== "ACCEPTED" || !linkedCaseReceipt(example.outcome.document)) {
    throw new Error("Need an accepted HUMAN case receipt");
  }
  audit.receipt = linkedCaseReceipt(example.outcome.document);
  audit.context = {
    ...activeRequester,
    links: requesterLinks(["CASES", "OPERATIONS"]),
  };
  navigate(casePath(audit.receipt!.caseId), true);
  const view = render(shown("actor-a-token", 1));
  await userEvent.click(await view.findByRole("button", { name: "Simulate admitted acceptance" }));
  expect(view.container.querySelector(".status-banner[data-tone=success]")).not.toBeNull();
  return view;
};
it("control: equivalent requester refresh can retain own acceptance feedback", async () => {
  const view = await start();
  audit.context = { ...audit.context! };
  view.rerender(shown("actor-a-token", 1));
  expect(view.container.querySelector(".status-banner[data-tone=success]")).not.toBeNull();
});
it("a new actor/session cannot inherit the previous actor acceptance feedback", async () => {
  const view = await start();
  audit.context = {
    ...audit.context!,
    subject: { ...audit.context!.subject, actorId: "90000000-0000-4000-8000-000000000099" },
    links: audit.context!.links.filter((link) => new Set<string>(["OPERATIONS"]).has(link.labelId)),
  };
  view.rerender(shown("actor-b-token", 2));
  expect(
    view.getByRole("heading", {
      name: "Case detail",
      level: 1,
    }),
  ).toBeVisible();
  expect(view.container.querySelector(".status-banner[data-tone=success]")).toBeNull();
});

it("cannot revive prior feedback on actor A to B to A in the same session", async () => {
  const view = await start();
  const original = audit.context!;
  audit.context = {
    ...original,
    subject: { ...original.subject, actorId: "90000000-0000-4000-8000-000000000099" },
  };
  view.rerender(shown("actor-a-token", 1));
  expect(view.container.querySelector(".status-banner[data-tone=success]")).toBeNull();
  audit.context = original;
  view.rerender(shown("actor-a-token", 1));
  expect(view.container.querySelector(".status-banner[data-tone=success]")).toBeNull();
});
it("masks acceptance during unverified context and after installation replacement", async () => {
  const view = await start();
  const original = audit.context!;
  audit.context = null;
  view.rerender(shown("renewed-token", 2));
  expect(view.container.querySelector(".status-banner[data-tone=success]")).toBeNull();
  audit.context = {
    ...original,
    subject: { ...original.subject, installationId: "90000000-0000-4000-8000-000000000099" },
  };
  view.rerender(shown("renewed-token", 2));
  expect(view.container.querySelector(".status-banner[data-tone=success]")).toBeNull();
});
it.each(["anonymous", "failure"] as const)("does not revive acceptance after %s", async (kind) => {
  const view = await start();
  const state: SessionState =
    kind === "anonymous"
      ? { kind, token: null, message: null, epoch: 2 }
      : { kind, message: { kind: "local", reason: "unreachable" }, epoch: 2 };
  view.rerender(sessionView(state));
  expect(view.container.querySelector(".status-banner[data-tone=success]")).toBeNull();
  view.rerender(shown("actor-a-token", 3));
  expect(view.container.querySelector(".status-banner[data-tone=success]")).toBeNull();
});
it("ignores a late acceptance callback after an owner transition", async () => {
  const view = await start();
  const late = audit.callbacks.at(-1)!;
  audit.context = {
    ...audit.context!,
    subject: { ...audit.context!.subject, actorId: "90000000-0000-4000-8000-000000000099" },
  };
  view.rerender(shown("actor-b-token", 2));
  const before = location.href;
  late(audit.receipt!, "10000000-0000-7000-8000-000000000001");
  expect(view.container.querySelector(".status-banner[data-tone=success]")).toBeNull();
  expect(location.href).toBe(before);
});

it("keeps that the change was recorded while access is confirmed again", async () => {
  const view = await start();
  const original = audit.context!;
  audit.context = null;
  view.rerender(shown("actor-a-token", 1));
  expect(view.container.querySelector(".status-banner[data-tone=success]")).not.toBeNull();
  audit.context = { ...original };
  view.rerender(shown("actor-a-token", 1));
  expect(view.container.querySelector(".status-banner[data-tone=success]")).not.toBeNull();
});

it("moves the focus to a recorded change only once access is confirmed", async () => {
  const view = await start();
  const original = audit.context!;
  const banner = () => view.container.querySelector(".status-banner[data-tone=success]");
  const accept = view.getByRole("button", { name: "Simulate admitted acceptance" });
  audit.context = null;
  view.rerender(shown("actor-a-token", 1));
  await act(async () => {
    accept.focus();
    audit.callbacks.at(-1)!(audit.receipt!, "10000000-0000-7000-8000-000000000002");
    await new Promise((resolve) => {
      setTimeout(resolve, 100);
    });
  });
  expect(banner()).not.toBeNull();
  expect(banner()).not.toHaveFocus();
  audit.context = { ...original };
  view.rerender(shown("actor-a-token", 1));
  await waitFor(() => {
    expect(banner()).toHaveFocus();
  });
});

it("does not restore prior acceptance after known case access is removed and later returns", async () => {
  const view = await start();
  const original = audit.context!;
  audit.context = {
    ...original,
    links: original.links.filter((link) => new Set<string>(["OPERATIONS"]).has(link.labelId)),
  };
  view.rerender(shown("actor-a-token", 1));
  expect(view.container.querySelector(".status-banner[data-tone=success]")).toBeNull();
  audit.context = original;
  view.rerender(shown("actor-a-token", 1));
  expect(view.container.querySelector(".status-banner[data-tone=success]")).toBeNull();
});

it("does not restore prior acceptance after a definite session refusal and fresh successful context", async () => {
  const view = await start();
  const original = audit.context!;
  audit.context = null;
  audit.refused = true;
  view.rerender(shown("actor-a-token", 1));
  expect(view.container.querySelector(".status-banner[data-tone=success]")).toBeNull();
  audit.refused = false;
  audit.context = original;
  view.rerender(shown("actor-a-token", 1));
  expect(view.container.querySelector(".status-banner[data-tone=success]")).toBeNull();
});
