import { setTimeout } from "node:timers/promises";
import { act, waitFor } from "@testing-library/react";
import { useEffect } from "react";
import { afterEach, expect, it, vi } from "vitest";
import { service } from "../../../src/api/service";
import type { RecoveryRecord } from "../../../src/protocol/recoveryJournal";
import { JournalContext } from "../../../src/recovery/JournalContext";
import { recoveryLookup } from "../../../src/recovery/recoveryLookup";
import { RecoveryProvider, useRecovery } from "../../../src/recovery/RecoveryContext";
import { EndpointCache } from "../../../src/hooks/endpointCache";
import { leaseClock } from "../../support/lease-clock";
import { absentLookup, pendingLookup } from "../../support/operation-lookup.fixtures";
import { render, testWorkspaceIdentity } from "../../support/presentation-test-support";
import { recoveryRecord } from "../../support/recovery.fixtures";

vi.mock(import("../../../src/recovery/recoveryLookup"), { spy: true });

type Recovery = ReturnType<typeof useRecovery>;
type Lookup = Awaited<ReturnType<typeof service.operationGet>>;
const unreachable: Lookup = {
  kind: "deliveryFailure",
  notice: { kind: "local", reason: "unreachable" },
};
afterEach(() => {
  vi.mocked(recoveryLookup).mockReset();
  vi.restoreAllMocks();
});

/** A page with someone who waits for the outcome of the change, as an open editor does. */
const start = (observer: () => void) => {
  const record: RecoveryRecord = { ...recoveryRecord(), operationId: crypto.randomUUID() };
  const shown: Recovery[] = [];
  const Page = () => {
    const recovery = useRecovery();
    const { subscribe } = recovery;
    shown.push(recovery);
    useEffect(() => subscribe(record.operationId, observer), [subscribe]);
    return null;
  };
  const open = (records: Record<"list" | "confirmed", RecoveryRecord[]>) => {
    render(
      <JournalContext
        value={{
          put: () => Promise.resolve("existing"),
          remove: () => Promise.resolve(),
          list: () => Promise.resolve(records.list),
          confirmed: () => Promise.resolve(records.confirmed),
        }}
      >
        <RecoveryProvider identity={testWorkspaceIdentity}>
          <Page />
        </RecoveryProvider>
      </JournalContext>,
    );
  };
  return { record, shown, latest: () => shown.at(-1)!, open };
};

it("lets a failed check hide no answer to a question that was asked after the check", async () => {
  const clock = leaseClock();
  const { record, latest, open } = start(() => {
    throw new Error("The waiting editor could not take the answer.");
  });
  const questions = [Promise.withResolvers<Lookup>(), Promise.withResolvers<Lookup>()];
  const [check, renewal] = questions;
  const get = vi.spyOn(service, "operationGet");
  questions.forEach(({ promise }) => get.mockReturnValueOnce(promise));
  get.mockReturnValue(Promise.withResolvers<Lookup>().promise);
  open({ list: [record], confirmed: [] });
  await waitFor(() => {
    expect(get).toHaveBeenCalledTimes(1);
  });
  clock.pass(5_000);
  void latest()
    .renew(record)
    .catch(() => undefined);
  expect(get).toHaveBeenCalledTimes(2);
  clock.pass(2_000);
  await act(async () => {
    check!.resolve(pendingLookup(record.operationId));
    await check!.promise;
  });
  await waitFor(() => {
    expect(latest().failures).toHaveProperty(record.attemptId);
  });
  await act(async () => {
    renewal!.resolve(pendingLookup(record.operationId));
    await renewal!.promise;
  });
  await waitFor(() => {
    expect(latest().presentations).toHaveProperty(record.attemptId);
  });
  expect(latest().failures).toEqual({});
});

it("keeps no failure of a change that has no card, and tells whoever waits for it", async () => {
  const observer = vi.fn();
  const { record, shown, latest, open } = start(observer);
  vi.spyOn(service, "operationGet")
    .mockResolvedValueOnce(unreachable)
    .mockResolvedValue(absentLookup(record.operationId));
  // Another tab settled the change. This one leads and asks for the outcome on its own account.
  open({ list: [], confirmed: [record] });
  await waitFor(() => {
    expect(observer).toHaveBeenCalledWith(
      expect.objectContaining({ reply: unreachable }),
      expect.anything(),
    );
  });
  await waitFor(
    () => {
      expect(latest().finals[record.attemptId]?.outcome.kind).toBe("NOT_RECORDED");
    },
    { timeout: 4_000 },
  );
  expect(shown.filter(({ failures }) => Object.keys(failures).length > 0)).toEqual([]);
});

const receiptView = pendingLookup("").value.outcome.document.screen;
const recorded = (operationId: string): Lookup => ({
  kind: "outcome",
  status: 200,
  value: {
    representation: "HUMAN",
    operationId,
    outcome: {
      kind: "ACCEPTED",
      byRequester: true,
      document: {
        ...pendingLookup(operationId).value.outcome.document,
        subject: { kind: "RECEIPT", operationId },
        basis: {
          kind: "SNAPSHOT",
          observation: {
            observedAt: "2026-11-07T10:00:00.000000Z",
            businessDate: "2026-11-07",
            timeZone: "Etc/UTC",
          },
        },
        disclosure: "CURRENT",
      },
    },
  },
});
const recordedView = (recovery: Recovery, { attemptId }: RecoveryRecord) => {
  const outcome = recovery.finals[attemptId]?.outcome;
  return outcome?.kind === "RECORDED" ? outcome.view : undefined;
};

