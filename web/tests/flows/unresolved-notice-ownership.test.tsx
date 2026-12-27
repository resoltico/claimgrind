import { absentLookup, pendingLookup, refusedLookup } from "../support/operation-lookup.fixtures";
import { RecoveryProvider } from "../../src/recovery/RecoveryContext";
import userEvent from "@testing-library/user-event";
import { useDisplayGeneration, useEndpointCache } from "../../src/hooks/EndpointProvider";
import { leaseClock } from "../support/lease-clock";
import { navigate } from "../../src/routing/navigation";
import type { Screen, HumanDocument } from "@contracts/client";
import { act, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { render, screen } from "../support/presentation-test-support";
import { RequesterContext } from "../../src/hooks/useRequesterContext";
import { SessionContext } from "../../src/session/SessionContext";
import { JournalContext } from "../../src/recovery/JournalContext";
import { activeRequester as requester } from "../support/human-requester.fixtures";
import { UnresolvedNotice } from "../../src/features/operation/UnresolvedNotice";
import { service } from "../../src/api/service";
import { pending } from "../support/operation-hook.fixtures";
import {
  testJournal,
  recoveryRecord,
  recoveryScope,
  clearRecoveryFixtures,
} from "../support/recovery.fixtures";
import type { RecoveryJournal, RecoveryRecord } from "../../src/protocol/recoveryJournal";

afterEach(() => {
  vi.restoreAllMocks();
  clearRecoveryFixtures();
});
const Invalidate = () => {
  const cache = useEndpointCache();
  const generation = useDisplayGeneration();
  return (
    <button
      data-generation={generation}
      onClick={() => {
        cache?.invalidate();
      }}
    >
      Refresh authoritative reads
    </button>
  );
};
const view = (
  context: typeof requester | null,
  credential = "token",
  epoch = 0,
  journal: RecoveryJournal = testJournal,
  /** Whoever the page belongs to. A mask leaves them known while their access is confirmed. */
  owner = context,
) => (
  <SessionContext
    value={{
      state: { kind: "authenticated", token: credential, epoch },
      logout: () => Promise.resolve(),
      refreshAfterTermination: vi.fn(),
      refresh: () => Promise.resolve(),
    }}
  >
    <JournalContext value={journal}>
      <RequesterContext value={context}>
        <RecoveryProvider
          identity={
            owner === null
              ? null
              : {
                  actorId: owner.subject.actorId,
                  installationId: owner.subject.installationId,
                  credential,
                  sessionEpoch: epoch,
                  serviceOrigin: location.origin,
                }
          }
        >
          <UnresolvedNotice showEmpty />
          <Invalidate />
        </RecoveryProvider>
      </RequesterContext>
    </JournalContext>
  </SessionContext>
);

it("automatically checks and clears final absence without resubmitting a change", async () => {
  const record = recoveryRecord();
  await testJournal.put(record);
  const get = vi.spyOn(service, "operationGet").mockResolvedValue(absentLookup(record.operationId));
  const execute = vi.spyOn(service, "execute");
  render(view(requester));
  await waitFor(async () => {
    expect(await testJournal.list(recoveryScope)).toEqual([]);
  });
  expect(get).toHaveBeenCalledExactlyOnceWith(
    record.operationId,
    "token",
    record.installationId,
    expect.any(AbortSignal),
  );
  expect(execute).not.toHaveBeenCalled();
  expect(document.querySelector('[data-state="NOT_RECORDED"]')).toBeVisible();
  expect(screen.queryByRole("button", { name: "Check now" })).toBeNull();
  expect(screen.queryByRole("button", { name: "Send again" })).toBeNull();
  expect(
    await screen.findByText(
      "This change was not recorded in the current history. After a restore, ask the operator to confirm coverage of the earlier outcome before repeating the change.",
    ),
  ).toBeVisible();
});

it("shows the deadline and repeats pending checks until a final answer", async () => {
  const record = recoveryRecord();
  await testJournal.put(record);
  const get = vi
    .spyOn(service, "operationGet")
    .mockResolvedValue(absentLookup(record.operationId))
    .mockResolvedValueOnce(pendingLookup(record.operationId));
  render(view(requester));
  await screen.findByText("Checking whether the change was recorded. Final answer by:");
  expect(document.querySelector('time[datetime="2026-11-07T10:10:00.000000Z"]')).not.toBeNull();
  expect(await testJournal.list(recoveryScope)).toEqual([record]);
  expect(document.querySelector('[data-state="CHECKING"]')).toBeVisible();
  expect(screen.queryByRole("link", { name: "Open case" })).toBeNull();
  expect(screen.queryByRole("button", { name: "Send again" })).toBeNull();
  await waitFor(
    async () => {
      expect(await testJournal.list(recoveryScope)).toEqual([]);
    },
    { timeout: 2500 },
  );
  expect(get).toHaveBeenCalledTimes(2);
});

it("keeps a pending read owned through an equivalent requester refresh", async () => {
  const record = recoveryRecord();
  await testJournal.put(record);
  const gate = pending<Awaited<ReturnType<typeof service.operationGet>>>();
  const get = vi.spyOn(service, "operationGet").mockReturnValue(gate.promise);
  const rendered = render(view(requester));
  await waitFor(() => {
    expect(get).toHaveBeenCalledTimes(1);
  });
  rendered.rerender(view({ ...requester }));
  await act(async () => {
    gate.finish(absentLookup(record.operationId));
    await gate.promise;
  });
  await waitFor(async () => {
    expect(await testJournal.list(recoveryScope)).toEqual([]);
  });
  expect(get).toHaveBeenCalledTimes(1);
});

it("aborts an old owner's read and ignores its completion after an account change", async () => {
  const record = recoveryRecord();
  await testJournal.put(record);
  const gate = pending<Awaited<ReturnType<typeof service.operationGet>>>();
  const get = vi.spyOn(service, "operationGet").mockReturnValue(gate.promise);
  const rendered = render(view(requester));
  await waitFor(() => {
    expect(get).toHaveBeenCalledTimes(1);
  });
  const signal = get.mock.calls[0]![3]!;
  rendered.rerender(
    view(
      {
        ...requester,
        subject: { ...requester.subject, actorId: "20000000-0000-4000-8000-000000000099" },
      },
      "other",
      1,
    ),
  );
  expect(signal.aborted).toBe(true);
  await act(async () => {
    gate.finish(absentLookup(record.operationId));
    await gate.promise;
  });
  expect(await testJournal.list(recoveryScope)).toEqual([record]);
  expect(screen.queryByText(record.operationId)).toBeNull();
});

it("an A to B to A transition cannot revive an earlier completion", async () => {
  const record = recoveryRecord();
  await testJournal.put(record);
  const old = pending<Awaited<ReturnType<typeof service.operationGet>>>();
  const fresh = pending<Awaited<ReturnType<typeof service.operationGet>>>();
  const get = vi
    .spyOn(service, "operationGet")
    .mockReturnValueOnce(old.promise)
    .mockReturnValue(fresh.promise);
  const rendered = render(view(requester));
  await waitFor(() => {
    expect(get).toHaveBeenCalledTimes(1);
  });
  rendered.rerender(view(null, "token", 1));
  rendered.rerender(view(requester, "token", 2));
  await waitFor(() => {
    expect(get).toHaveBeenCalledTimes(2);
  });
  await act(async () => {
    old.finish(absentLookup(record.operationId));
    await old.promise;
  });
  expect(await testJournal.list(recoveryScope)).toEqual([record]);
  await act(async () => {
    fresh.finish(absentLookup(record.operationId));
    await fresh.promise;
  });
  await waitFor(async () => {
    expect(await testJournal.list(recoveryScope)).toEqual([]);
  });
});

it("unmount aborts a passive read without clearing its saved attempt", async () => {
  const record = recoveryRecord();
  await testJournal.put(record);
  const gate = pending<Awaited<ReturnType<typeof service.operationGet>>>();
  const get = vi.spyOn(service, "operationGet").mockReturnValue(gate.promise);
  const rendered = render(view(requester));
  await waitFor(() => {
    expect(get).toHaveBeenCalledTimes(1);
  });
  const signal = get.mock.calls[0]![3]!;
  rendered.unmount();
  expect(signal.aborted).toBe(true);
  await act(async () => {
    gate.finish(absentLookup(record.operationId));
    await gate.promise;
  });
  expect(await testJournal.list(recoveryScope)).toEqual([record]);
});

it("keeps a final identity when local cleanup fails", async () => {
  const record = recoveryRecord();
  await testJournal.put(record);
  vi.spyOn(service, "operationGet").mockResolvedValue(absentLookup(record.operationId));
  const journal: RecoveryJournal = {
    ...testJournal,
    remove: () => Promise.reject(new Error("storage unavailable")),
  };
  render(view(requester, "token", 0, journal));
  expect(await screen.findByRole("alert")).toHaveTextContent("The outcome is known");
  expect(await testJournal.list(recoveryScope)).toEqual([record]);
});

const receiptView: Screen = {
  regions: [
    {
      role: "IDENTITY",
      content: {
        kind: "ENTRIES",
        entries: [
          {
            key: "act",
            labelId: "label.action",
            prominence: "PRIMARY",
            value: { kind: "CODE", vocabulary: "task", token: "case.open" },
          },
          {
            key: "caseReference",
            labelId: "field.caseReference.label",
            prominence: "PRIMARY",
            value: { kind: "REFERENCE", value: "CC-9114-03WS-D48B-CH82-28" },
          },
          {
            key: "recordedAt",
            labelId: "label.recordedAt",
            prominence: "PRIMARY",
            value: { kind: "INSTANT", value: "2026-11-07T10:00:00.000000Z" },
          },
        ],
      },
    },
  ],
};
const savedReceipt: HumanDocument = {
  screen: receiptView,
  subject: { kind: "RECEIPT", operationId: "10000000-0000-7000-8000-000000000001" },
  actions: [],
  links: [
    {
      rel: "OPEN_CASE",
      labelId: "field.caseReference.label",
      link: {
        endpoint: "case.get",
        input: { target: { kind: "ID", caseId: recoveryRecord().operationId } },
      },
    },
    {
      rel: "FOLLOW_UP",
      labelId: "field.caseReference.label",
      link: {
        endpoint: "case.get",
        input: { target: { kind: "ID", caseId: recoveryRecord().operationId } },
      },
    },
  ],
  history: null,
  nextCursor: null,
  basis: {
    kind: "SNAPSHOT",
    observation: {
      observedAt: "2026-11-07T10:00:00.000000Z",
      businessDate: "2026-11-07",
      timeZone: "Etc/UTC",
    },
  },
  disclosure: "CURRENT",
};
const recorded = (byRequester = true) => ({
  kind: "outcome" as const,
  status: 200,
  value: {
    representation: "HUMAN" as const,
    operationId: recoveryRecord().operationId,
    outcome: { kind: "ACCEPTED" as const, document: savedReceipt, byRequester },
  },
});

it("retains a recorded card with Core facts, time and disclosed case navigation after cleanup", async () => {
  await testJournal.put({ ...recoveryRecord(), act: "case.void" });
  const get = vi.spyOn(service, "operationGet").mockResolvedValue(recorded());
  const execute = vi.spyOn(service, "execute");
  render(view(requester));
  const link = await screen.findByRole("link", { name: "Open case" });
  expect(link).toHaveAttribute("href", `/cases/id/${recoveryRecord().operationId}`);
  expect(document.querySelector('[data-state="RECORDED"]')).toBeVisible();
  expect(screen.getByText("CC-9114-03WS-D48B-CH82-28")).toBeVisible();
  expect(screen.getByText("Open a case")).toBeVisible();
  expect(screen.queryByText("Void case record")).toBeNull();
  expect(document.querySelector('time[datetime="2026-11-07T10:00:00.000000Z"]')).toBeVisible();
  await waitFor(async () => {
    expect(await testJournal.list(recoveryScope)).toEqual([]);
  });
  act(() => {
    globalThis.dispatchEvent(new Event("claimgrind-recovery-changed"));
  });
  expect(await screen.findByRole("link", { name: "Open case" })).toBeVisible();
  expect(get).toHaveBeenCalledTimes(1);
  expect(screen.queryByRole("button", { name: "Send again" })).toBeNull();
  await userEvent.click(link);
  expect(location.pathname).toBe(link.getAttribute("href"));
  act(() => {
    navigate("/cases");
  });
  expect(execute).not.toHaveBeenCalled();
});

it("does not attribute another actor's accepted identity or display its receipt", async () => {
  await testJournal.put(recoveryRecord());
  vi.spyOn(service, "operationGet").mockResolvedValue(recorded(false));
  render(view(requester));
  await waitFor(() => {
    expect(document.querySelector('[data-state="NOT_RECORDED"]')).toBeVisible();
  });
  expect(screen.queryByText("CC-9114-03WS-D48B-CH82-28")).toBeNull();
  expect(screen.queryByRole("link", { name: "Open case" })).toBeNull();
});

it.each(["WITHHELD", "ERASED"] as const)(
  "offers no case link when Core omits it from a %s receipt",
  async (disclosure) => {
    await testJournal.put(recoveryRecord());
    const reply = recorded();
    vi.spyOn(service, "operationGet").mockResolvedValue({
      ...reply,
      value: {
        ...reply.value,
        outcome: {
          ...reply.value.outcome,
          document: {
            ...savedReceipt,
            disclosure,
            screen: { regions: [] },
            links: savedReceipt.links.filter(
              (link) => link.rel !== "OPEN_CASE" && link.rel !== "FOLLOW_UP",
            ),
          },
        },
      },
    });
    render(view(requester));
    await waitFor(() => {
      expect(document.querySelector('[data-state="RECORDED"]')).toBeVisible();
    });
    expect(screen.queryByRole("link", { name: "Open case" })).toBeNull();
    expect(screen.queryByText("CC-9114-03WS-D48B-CH82-28")).toBeNull();
  },
);
it("uses the Core navigation handle for a withheld historical receipt without inferring permission from disclosure", async () => {
  await testJournal.put(recoveryRecord());
  const reply = recorded();
  vi.spyOn(service, "operationGet").mockResolvedValue({
    ...reply,
    value: {
      ...reply.value,
      outcome: {
        ...reply.value.outcome,
        document: {
          ...savedReceipt,
          disclosure: "WITHHELD",
          screen: { regions: [] },
          links: savedReceipt.links.filter((link) => link.rel !== "FOLLOW_UP"),
        },
      },
    },
  });
  render(view(requester));
  expect(await screen.findByRole("link", { name: "Open case" })).toHaveAttribute(
    "href",
    `/cases/id/${recoveryRecord().operationId}`,
  );
  expect(screen.queryByText("CC-9114-03WS-D48B-CH82-28")).toBeNull();
});

it("keeps a known recorded card through cleanup failure and retries identity cleanup without resending", async () => {
  const record = recoveryRecord();
  await testJournal.put(record);
  vi.spyOn(service, "operationGet").mockResolvedValue(recorded());
  const execute = vi.spyOn(service, "execute");
  const remove = vi
    .fn()
    .mockRejectedValueOnce(new Error("storage unavailable"))
    .mockImplementation((value: typeof record) => testJournal.remove(value));
  render(view(requester, "token", 0, { ...testJournal, remove }));
  expect(await screen.findByRole("alert")).toHaveTextContent("The outcome is known");
  expect(document.querySelector('[data-state="RECORDED"]')).toBeVisible();
  expect(await testJournal.list(recoveryScope)).toEqual([record]);
  await userEvent.click(screen.getByRole("button", { name: "Check now" }));
  await waitFor(async () => {
    expect(await testJournal.list(recoveryScope)).toEqual([]);
  });
  expect(screen.queryByRole("alert")).toBeNull();
  expect(document.querySelectorAll('[data-state="RECORDED"]')).toHaveLength(1);
  expect(execute).not.toHaveBeenCalled();
});

it.each(["actor", "installation", "epoch"])(
  "clears a disclosed result when %s changes",
  async (change) => {
    await testJournal.put(recoveryRecord());
    vi.spyOn(service, "operationGet").mockResolvedValue(recorded());
    const rendered = render(view(requester));
    await screen.findByRole("link", { name: "Open case" });
    await waitFor(async () => {
      expect(await testJournal.list(recoveryScope)).toEqual([]);
    });
    rendered.rerender(
      view(
        {
          ...requester,
          subject: {
            ...requester.subject,
            ...(change === "actor" ? { actorId: "20000000-0000-4000-8000-000000000099" } : {}),
            ...(change === "installation"
              ? { installationId: "90000000-0000-4000-8000-000000000099" }
              : {}),
          },
        },
        "token",
        change === "epoch" ? 1 : 0,
      ),
    );
    expect(screen.queryByText("CC-9114-03WS-D48B-CH82-28")).toBeNull();
    expect(screen.queryByRole("link", { name: "Open case" })).toBeNull();
  },
);

it("keeps under a mask that a change was recorded, and reads its receipt again", async () => {
  const record = recoveryRecord();
  await testJournal.put(record);
  const gate = pending<Awaited<ReturnType<typeof service.operationGet>>>();
  const get = vi
    .spyOn(service, "operationGet")
    .mockResolvedValueOnce(recorded())
    .mockReturnValueOnce(gate.promise);
  render(view(requester));
  await screen.findByRole("link", { name: "Open case" });
  await waitFor(async () => {
    expect(await testJournal.list(recoveryScope)).toEqual([]);
  });
  await userEvent.click(screen.getByRole("button", { name: "Refresh authoritative reads" }));
  expect(screen.queryByText("CC-9114-03WS-D48B-CH82-28")).toBeNull();
  expect(screen.queryByRole("link", { name: "Open case" })).toBeNull();
  expect(document.querySelector('[data-state="RECORDED"]')).toBeVisible();
  await userEvent.click(screen.getByRole("button", { name: "Technical details" }));
  expect(await screen.findByRole("dialog")).toHaveTextContent(record.operationId);
  await userEvent.click(screen.getByRole("button", { name: "Close" }));
  await act(async () => {
    gate.finish(recorded());
    await gate.promise;
  });
  expect(await screen.findByRole("link", { name: "Open case" })).toBeVisible();
  expect(get).toHaveBeenCalledTimes(2);
});

it("completes an in-flight identity check across invalidation without surfacing its older receipt", async () => {
  await testJournal.put(recoveryRecord());
  const gate = pending<Awaited<ReturnType<typeof service.operationGet>>>();
  const get = vi
    .spyOn(service, "operationGet")
    .mockReturnValueOnce(gate.promise)
    // The receipt that may be shown now is asked for separately.
    .mockReturnValue(Promise.withResolvers<never>().promise);
  render(view(requester));
  await waitFor(() => {
    expect(get).toHaveBeenCalledTimes(1);
  });
  await userEvent.click(screen.getByRole("button", { name: "Refresh authoritative reads" }));
  await act(async () => {
    gate.finish(recorded());
    await gate.promise;
  });
  await waitFor(async () => {
    expect(await testJournal.list(recoveryScope)).toEqual([]);
  });
  // The record is gone before the page has drawn that and asks for the receipt.
  await waitFor(() => {
    expect(get).toHaveBeenCalledTimes(2);
  });
  expect(document.querySelector('[data-state="RECORDED"]')).toBeVisible();
  expect(screen.queryByText("CC-9114-03WS-D48B-CH82-28")).toBeNull();
  expect(screen.queryByRole("link", { name: "Open case" })).toBeNull();
});

describe("a recorded card on screen", () => {
  const reference = "CC-9114-03WS-D48B-CH82-28";
  const generation = () =>
    screen.getByRole("button", { name: "Refresh authoritative reads" }).dataset["generation"];
  const start = async () => {
    const clock = leaseClock();
    await testJournal.put(recoveryRecord());
    const get = vi.spyOn(service, "operationGet").mockResolvedValue(recorded());
    render(view(requester));
    await screen.findByText(reference);
    await waitFor(async () => {
      expect(await testJournal.list(recoveryScope)).toEqual([]);
    });
    return { clock, get, shown: generation() };
  };
  const seen = async (get: { mock: { calls: ReadonlyArray<unknown> } }, count: number) => {
    await waitFor(
      () => {
        expect(get.mock.calls).toHaveLength(count);
      },
      { timeout: 2_500 },
    );
    await act(() => Promise.resolve());
  };

  it("is renewed with the page and keeps its place", async () => {
    const { clock, get, shown } = await start();
    const text = screen.getByText(reference);
    for (let round = 0; round < 5; round += 1) {
      clock.pass(12_200);
      await seen(get, round + 2);
      expect(text).toBeVisible();
    }
    expect(generation()).toBe(shown);
    expect(get).toHaveBeenCalledTimes(6);
  });

  it("hides its receipt alone after 15 seconds without an answer", async () => {
    const { clock, get, shown } = await start();
    get.mockResolvedValue({
      kind: "deliveryFailure",
      notice: { kind: "local", reason: "unreachable" },
    });
    clock.pass(14_000);
    await seen(get, 2);
    expect(screen.getByText(reference)).toBeVisible();
    clock.pass(1_000);
    await waitFor(
      () => {
        expect(screen.queryByText(reference)).toBeNull();
      },
      { timeout: 2_500 },
    );
    expect(document.querySelector('[data-state="RECORDED"]')).toBeVisible();
    // The rest of the page keeps its lease.
    expect(generation()).toBe(shown);
  });

  it.each(["succeeds", "fails"] as const)(
    "keeps the newest receipt when the local cleanup %s after its renewal",
    async (end) => {
      const clock = leaseClock();
      await testJournal.put(recoveryRecord());
      const cleanup = Promise.withResolvers<void>();
      const reply = recorded();
      const get = vi.spyOn(service, "operationGet").mockResolvedValue(reply);
      const remove = vi.fn(() => cleanup.promise);
      render(view(requester, "token", 0, { ...testJournal, remove }));
      await screen.findByText(reference);
      expect(remove).toHaveBeenCalledTimes(1);
      const withheld = {
        ...savedReceipt,
        disclosure: "WITHHELD" as const,
        screen: { regions: [] },
      };
      get.mockResolvedValue({
        ...reply,
        value: { ...reply.value, outcome: { ...reply.value.outcome, document: withheld } },
      });
      clock.pass(12_200);
      await waitFor(
        () => {
          expect(screen.queryByText(reference)).toBeNull();
        },
        { timeout: 2_500 },
      );
      await act(async () => {
        if (end === "succeeds") {
          cleanup.resolve();
        } else {
          cleanup.reject(new Error("storage unavailable"));
        }
        await cleanup.promise.catch(() => null);
      });
      expect(screen.queryAllByText(/The outcome is known/u)).toHaveLength(end === "fails" ? 1 : 0);
      expect(document.querySelector('[data-state="RECORDED"]')).toBeVisible();
      expect(screen.queryByText(reference)).toBeNull();
    },
  );

  it("hides its receipt after a refusal and leaves the next question to the person", async () => {
    const { clock, get } = await start();
    get.mockResolvedValue(refusedLookup(recoveryRecord().operationId));
    clock.pass(12_200);
    await waitFor(
      () => {
        expect(screen.queryByText(reference)).toBeNull();
      },
      { timeout: 2_500 },
    );
    expect(document.querySelector('[data-state="RECORDED"]')).toBeVisible();
    clock.pass(12_200);
    await act(
      () =>
        new Promise((resolve) => {
          setTimeout(resolve, 1_500);
        }),
    );
    expect(get).toHaveBeenCalledTimes(2);
    get.mockResolvedValue(recorded());
    await userEvent.click(screen.getByRole("button", { name: "Check now" }));
    expect(await screen.findByText(reference)).toBeVisible();
  });
});

describe("two questions about one attempt under way at once", () => {
  type Lookup = Awaited<ReturnType<typeof service.operationGet>>;
  const unreachable: Lookup = {
    kind: "deliveryFailure",
    notice: { kind: "local", reason: "unreachable" },
  };
  /** A pending card whose scheduled check and renewal have both been sent, in either order. */
  const start = async () => {
    const clock = leaseClock();
    // The schedule of an operation outlives a test, and this one moves its clock.
    const operationId = crypto.randomUUID();
    await testJournal.put({ ...recoveryRecord(), operationId });
    const first = Promise.withResolvers<Lookup>();
    const second = Promise.withResolvers<Lookup>();
    const get = vi
      .spyOn(service, "operationGet")
      .mockResolvedValue(pendingLookup(operationId))
      .mockResolvedValueOnce(pendingLookup(operationId))
      .mockReturnValueOnce(first.promise)
      .mockReturnValueOnce(second.promise);
    render(view(requester));
    await waitFor(() => {
      expect(document.querySelector('[data-state="CHECKING"]')).toBeVisible();
    });
    clock.pass(12_200);
    await waitFor(
      () => {
        expect(get).toHaveBeenCalledTimes(3);
      },
      { timeout: 5_000 },
    );
    return { first, second, operationId };
  };
  const answer = async (question: PromiseWithResolvers<Lookup>, reply: Lookup) => {
    await act(async () => {
      question.resolve(reply);
      await question.promise;
      await new Promise((resolve) => {
        setTimeout(resolve, 100);
      });
    });
  };

  it.each([
    { settles: "first", late: "a pending answer", reply: pendingLookup },
    { settles: "second", late: "a pending answer", reply: pendingLookup },
    { settles: "first", late: "a failure", reply: () => unreachable },
    { settles: "second", late: "a failure", reply: () => unreachable },
  ] as const)(
    "the $settles question settles the card, and $late to the other changes nothing",
    async ({ settles, reply }) => {
      const { first, second, operationId } = await start();
      const [settling, late] = settles === "first" ? [first, second] : [second, first];
      await answer(settling, absentLookup(operationId));
      await waitFor(async () => {
        expect(await testJournal.list(recoveryScope)).toEqual([]);
      });
      expect(document.querySelector('[data-state="NOT_RECORDED"]')).toBeVisible();
      await answer(late, reply(operationId));
      expect(document.querySelector('[data-state="NOT_RECORDED"]')).toBeVisible();
      expect(document.querySelector(".recovery-feedback")).toBeNull();
    },
  );
});

it("shows the failure of a check that waited while the card was renewed", async () => {
  const clock = leaseClock();
  const record = { ...recoveryRecord(), operationId: crypto.randomUUID() };
  await testJournal.put(record);
  const pendingReply = pendingLookup(record.operationId);
  const get = vi
    .spyOn(service, "operationGet")
    .mockReturnValue(Promise.withResolvers<typeof pendingReply>().promise);
  // Three checks, and then the renewal that overtakes the fourth.
  for (let answered = 0; answered < 4; answered += 1) {
    get.mockResolvedValueOnce(pendingReply);
  }
  get.mockResolvedValueOnce({
    kind: "deliveryFailure",
    notice: { kind: "local", reason: "unreachable" },
  });
  const asked = (times: number) =>
    waitFor(
      () => {
        expect(get).toHaveBeenCalledTimes(times);
      },
      { timeout: 6_000 },
    );
  render(view(requester));
  await asked(3);
  // The next check is queued within a second, and waits for more than three.
  await act(
    () =>
      new Promise((resolve) => {
        setTimeout(resolve, 1_200);
      }),
  );
  expect(get).toHaveBeenCalledTimes(3);
  clock.pass(12_200);
  await asked(4);
  expect(document.querySelector('[data-state="CHECKING"]')).toBeVisible();
  await asked(5);
  await waitFor(() => {
    expect(document.querySelector(".recovery-attempt .recovery-feedback")).toBeVisible();
  });
}, 20_000);

describe("several changes on the page", () => {
  type Lookup = Awaited<ReturnType<typeof service.operationGet>>;
  const unreachable: Lookup = {
    kind: "deliveryFailure",
    notice: { kind: "local", reason: "unreachable" },
  };
  const attempt = (change: RecoveryRecord["act"]) => ({
    ...recoveryRecord(crypto.randomUUID()),
    operationId: crypto.randomUUID(),
    act: change,
  });
  const taskNames = { answered: "Close the case", failing: "Void case record" };
  const card = (change: keyof typeof taskNames) =>
    screen.queryByText(taskNames[change])?.closest(".recovery-attempt") ?? null;
  const failure = (change: keyof typeof taskNames) =>
    card(change)?.querySelector(".recovery-feedback") ?? null;

  /** One change is answered with the page. The question about the other failed once and is held now. */
  const start = async (answer: (operationId: string) => Lookup, journal = testJournal) => {
    const clock = leaseClock();
    const answered = attempt("case.close");
    const failing = attempt("case.void");
    await testJournal.put(answered);
    await testJournal.put(failing);
    const reply = { current: answer };
    const asked: string[] = [];
    vi.spyOn(service, "operationGet").mockImplementation((operationId) => {
      const first = !asked.includes(operationId);
      asked.push(operationId);
      if (operationId === answered.operationId) {
        return Promise.resolve(reply.current(operationId));
      }
      return first ? Promise.resolve(unreachable) : Promise.withResolvers<Lookup>().promise;
    });
    render(view(requester, "token", 0, journal));
    await waitFor(() => {
      expect(failure("failing")).toBeVisible();
    });
    const renewed = async () => {
      const before = asked.filter((id) => id === answered.operationId).length;
      clock.pass(12_200);
      await waitFor(
        () => {
          expect(asked.filter((id) => id === answered.operationId).length).toBeGreaterThan(before);
        },
        { timeout: 4_000 },
      );
      await act(
        () =>
          new Promise((resolve) => {
            setTimeout(resolve, 100);
          }),
      );
    };
    return { failing, reply, renewed };
  };

  it.each([
    { kind: "a pending answer", answer: pendingLookup, state: "CHECKING" },
    { kind: "a final answer", answer: absentLookup, state: "NOT_RECORDED" },
  ] as const)(
    "$kind about one change keeps the failure in the card of the other",
    async ({ answer, state }) => {
      const { renewed } = await start(answer);
      await renewed();
      expect(card("answered")?.querySelector(`[data-state="${state}"]`)).toBeVisible();
      expect(failure("answered")).toBeNull();
      expect(failure("failing")).toBeVisible();
    },
  );

  it("a refusal about one change keeps the failure in the card of the other", async () => {
    const { reply, renewed } = await start(absentLookup);
    const reason = failure("failing")!.textContent;
    reply.current = refusedLookup;
    await renewed();
    expect(failure("answered")).toBeVisible();
    expect(failure("answered")).not.toHaveTextContent(reason);
    expect(failure("failing")).toHaveTextContent(reason);
  });

  it("a failure leaves with its change", async () => {
    const { failing } = await start(absentLookup);
    await act(() => testJournal.remove(failing));
    await waitFor(() => {
      expect(card("failing")).toBeNull();
    });
    expect(document.querySelector(".recovery-feedback")).toBeNull();
    expect(card("answered")).toBeVisible();
  });

  it("only a listing that succeeds clears the failure of a listing", async () => {
    const listing = { works: true };
    const { renewed } = await start(pendingLookup, {
      ...testJournal,
      list: (scope, issue) =>
        listing.works
          ? testJournal.list(scope, issue)
          : Promise.reject(new Error("storage unavailable")),
    });
    const text = /^Recovery identities cannot be read/u;
    expect(screen.queryByText(text)).toBeNull();
    listing.works = false;
    const alert = await screen.findByText(text, undefined, { timeout: 3_000 });
    await renewed();
    expect(alert).toBeVisible();
    listing.works = true;
    await waitFor(
      () => {
        expect(screen.queryByText(text)).toBeNull();
      },
      { timeout: 3_000 },
    );
  });
});

it("keeps the alert about this browser's storage in its place through a mask", async () => {
  const journal: RecoveryJournal = {
    ...testJournal,
    list: () => Promise.reject(new Error("storage unavailable")),
  };
  const { rerender } = render(view(requester, "token", 0, journal));
  const alert = await screen.findByRole("alert");
  rerender(view(null, "token", 0, journal, requester));
  rerender(view(requester, "token", 0, journal));
  expect(screen.getByRole("alert")).toBe(alert);
});
