import {
  installationActions,
  requesterLinks,
  activeRequester,
} from "../support/human-requester.fixtures";
import { operationAffordance } from "../support/affordances.fixtures";
import { humanReadReply } from "../support/human-read-reply.fixtures";

import { act } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, expect, it, vi } from "vitest";
import { App } from "../../src/shell/App";
import { render, screen, waitFor } from "../support/presentation-test-support";
import { stubViewCounts } from "../support/dashboard-context.fixtures";
import { mockEndpoint } from "../support/endpoint-mocks";
import { workBasis, registration } from "../support/inputs";
import { service, type ApiResult, type ServiceResponse } from "../../src/api/service";
import { consumerContractIdentity } from "@contracts/client";
import { preview as reviewed } from "../support/operation-hook.fixtures";

const contextReply = (
  offered: boolean,
  scopedRegistrar = false,
): ApiResult<ServiceResponse<"context">> => ({
  kind: "outcome",
  status: 200,
  value: humanReadReply("context", {
    ...activeRequester,
    basis: { kind: "SNAPSHOT", observation: workBasis },
    screen: {
      regions: [
        {
          role: "IDENTITY",
          content: {
            kind: "ENTRIES",
            entries: [
              {
                key: "roles",
                labelId: "field.role.label",
                prominence: "PRIMARY",
                value: {
                  kind: "CODES",
                  vocabulary: "role",
                  tokens: [offered || scopedRegistrar ? "CASE_REGISTRAR" : "CASE_READER"],
                },
              },
            ],
          },
        },
      ],
    },
    actions: installationActions(offered ? ["case.open"] : []),
    links: requesterLinks(["CASES", "OPERATIONS"], offered ? ["case.open"] : []),
  }),
});
beforeEach(() => {
  vi.spyOn(service, "session").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: {
      outcome: {
        view: { regions: [] },
        kind: "SUCCEEDED",
        data: {
          authenticated: true,
          contractIdentity: consumerContractIdentity,
          antiforgeryToken: "current-offer-token",
          sessionName: "a".repeat(64),
        },
      },
    },
  });
  stubViewCounts();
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
  mockEndpoint("case.summary").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: humanReadReply("case.summary", {
      screen: { regions: [] },
      subject: { kind: "LIST" },
      actions: [],
      links: [],
      history: null,
      nextCursor: null,
      basis: { kind: "SNAPSHOT", observation: workBasis },
      disclosure: "CURRENT",
    }),
  });
});
let resumeTime = 0;
const freshContext = async (
  mock: ReturnType<typeof mockEndpoint<"context">>,
  offered: boolean,
  scopedRegistrar = false,
) => {
  const before = mock.mock.calls.length;
  mock.mockResolvedValue(contextReply(offered, scopedRegistrar));
  resumeTime += 30_000;
  const now = vi.spyOn(performance, "now").mockReturnValue(resumeTime);
  try {
    vi.useFakeTimers({ toFake: ["requestAnimationFrame", "cancelAnimationFrame"] });
    try {
      await act(async () => {
        window.dispatchEvent(new Event("focus"));
        await vi.advanceTimersByTimeAsync(32);
      });
    } finally {
      vi.useRealTimers();
    }
    await waitFor(() => {
      expect(mock).toHaveBeenCalledTimes(before + 1);
    });
    await act(() => Promise.resolve());
  } finally {
    now.mockRestore();
  }
};
vi.setConfig({ testTimeout: 60_000 });
/**
 * Loading the page and filling in the form prepare a test and are not what it checks. They take a
 * second of work, so they have room on a busy computer. What follows keeps the usual limits.
 */
