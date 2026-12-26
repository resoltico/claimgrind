import { act, waitFor } from "@testing-library/react";
import { useEffect } from "react";
import { afterEach, expect, it, vi } from "vitest";
import { service } from "../../../src/api/service";
import type { RecoveryRecord } from "../../../src/protocol/recoveryJournal";
import { JournalContext } from "../../../src/recovery/JournalContext";
import { RecoveryProvider, useRecovery } from "../../../src/recovery/RecoveryContext";
import { leaseClock } from "../../support/lease-clock";
import { absentLookup, pendingLookup } from "../../support/operation-lookup.fixtures";
import { render, testWorkspaceIdentity } from "../../support/presentation-test-support";
import { recoveryRecord } from "../../support/recovery.fixtures";

type Recovery = ReturnType<typeof useRecovery>;
type Lookup = Awaited<ReturnType<typeof service.operationGet>>;
const unreachable: Lookup = {
  kind: "deliveryFailure",
  notice: { kind: "local", reason: "unreachable" },
};
afterEach(() => vi.restoreAllMocks());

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
    expect(observer).toHaveBeenCalledWith(unreachable, expect.anything());
  });
  await waitFor(
    () => {
      expect(latest().finals[record.attemptId]?.outcome.kind).toBe("NOT_RECORDED");
    },
    { timeout: 4_000 },
  );
  expect(shown.filter(({ failures }) => Object.keys(failures).length > 0)).toEqual([]);
});
