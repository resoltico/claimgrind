import { setTimeout } from "node:timers/promises";
import { act, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { service } from "../../../src/api/service";
import { EndpointCache } from "../../../src/hooks/endpointCache";
import { runOperationEffect } from "../../../src/operation/operationEffects";
import { useOperation, type OperationModel } from "../../../src/operation/useOperation";
import { prepareRequest } from "../../../src/protocol/preparedRequest";
import type { RecoveryJournal, RecoveryRecord } from "../../../src/protocol/recoveryJournal";
import { JournalContext } from "../../../src/recovery/JournalContext";
import { RecoveryProvider, useRecovery } from "../../../src/recovery/RecoveryContext";
import { observeChange } from "../../../src/session/sessionLoss";
import { current } from "../../support/operation-form.fixtures";
import { preview } from "../../support/operation-hook.fixtures";
import {
  acceptedReply,
  pendingLookup,
  recordedLookup,
} from "../../support/operation-lookup.fixtures";
import { fakeLocks } from "../../support/fake-locks";
import { render, testWorkspaceIdentity } from "../../support/presentation-test-support";
import {
  clearRecoveryFixtures,
  recoveryRecord,
  recoveryScope,
  testJournal,
} from "../../support/recovery.fixtures";

type Recovery = ReturnType<typeof useRecovery>;
type Executed = Awaited<ReturnType<typeof service.execute>>;
const lost: Executed = {
  kind: "deliveryFailure",
  notice: { kind: "local", reason: "unreachable" },
  dispatched: true,
};
/** Settled changes whose result a page has still to report, as the browser's journal keeps them. */
const reported: RecoveryRecord[] = [];
const journal: RecoveryJournal = {
  ...testJournal,
  confirm: async (record) => {
    if ((await testJournal.list(record)).some(({ attemptId }) => attemptId === record.attemptId)) {
      reported.push(record);
      await testJournal.remove(record);
    }
  },
  confirmed: () => Promise.resolve([...reported]),
};
beforeEach(() => {
  clearRecoveryFixtures();
  reported.length = 0;
});
afterEach(() => vi.restoreAllMocks());

type Shown = { credential: string; target: typeof current };
/** A workspace that watches unconfirmed changes, with an editor that can leave it. */
const workspace = () => {
  const shown: Recovery[] = [];
  let model: OperationModel | undefined;
  const Watch = () => {
    shown.push(useRecovery());
    return null;
  };
  const Editor = ({ credential, target }: Shown) => {
    model = useOperation({
      recoveryScope,
      journal,
      subject: "CASE",
      kind: "case.close",
      current: target,
      observedCase: target,
      credential,
      onLockChange: vi.fn(),
    });
    return null;
  };
  const ui = (editor: Shown | null) => (
    <JournalContext value={journal}>
      <RecoveryProvider identity={testWorkspaceIdentity}>
        <Watch />
        {editor === null ? null : <Editor {...editor} />}
      </RecoveryProvider>
    </JournalContext>
  );
  const view = render(ui({ credential: "token", target: current }));
  return {
    shown,
    latest: () => shown.at(-1)!,
    editor: () => model!,
    show: (editor: Shown | null) => {
      view.rerender(ui(editor));
    },
    leave: view.unmount,
  };
};

/** The editor has sent its change, and the reply is still to come. */
const sending = async () => {
  vi.spyOn(service, "preview").mockImplementation((prepared) => Promise.resolve(preview(prepared)));
  const replies = [Promise.withResolvers<Executed>(), Promise.withResolvers<Executed>()];
  const execute = vi.spyOn(service, "execute");
  replies.forEach(({ promise }) => execute.mockReturnValueOnce(promise));
  const get = vi
    .spyOn(service, "operationGet")
    .mockImplementation((id) => Promise.resolve(recordedLookup(id)));
  const page = workspace();
  await act(() => page.editor().preview());
  act(() => {
    page.editor().confirm(true);
  });
  await act(() => page.editor().execute());
  await waitFor(() => {
    expect(execute).toHaveBeenCalledTimes(1);
  });
  const [change] = await testJournal.list(recoveryScope);
  const answer = (index: number, reply: Executed) =>
    act(async () => {
      replies[index]!.resolve(reply);
      await replies[index]!.promise;
    });
  return { ...page, execute, get, change: change!, answer };
};
const afterNextListing = () =>
  act(async () => {
    await setTimeout(1_200);
  });
const listedOrShown = (views: ReadonlyArray<Recovery>) =>
  views.filter(({ operations, finals }) => operations.length + Object.keys(finals).length > 0);

describe("with the browser's locks", () => {
  const withLocks = () => {
    const locks = fakeLocks();
    Object.defineProperty(navigator, "locks", { configurable: true, value: locks });
    return locks;
  };
  afterEach(() => {
    Reflect.deleteProperty(navigator, "locks");
  });
  const attemptLock = (attemptId: string) => `claimgrind-recovery-attempt:${attemptId}`;
  const senders = async (locks: LockManager, attemptId: string) =>
    ((await locks.query()).held ?? []).filter(
      ({ name, mode }) => name === attemptLock(attemptId) && mode === "exclusive",
    ).length;

  it("holds a change from before the journal shows it until the page has the result", async () => {
    const locks = withLocks();
    const atPut: number[] = [];
    const { put } = testJournal;
    vi.spyOn(journal, "put").mockImplementation(async (record) => {
      atPut.push(await senders(locks, record.attemptId));
      return put(record);
    });
    const { editor, change, answer } = await sending();
    expect(atPut).toEqual([1]);
    expect(await senders(locks, change.attemptId)).toBe(1);
    await answer(0, acceptedReply(change.operationId));
    await waitFor(() => {
      expect(editor().phase).toBe("RECORDED");
    });
    expect(await senders(locks, change.attemptId)).toBe(0);
  });

  it.each([
    { listing: "names the tab that sends", hidden: false },
    { listing: "is older than the send", hidden: true },
  ])("does not check a change of another tab when the listing $listing", async ({ hidden }) => {
    const locks = withLocks();
    const change = recoveryRecord();
    const release = Promise.withResolvers<void>();
    void locks.request(attemptLock(change.attemptId), () => release.promise);
    if (hidden) {
      vi.spyOn(locks, "query").mockResolvedValue({ held: [], pending: [] });
    }
    const get = vi
      .spyOn(service, "operationGet")
      .mockImplementation((id) => Promise.resolve(recordedLookup(id)));
    await testJournal.put(change);
    const page = workspace();
    await afterNextListing();
    expect(get).not.toHaveBeenCalled();
    if (!hidden) {
      expect(listedOrShown(page.shown)).toEqual([]);
    }
    await act(async () => {
      release.resolve();
      await release.promise;
    });
    await waitFor(
      () => {
        expect(page.latest().finals).toHaveProperty(change.attemptId);
      },
      { timeout: 5_000 },
    );
  });

  it.each([
    { sent: "a change", record: {}, within: 100_000, after: 105_000 },
    {
      sent: "an upload",
      record: { subject: "ATTACHMENT", act: "attachment.add" },
      within: 460_000,
      after: 465_000,
    },
  ] as const)("checks $sent once its page has held it longer than a send takes", async (row) => {
    const locks = withLocks();
    const change = { ...recoveryRecord(), ...row.record };
    const release = Promise.withResolvers<void>();
    void locks.request(attemptLock(change.attemptId), () => release.promise);
    const get = vi
      .spyOn(service, "operationGet")
      .mockImplementation((id) => Promise.resolve(recordedLookup(id)));
    let passed = 0;
    const clock = performance.now.bind(performance);
    vi.spyOn(performance, "now").mockImplementation(() => clock() + passed);
    await testJournal.put(change);
    const page = workspace();
    await afterNextListing();
    passed = row.within - 5_000;
    await afterNextListing();
    expect(get).not.toHaveBeenCalled();
    expect(listedOrShown(page.shown)).toEqual([]);
    passed = row.after;
    await waitFor(
      () => {
        expect(page.latest().finals).toHaveProperty(change.attemptId);
      },
      { timeout: 5_000 },
    );
    expect(await senders(locks, change.attemptId)).toBe(1);
    release.resolve();
  });
});

const refused: Executed = {
  kind: "hostFailure",
  status: 401,
  failure: { code: "SESSION_REJECTED", phase: "NOT_STARTED" },
};
it.each([
  { reply: "refused", told: ["SENT", "NOT_RECORDED"] },
  { reply: "lost", told: ["SENT"] },
  { reply: "accepted", told: ["SENT", "RECORDED"] },
] as const)("tells what became of a change whose first sending was $reply", async (row) => {
  const told: string[] = [];
  const stop = observeChange((id, fate) => {
    told.push(`${id} ${fate}`);
  });
  const { change, answer, leave } = await sending();
  const replies = { refused, lost, accepted: acceptedReply(change.operationId) };
  await answer(0, replies[row.reply]);
  leave();
  stop();
  expect(told).toEqual(row.told.map((fate) => `${change.operationId} ${fate}`));
});

it("neither checks nor lists a change while its page sends it, nor once the page has the result", async () => {
  const { shown, editor, get, change, answer } = await sending();
  await afterNextListing();
  await answer(0, acceptedReply(change.operationId));
  await waitFor(() => {
    expect(editor().phase).toBe("RECORDED");
  });
  await afterNextListing();
  expect(await testJournal.list(recoveryScope)).toEqual([]);
  expect(get).not.toHaveBeenCalled();
  expect(listedOrShown(shown)).toEqual([]);
});

it("ignores a listing that was read before the settled change left the journal", async () => {
  const { shown, editor, get, change, answer } = await sending();
  const list = vi.spyOn(journal, "list").mockResolvedValue([change]);
  await answer(0, acceptedReply(change.operationId));
  await waitFor(() => {
    expect(editor().phase).toBe("RECORDED");
  });
  list.mockClear();
  await afterNextListing();
  expect(list).toHaveBeenCalled();
  expect(get).not.toHaveBeenCalled();
  expect(listedOrShown(shown)).toEqual([]);
});

const takesOver = async ({
  get,
  latest,
  change,
}: Pick<Awaited<ReturnType<typeof sending>>, "get" | "latest" | "change">) => {
  await waitFor(() => {
    expect(latest().finals).toHaveProperty(change.attemptId);
  });
  expect(get).toHaveBeenCalledTimes(1);
};

it("takes over at once when the outcome stays uncertain", async () => {
  const page = await sending();
  await page.answer(0, lost);
  await takesOver(page);
});

it("takes over when the page closes during the send, and reports the result", async () => {
  const page = await sending();
  page.get.mockImplementationOnce((id) => Promise.resolve(pendingLookup(id)));
  page.show(null);
  await waitFor(() => {
    expect(page.latest().presentations).toHaveProperty(page.change.attemptId);
  });
  await page.answer(0, acceptedReply(page.change.operationId));
  await waitFor(
    () => {
      expect(page.latest().finals).toHaveProperty(page.change.attemptId);
    },
    { timeout: 3_000 },
  );
  expect(await testJournal.list(recoveryScope)).toEqual([]);
});

const otherCase = {
  ...current,
  subject: { ...current.subject, caseId: "00000000-0000-4000-8000-000000000077" },
};
it.each([
  { change: "session", shows: { credential: "another", target: current } },
  { change: "case", shows: { credential: "token", target: otherCase } },
])("takes over when the page changes its $change during the send", async ({ shows }) => {
  const page = await sending();
  page.show(shows);
  await takesOver(page);
});

it("finds a change that was being sent when the page was loaded again", async () => {
  const page = await sending();
  await afterNextListing();
  expect(page.get).not.toHaveBeenCalled();
  page.leave();
  const reloaded = workspace();
  await takesOver({ ...page, latest: reloaded.latest });
});

it("leaves the change to its page again when the page sends it again", async () => {
  const page = await sending();
  const check = Promise.withResolvers<Awaited<ReturnType<typeof service.operationGet>>>();
  page.get.mockReturnValue(check.promise);
  await page.answer(0, lost);
  await waitFor(() => {
    expect(page.get).toHaveBeenCalledTimes(1);
  });
  await act(() => page.editor().execute());
  await waitFor(() => {
    expect(page.execute).toHaveBeenCalledTimes(2);
  });
  await act(async () => {
    check.resolve(recordedLookup(page.change.operationId));
    await check.promise;
  });
  expect(page.latest().operations).toEqual([]);
  await page.answer(1, acceptedReply(page.change.operationId));
  await waitFor(() => {
    expect(page.editor().phase).toBe("RECORDED");
  });
  await afterNextListing();
  expect(page.latest().operations).toEqual([]);
  expect(page.shown.filter(({ finals }) => Object.keys(finals).length > 0)).toEqual([]);
});

const caseId = "00000000-0000-4000-8000-000000000001";
const target = { kind: "ID", caseId } as const;
const closing = {
  operationId: "",
  task: "case.close",
  binding: { kind: "CASE", target, expectedRevision: 1 },
  inputs: { "field:outcome": "OTHER" },
} as const;
const adding = {
  operationId: "",
  task: "attachment.add",
  binding: { kind: "ATTACHMENT", target },
  inputs: {
    "input:attachmentName": "audit.txt",
    "input:attachmentLength": "1",
    "input:attachmentDigest": "0".repeat(64),
  },
} as const;
it.each([
  { end: "an exception", upload: undefined, removes: true },
  { end: "an abandoned upload", upload: new File(["a"], "audit.txt"), removes: true },
  { end: "a journal that cannot forget the change", upload: undefined, removes: false },
])("takes over after $end", async ({ end, upload, removes }) => {
  const { latest } = workspace();
  const operationId = crypto.randomUUID();
  const attemptId = crypto.randomUUID();
  const get = vi.spyOn(service, "operationGet").mockResolvedValue(recordedLookup(operationId));
  vi.spyOn(service, "execute").mockImplementation(() =>
    removes
      ? Promise.reject(new Error("The send broke."))
      : Promise.resolve(acceptedReply(operationId)),
  );
  vi.spyOn(service, "uploadAttachment").mockResolvedValue({
    kind: "deliveryFailure",
    notice: { kind: "local", reason: "cancelled" },
  });
  const sent = runOperationEffect(
    {
      kind: "EXECUTE",
      sentBefore: false,
      identity: {
        owner: { ...recoveryScope, sessionEpoch: 0 },
        id: attemptId,
        credential: "token",
        contextGeneration: 0,
        target: "case",
      },
      source: {
        prepared: prepareRequest("operation.execute", {
          ...(upload === undefined ? closing : adding),
          operationId,
        }),
        submittedRows: {},
      },
    },
    {
      journal: removes
        ? journal
        : { ...journal, remove: () => Promise.reject(new Error("Storage denied")) },
      scope: recoveryScope,
      attempts: new Map(),
      reads: new Map(),
      transfers: new Map([[attemptId, new AbortController()]]),
      current: () => true,
      handoff: vi.fn(),
      beginSend: latest().ownSends.begin,
      asking: () => new EndpointCache().asking(),
      approving: () => undefined,
      upload,
    },
  );
  await (end === "an exception"
    ? expect(sent).rejects.toThrow("The send broke.")
    : expect(sent).resolves.toBeDefined());
  await waitFor(() => {
    expect(latest().finals).toHaveProperty(attemptId);
  });
  expect(get).toHaveBeenCalledTimes(1);
});
