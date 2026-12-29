import { withReviewContext } from "../support/review-context.fixtures";
import { operationAffordance } from "../support/affordances.fixtures";
import { humanReadReply } from "../support/human-read-reply.fixtures";
import { pendingLookup } from "../support/operation-lookup.fixtures";
import { reviewConfirm, waitForReviewConfirm } from "../support/review-controls";
import { preview as preparedPreview } from "../support/operation-hook.fixtures";
import { act } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { expect, it, vi } from "vitest";
import type { SessionState } from "../../src/session/useSession";
import { App } from "../../src/shell/App";
import { render, screen, waitFor } from "../support/presentation-test-support";
import { stubDashboardContext } from "../support/dashboard-context.fixtures";
import { mockEndpoint } from "../support/endpoint-mocks";
import { workBasis } from "../support/inputs";
import { fillRegistrationInputs } from "../support/registration-inputs.fixtures";
import { service, type ApiResult, type ServiceResponse } from "../../src/api/service";
const session = vi.hoisted(() => ({
  state: { kind: "authenticated", token: "first-token", epoch: 0 } as SessionState,
}));
vi.mock("../../src/session/useSession", () => ({
  useSession: () => ({
    state: session.state,
    logout: () => Promise.resolve(),
    refreshAfterTermination: vi.fn(),
    refresh: () => Promise.resolve(),
    end: { phase: { kind: "OPEN" }, confirm: vi.fn() },
  }),
}));
it("the persistent App masks a replaced session's authored registration and permits fresh authoring after discard", async () => {
  session.state = { kind: "authenticated", token: "first-token", epoch: 0 };
  const context = stubDashboardContext();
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
  const preview = vi
    .spyOn(service, "preview")
    .mockReturnValue(Promise.withResolvers<never>().promise);
  const user = userEvent.setup();
  const view = render(<App />);
  await user.click(await screen.findByRole("link", { name: "Open a case" }));
  await screen.findByRole("textbox", { name: "Policy number" });
  fillRegistrationInputs({
    caseReference: "CC-BPJK-NZFS-D0WQ-EPJX-53",
    policyNumber: "AUTHORED_REFRESH_CANARY",
  });
  const pending = Promise.withResolvers<ApiResult<ServiceResponse<"context">>>();
  const [initial] = context.mock.results;
  if (initial === undefined || initial.type !== "return") {
    throw new Error("The initial context read must return its independent fixture");
  }
  const original = initial.value;
  context.mockReturnValueOnce(pending.promise);
  session.state = { kind: "authenticated", token: "renewed-token", epoch: 1 };
  view.rerender(<App />);
  await waitFor(() => {
    expect(context).toHaveBeenCalledTimes(2);
  });
  expect(document.body).not.toHaveTextContent("AUTHORED_REFRESH_CANARY");
  await act(async () => {
    pending.resolve(await original);
    await pending.promise;
  });
  expect(screen.queryByRole("textbox", { name: "Policy number" })).toBeNull();
  expect(preview).not.toHaveBeenCalled();
  await user.click(screen.getByRole("link", { name: /^Cases(?: \d+)?$/u }));
  const discard = screen.queryByRole("button", { name: "Discard and leave" });
  if (discard !== null) {
    await user.click(discard);
  }
  await user.click(await screen.findByRole("link", { name: "Open a case" }));
  expect(await screen.findByRole("textbox", { name: "Policy number" })).toHaveValue("");
  expect(preview).not.toHaveBeenCalled();
});

it("masks a prior session’s private uncertain request and recovers only its identity through the new session", async () => {
  session.state = { kind: "authenticated", token: "first-token", epoch: 0 };
  const context = stubDashboardContext();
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
  vi.spyOn(service, "preview").mockImplementation((prepared) => {
    const reply = preparedPreview(prepared);
    if (reply.kind !== "outcome" || reply.value.outcome.kind !== "REVIEWED") {
      throw new Error("Current review required");
    }
    return Promise.resolve({
      ...reply,
      value: {
        ...reply.value,
        outcome: {
          kind: "REVIEWED",
          review: withReviewContext({
            ...reply.value.outcome.review,
            document: {
              ...reply.value.outcome.review.document,
              basis: { kind: "SNAPSHOT", observation: workBasis },
            },
          }),
        },
      },
    });
  });
  const previousLookup = Promise.withResolvers<Awaited<ReturnType<typeof service.operationGet>>>();
  const lookup = vi
    .spyOn(service, "operationGet")
    .mockImplementation((operationId, credential) =>
      credential === "first-token"
        ? previousLookup.promise
        : Promise.resolve(pendingLookup(operationId)),
    );
  const execute = vi.spyOn(service, "execute").mockResolvedValue({
    kind: "deliveryFailure",
    notice: { kind: "local", reason: "unreachable" },
    dispatched: true,
  });
  const user = userEvent.setup();
  const view = render(<App />);
  await user.click(await screen.findByRole("link", { name: "Open a case" }));
  await screen.findByRole("textbox", { name: "Policy number" });
  fillRegistrationInputs({ policyNumber: "UNCERTAIN_OWNER_CANARY" });
  await user.click(screen.getByRole("button", { name: "Review changes" }));
  await waitForReviewConfirm();
  await user.click(reviewConfirm());
  await screen.findByRole("button", { name: "Send again" });
  expect(document.body).not.toHaveTextContent("UNCERTAIN_OWNER_CANARY");
  const [firstExecution] = execute.mock.calls;
  if (firstExecution === undefined) {
    throw new Error("The controlled uncertain request must be dispatched");
  }
  const [original] = firstExecution;
  expect(original.input.inputs).toHaveProperty("field:policyNumber", "UNCERTAIN_OWNER_CANARY");
  // Hold the old reply so replacing the session exercises cancellation before any retry backoff.
  const previousSignal = await waitFor(() => {
    const call = lookup.mock.calls.find(
      ([operationId, credential]) =>
        credential === "first-token" && operationId === original.input.operationId,
    );
    if (call?.[3] === undefined) {
      throw new Error("The original session must start its identity lookup with a signal");
    }
    return call[3];
  });
  expect(previousSignal.aborted).toBe(false);
  const pending = Promise.withResolvers<ApiResult<ServiceResponse<"context">>>();
  const [first] = context.mock.results;
  if (first === undefined || first.type !== "return") {
    throw new Error("A verified initial owner is required");
  }
  context.mockReturnValueOnce(pending.promise);
  session.state = { kind: "authenticated", token: "renewed-token", epoch: 1 };
  view.rerender(<App />);
  await waitFor(() => {
    expect(context).toHaveBeenCalledTimes(2);
  });
  expect(document.body).not.toHaveTextContent("UNCERTAIN_OWNER_CANARY");
  expect(document.body).not.toHaveTextContent(original.input.operationId);
  expect(screen.queryByRole("button", { name: "Send again" })).toBeNull();
  await waitFor(() => {
    expect(previousSignal.aborted).toBe(true);
  });
  await act(async () => {
    pending.resolve(await first.value);
    await pending.promise;
  });
  await waitFor(() => {
    expect(
      lookup.mock.calls.some(
        ([operationId, credential]) =>
          credential === "renewed-token" && operationId === original.input.operationId,
      ),
    ).toBe(true);
  });
  await act(async () => {
    previousLookup.resolve(pendingLookup(original.input.operationId));
    await previousLookup.promise;
  });
  expect(document.body).not.toHaveTextContent("UNCERTAIN_OWNER_CANARY");
  expect(screen.queryByRole("button", { name: "Send again" })).toBeNull();
  expect(execute).toHaveBeenCalledOnce();
});