const opening = { timeout: 30_000 };
const openDraft = async () => {
  const user = userEvent.setup();
  await user.click(await screen.findByRole("link", { name: "Open a case" }, opening));
  const claimant = await screen.findByRole("textbox", { name: "Policy number" }, opening);
  await user.type(claimant, "Owned creation draft");
  const date = screen.getByRole("group", { name: "Incident date" });
  const day = date.querySelector<HTMLElement>('[data-type="day"]');
  if (day === null) {
    throw new Error("The real segmented date entry is required.");
  }
  await user.click(day);
  await user.keyboard("12");
  return { user, claimant, day };
};
const completeRegistration = async (user: ReturnType<typeof userEvent.setup>) => {
  for (const [name, value] of Object.entries(registration())) {
    if (value === null) {
      continue;
    }
    const control = document.querySelector<HTMLElement>(`[data-field-name="${name}"]`);
    if (control === null) {
      throw new Error("An actual catalog field is required.");
    }
    if (name === "incidentDate" || name === "receivedDate") {
      const [year, month, day] = value.split("-");
      for (const [part, text] of [
        ["year", year!],
        ["month", month!],
        ["day", day!],
      ]) {
        const segment = control.querySelector<HTMLElement>(`[data-type="${part}"]`);
        if (segment === null) {
          throw new Error("The actual segmented calendar is required.");
        }
        await user.click(segment);
        await user.keyboard(text!);
      }
    } else {
      await user.clear(control);
      await user.paste(value);
      if (control.getAttribute("role") === "combobox") {
        await user.tab();
      }
    }
  }
};
it.each([false, true])(
  "uses the current OPEN offer without discarding owned partial input; scoped registrar=%j",
  async (scopedRegistrar) => {
    const context = mockEndpoint("context").mockResolvedValue(contextReply(true));
    const preview = vi
      .spyOn(service, "preview")
      .mockImplementation((prepared) => Promise.resolve(reviewed(prepared)));
    const execute = vi.spyOn(service, "execute").mockResolvedValue({
      kind: "deliveryFailure",
      notice: { kind: "local", reason: "invalidInput" },
      dispatched: false,
    });
    render(<App />);
    await openDraft();
    const review = screen.getByRole("button", { name: "Review changes" });
    expect(review).not.toBeDisabled();
    await freshContext(context, false, scopedRegistrar);
    expect(screen.queryByRole("textbox", { name: "Case reference" })).toBeNull();
    expect(screen.queryByRole("textbox", { name: "Policy number" })).toBeNull();
    expect(document.querySelector("button[data-confirm-operation]")).toBeNull();
    expect(preview).not.toHaveBeenCalled();
    expect(execute).not.toHaveBeenCalled();
    await freshContext(context, true);
    expect(await screen.findByRole("textbox", { name: "Policy number" })).toHaveValue(
      "Owned creation draft",
    );
    expect(
      screen.getByRole("group", { name: "Incident date" }).querySelector('[data-type="day"]'),
    ).toHaveAttribute("aria-valuenow", "12");
    expect(screen.getByRole("button", { name: "Review changes" })).not.toBeDisabled();
    expect(preview).not.toHaveBeenCalled();
    expect(execute).not.toHaveBeenCalled();
  },
);
it("hides a review while its action is not offered and asks for it again before it returns", async () => {
  const context = mockEndpoint("context").mockResolvedValue(contextReply(true));
  const preview = vi
    .spyOn(service, "preview")
    .mockImplementation((prepared) => Promise.resolve(reviewed(prepared)));
  const execute = vi.spyOn(service, "execute").mockResolvedValue({
    kind: "deliveryFailure",
    notice: { kind: "local", reason: "invalidInput" },
    dispatched: false,
  });
  render(<App />);
  const { user } = await openDraft();
  await completeRegistration(user);
  await user.click(screen.getByRole("button", { name: "Review changes" }));
  await waitFor(() => {
    expect(document.querySelector("button[data-confirm-operation]")).not.toBeNull();
  });
  const prepared = preview.mock.calls[0]?.[0];
  if (prepared === undefined) {
    throw new Error("An actual reviewed request is required.");
  }
  const confirm = screen.getByRole("button", { name: "Open a case" });
  expect(confirm).not.toBeDisabled();
  await freshContext(context, false);
  expect(confirm.isConnected).toBe(false);
  expect(document.querySelector("button[data-confirm-operation]")).toBeNull();
  expect(execute).not.toHaveBeenCalled();
  expect(preview).toHaveBeenCalledOnce();
  await freshContext(context, true);
  await waitFor(() => {
    expect(document.querySelector("button[data-confirm-operation]")).not.toBeNull();
  });
  expect(preview).toHaveBeenCalledTimes(2);
  expect(preview.mock.calls[1]?.[0]).toBe(prepared);
  expect(execute).not.toHaveBeenCalled();
});
it("does not restore masked creation entry from a fresh no-OPEN observation, then restores on fresh OPEN", async () => {
  const context = mockEndpoint("context").mockResolvedValue(contextReply(true));
  const preview = vi.spyOn(service, "preview").mockImplementation((prepared) =>
    Promise.resolve({
      kind: "outcome",
      status: 200,
      value: {
        representation: "HUMAN",
        operationId: prepared.input.operationId,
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
      },
    }),
  );
  const execute = vi.spyOn(service, "execute").mockResolvedValue({
    kind: "deliveryFailure",
    notice: { kind: "local", reason: "invalidInput" },
    dispatched: false,
  });
  render(<App />);
  const { user } = await openDraft();
  // The refusal has the page asked again, and that answer no longer offers a new case.
  context.mockResolvedValue(contextReply(false));
  await user.click(screen.getByRole("button", { name: "Review changes" }));
  await waitFor(() => {
    expect(screen.queryByRole("group", { name: "Incident date" })).toBeNull();
  });
  await freshContext(context, false);
  expect(screen.queryByRole("group", { name: "Incident date" })).toBeNull();
  expect(preview).toHaveBeenCalledOnce();
  expect(execute).not.toHaveBeenCalled();
  await freshContext(context, true);
  const date = await screen.findByRole("group", { name: "Incident date" });
  await waitFor(() => {
    expect(date.querySelector('[data-type="day"]')).toHaveAttribute("aria-valuenow", "12");
  });
  expect(screen.getByRole("button", { name: "Review changes" })).not.toBeDisabled();
  expect(preview).toHaveBeenCalledOnce();
  expect(execute).not.toHaveBeenCalled();
});
it("retains owned local creation fields through Settings while the unavailable OPEN surface stays masked", async () => {
  const context = mockEndpoint("context").mockResolvedValue(contextReply(true));
  const preview = vi
    .spyOn(service, "preview")
    .mockImplementation((prepared) => Promise.resolve(reviewed(prepared)));
  const execute = vi.spyOn(service, "execute").mockResolvedValue({
    kind: "deliveryFailure",
    notice: { kind: "local", reason: "invalidInput" },
    dispatched: false,
  });
  render(<App />);
  const { user } = await openDraft();
  const claimant = screen.getByRole("textbox", { name: "Policy number" });
  await user.type(claimant, " revised{Enter}");
  await freshContext(context, false);
  expect(screen.queryByRole("textbox", { name: "Policy number" })).toBeNull();
  expect(preview).not.toHaveBeenCalled();
  expect(execute).not.toHaveBeenCalled();
  await user.click(screen.getByRole("button", { name: /^Account(?: · |$)/u }));
  await user.click(screen.getByRole("menuitem", { name: "Settings" }));
  await screen.findByRole("heading", { name: "Settings", level: 1 });
  await user.click(screen.getByRole("button", { name: "Close" }));
  expect(screen.queryByRole("textbox", { name: "Policy number" })).toBeNull();
  await freshContext(context, true);
  expect(screen.getByRole("textbox", { name: "Policy number" })).toHaveValue(
    "Owned creation draft revised",
  );
  expect(
    screen.getByRole("group", { name: "Incident date" }).querySelector('[data-type="day"]'),
  ).toHaveAttribute("aria-valuenow", "12");
  expect(document.querySelector('input[name="field:incidentDate"]')).toHaveValue("");
  expect(screen.getByRole("button", { name: "Review changes" })).not.toBeDisabled();
  expect(preview).not.toHaveBeenCalled();
  expect(execute).not.toHaveBeenCalled();
});
it("keeps creation authoring locked during preparation, submission and an unknown outcome", async () => {
  const context = mockEndpoint("context").mockResolvedValue(contextReply(true));
  const preparing = Promise.withResolvers<Awaited<ReturnType<typeof service.preview>>>();
  const submitting = Promise.withResolvers<Awaited<ReturnType<typeof service.execute>>>();
  const preview = vi
    .spyOn(service, "preview")
    .mockReturnValueOnce(preparing.promise)
    .mockImplementation((prepared) => Promise.resolve(reviewed(prepared)));
  const execute = vi.spyOn(service, "execute").mockReturnValue(submitting.promise);
  render(<App />);
  const { user } = await openDraft();
  await completeRegistration(user);
  await user.click(screen.getByRole("button", { name: "Review changes" }));
  expect(screen.getByRole("textbox", { name: "Policy number" })).toBeDisabled();
  await freshContext(context, false);
  expect(screen.queryByRole("textbox", { name: "Policy number" })).toBeNull();
  const prepared = preview.mock.calls[0]?.[0];
  if (prepared === undefined) {
    throw new Error("An actual prepared request is required.");
  }
  await act(async () => {
    preparing.resolve(reviewed(prepared));
    await preparing.promise;
  });
  // The review arrived while its facts were hidden, so it is asked for again before it is shown.
  expect(preview).toHaveBeenCalledOnce();
  await freshContext(context, true);
  await waitFor(() => {
    expect(preview).toHaveBeenCalledTimes(2);
  });
  expect(preview.mock.calls[1]?.[0]).toBe(prepared);
  const confirm = await screen.findByRole("button", { name: "Open a case" });
  await user.click(confirm);
  expect(execute).toHaveBeenCalledOnce();
  expect(screen.queryByRole("textbox", { name: "Policy number" })).toBeNull();
  await act(async () => {
    submitting.resolve({
      kind: "deliveryFailure",
      notice: { kind: "local", reason: "unreachable" },
    });
    await submitting.promise;
  });
  await waitFor(() => {
    expect(screen.getByRole("dialog")).toHaveTextContent("could not confirm");
  });
  await freshContext(context, false);
  expect(screen.queryByRole("textbox", { name: "Policy number" })).toBeNull();
  expect(preview).toHaveBeenCalledTimes(2);
  expect(execute).toHaveBeenCalledOnce();
});