it("shows the facts of a final answer although its check had waited longer than they may", async () => {
  const clock = leaseClock();
  const { record, latest, open } = start(vi.fn());
  const get = vi
    .spyOn(service, "operationGet")
    .mockResolvedValueOnce(pendingLookup(record.operationId))
    .mockResolvedValueOnce(pendingLookup(record.operationId))
    .mockResolvedValue(recorded(record.operationId));
  open({ list: [record], confirmed: [] });
  const queued = (busy: string | null) =>
    waitFor(
      () => {
        expect(latest().busy).toBe(busy);
      },
      { timeout: 3_000, interval: 5 },
    );
  await waitFor(
    () => {
      expect(get).toHaveBeenCalledTimes(2);
    },
    { timeout: 3_000 },
  );
  await queued(null);
  await queued(record.attemptId);
  clock.pass(16_000);
  expect(get).toHaveBeenCalledTimes(2);
  await waitFor(
    () => {
      expect(recordedView(latest(), record)).toBeDefined();
    },
    { timeout: 4_000 },
  );
  expect(recordedView(latest(), record)).toEqual(receiptView);
}, 15_000);

it("shows no facts of a request that a mask overtook, although the check joined it later", async () => {
  const observer = vi.fn();
  const { record, latest, open } = start(observer);
  const answer = Promise.withResolvers<Lookup>();
  const get = vi.spyOn(service, "operationGet").mockReturnValue(answer.promise);
  const { credential, sessionEpoch } = testWorkspaceIdentity;
  const before = new EndpointCache().asking();
  void recoveryLookup(record, credential, sessionEpoch, new AbortController().signal, {
    asking: () => ({ ...before, generation: before.generation - 1 }),
  });
  open({ list: [record], confirmed: [] });
  await waitFor(() => {
    expect(latest().busy).toBe(record.attemptId);
  });
  await act(async () => {
    answer.resolve(recorded(record.operationId));
    await answer.promise;
  });
  await waitFor(() => {
    expect(recordedView(latest(), record)).toBeNull();
  });
  expect(get).toHaveBeenCalledTimes(1);
  expect(observer).not.toHaveBeenCalled();
});

it("shows the failure of a check that nothing was sent for, until a later answer", async () => {
  const { record, latest, open } = start(vi.fn());
  const get = vi
    .spyOn(service, "operationGet")
    .mockResolvedValue(pendingLookup(record.operationId));
  vi.mocked(recoveryLookup).mockImplementation(() => {
    throw new Error("The check could not start.");
  });
  open({ list: [record], confirmed: [] });
  await waitFor(() => {
    expect(latest().failures).toHaveProperty(record.attemptId);
  });
  expect(get).not.toHaveBeenCalled();
  await act(() => latest().renew(record));
  expect(latest().presentations).toHaveProperty(record.attemptId);
  expect(latest().failures).toEqual({});
});

const journalChanged = () =>
  act(async () => {
    globalThis.dispatchEvent(new Event("claimgrind-recovery-changed"));
    await Promise.resolve();
  });
/** The tab that sent the change learns that it was recorded, and forgets the attempt. */
const settledBySender = (records: Record<"list" | "confirmed", RecoveryRecord[]>) => {
  records.list = [];
  return journalChanged();
};

it("asks no more about a change once the page that sent it knows the result", async () => {
  const { record, shown, latest, open } = start(vi.fn());
  const get = vi
    .spyOn(service, "operationGet")
    .mockResolvedValueOnce(pendingLookup(record.operationId))
    .mockResolvedValue(recorded(record.operationId));
  const records = { list: [record], confirmed: [] };
  open(records);
  await waitFor(() => {
    expect(latest().presentations).toHaveProperty(record.attemptId);
  });
  // The next check waits for its turn.
  await journalChanged();
  await waitFor(() => {
    expect(latest().busy).toBe(record.attemptId);
  });
  expect(get).toHaveBeenCalledTimes(1);
  await settledBySender(records);
  await waitFor(() => {
    expect(latest().operations).toEqual([]);
  });
  await waitFor(() => {
    expect(latest().busy).toBeNull();
  });
  // Past the time at which the waiting check was due.
  await act(async () => {
    await setTimeout(1_200);
  });
  expect(get).toHaveBeenCalledTimes(1);
  expect(shown.filter(({ finals }) => Object.keys(finals).length > 0)).toEqual([]);
});

it("shows no card for a change that was settled while a check of it was under way", async () => {
  const { record, shown, latest, open } = start(vi.fn());
  const answer = Promise.withResolvers<Lookup>();
  const get = vi.spyOn(service, "operationGet").mockReturnValue(answer.promise);
  const records = { list: [record], confirmed: [] };
  open(records);
  await waitFor(() => {
    expect(get).toHaveBeenCalledTimes(1);
  });
  await settledBySender(records);
  await waitFor(() => {
    expect(latest().operations).toEqual([]);
  });
  await act(async () => {
    answer.resolve(recorded(record.operationId));
    await answer.promise;
  });
  await waitFor(() => {
    expect(latest().busy).toBeNull();
  });
  expect(shown.filter(({ finals }) => Object.keys(finals).length > 0)).toEqual([]);
});
