import { afterEach, expect, it, vi } from "vitest";
import { service } from "../../../src/api/service";
import { EndpointCache } from "../../../src/hooks/endpointCache";
import { recoveryLookup } from "../../../src/recovery/recoveryLookup";
import { absentLookup, pendingLookup } from "../../support/operation-lookup.fixtures";
import { recoveryRecord } from "../../support/recovery.fixtures";

const { asking } = new EndpointCache();
/** Numbers each reading, so that a reply shows which request it counts from. */
const numbered = () => {
  let readings = 0;
  return () => {
    readings += 1;
    return { ...asking(), generation: readings };
  };
};
const freshRecord = () => ({ ...recoveryRecord(), operationId: crypto.randomUUID() });

afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
  vi.restoreAllMocks();
  localStorage.clear();
});

it("shares the read, checks at the server deadline, and waits through Retry-After", async () => {
  vi.useFakeTimers();
  vi.setSystemTime(new Date("2026-11-07T10:09:59.750Z"));
  vi.spyOn(Math, "random").mockReturnValue(0.5);

  const record = recoveryRecord();
  const pending = pendingLookup(record.operationId);
  const absent = absentLookup(record.operationId);
  const unavailable = {
    kind: "hostFailure",
    status: 429,
    failure: { code: "RATE_LIMITED", phase: "NOT_STARTED" },
    retryAfterMs: 5000,
  } as const;
  const get = vi
    .spyOn(service, "operationGet")
    .mockResolvedValueOnce(pending)
    .mockResolvedValueOnce(unavailable)
    .mockResolvedValueOnce(absent);
  const execute = vi.spyOn(service, "execute");
  const first = new AbortController();
  const second = new AbortController();

  const editor = recoveryLookup(record, "session", 2, first.signal, { asking });
  const workspace = recoveryLookup(record, "session", 2, second.signal, { asking });
  first.abort();
  await expect(editor).resolves.toMatchObject({ reply: { kind: "deliveryFailure" }, asked: null });
  await expect(workspace).resolves.toMatchObject({ reply: pending });
  expect(get).toHaveBeenCalledTimes(1);
  expect(get.mock.calls[0]?.[3]?.aborted).toBe(false);

  const deadline = recoveryLookup(record, "session", 2, second.signal, { asking });
  await vi.advanceTimersByTimeAsync(249);
  expect(get).toHaveBeenCalledTimes(1);
  await vi.advanceTimersByTimeAsync(1);
  await expect(deadline).resolves.toMatchObject({ reply: unavailable });

  const final = recoveryLookup(record, "session", 2, second.signal, { asking });
  await vi.advanceTimersByTimeAsync(4999);
  expect(get).toHaveBeenCalledTimes(2);
  await vi.advanceTimersByTimeAsync(1);
  await expect(final).resolves.toMatchObject({ reply: absent });
  expect(get).toHaveBeenCalledTimes(3);
  expect(execute).not.toHaveBeenCalled();
});

it("counts a check from its request, also for a subscriber that joins it later", async () => {
  vi.useFakeTimers();
  const record = freshRecord();
  const answer = Promise.withResolvers<ReturnType<typeof pendingLookup>>();
  const get = vi
    .spyOn(service, "operationGet")
    .mockResolvedValueOnce(pendingLookup(record.operationId))
    .mockReturnValueOnce(answer.promise);
  const { signal } = new AbortController();
  await recoveryLookup(record, "session", 2, signal, { asking });

  const first = vi.fn(numbered());
  const joining = vi.fn(asking);
  const queued = recoveryLookup(record, "session", 2, signal, { asking: first });
  await vi.advanceTimersByTimeAsync(500);
  expect(get).toHaveBeenCalledTimes(1);
  expect(first).not.toHaveBeenCalled();
  await vi.advanceTimersByTimeAsync(600);
  expect(get).toHaveBeenCalledTimes(2);
  const joined = recoveryLookup(record, "session", 2, signal, { asking: joining });
  answer.resolve(pendingLookup(record.operationId));
  await expect(queued).resolves.toMatchObject({ asked: { generation: 1 } });
  expect((await joined).asked).toBe((await queued).asked);
  expect(joining).not.toHaveBeenCalled();
});

it("counts from the request that brought the answer when one lost its permit before", async () => {
  const record = freshRecord();
  let storageWorks = true;
  const request = <Value>(_name: string, work: () => Value) =>
    storageWorks
      ? Promise.resolve().then(work)
      : Promise.reject(new Error("The storage of this browser failed."));
  vi.stubGlobal("navigator", { locks: { request } });
  const get = vi
    .spyOn(service, "operationGet")
    .mockImplementationOnce(() => {
      storageWorks = false;
      return Promise.withResolvers<ReturnType<typeof absentLookup>>().promise;
    })
    .mockResolvedValue(absentLookup(record.operationId));
  const { signal } = new AbortController();
  const result = await recoveryLookup(record, "session", 2, signal, { asking: numbered() });
  expect(get).toHaveBeenCalledTimes(2);
  expect(result).toMatchObject({ reply: { kind: "outcome" }, asked: { generation: 2 } });
});
