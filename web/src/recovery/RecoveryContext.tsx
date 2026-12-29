import {
  askedAt,
  attemptFeedback,
  disclosedAnswers,
  renewableAnswers,
  withinLifetime,
  withKnownFailures,
  withReply,
  type RecoveryAnswers,
  type RecoveryFinalAnswer,
} from "./recoveryAnswers";
import {
  leadRecovery,
  recoveryLookup,
  type RecoveryAnswer,
  type RecoveryReply,
  type RecoveryLeadership,
} from "./recoveryLookup";
import type { OwnerScope } from "../protocol/ownerScope";
import {
  createContext,
  useContext,
  useCallback,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  useSyncExternalStore,
  type ReactNode,
} from "react";
import { useCredential, useSessionContext } from "../session/SessionContext";
import { useRequesterContext } from "../hooks/useRequesterContext";
import { oldestReading, readClocks, type RefreshResult } from "../hooks/displayLease";
import { useEndpointCache, useHeldFacts } from "../hooks/EndpointProvider";
import { useRecoveryJournal } from "./JournalContext";
import { subscribeRecovery } from "./indexedJournal";
import { claimAttempt, attemptsBeingSent } from "./attemptLock";
import { createOwnSends } from "./ownSends";
import {
  sameRecoveryScope,
  type JournalIssue,
  type RecoveryScope,
  type RecoveryRecord,
} from "../protocol/recoveryJournal";
import { service } from "../api/service";
import { isDisclosureRefused } from "../api/outcomes";

import type { Notice } from "../protocol/notices";
import type { Asked, EndpointCache } from "../hooks/endpointCache";

type RecoveryOwner = OwnerScope & { scope: RecoveryScope };
type RecoveryObserver = (answer: RecoveryAnswer, owner: RecoveryOwner) => void;

type RecoveryView = RecoveryAnswers & {
  owner: RecoveryOwner | null;
  operations: ReadonlyArray<RecoveryRecord>;
  busy: string | null;
  coordinationUnavailable: boolean;
  journalIssues: ReadonlyArray<JournalIssue | "unavailable">;
};
const unobservedHandoffs = (
  scope: RecoveryScope,
  operations: ReadonlyArray<RecoveryRecord>,
  confirmed: ReadonlyArray<RecoveryRecord>,
  observed: ReadonlySet<string>,
  seen: RecoveryView["finals"],
  generation: number,
) => {
  const active = new Set(operations.map((record) => record.attemptId));
  return confirmed.filter(
    (record) =>
      sameRecoveryScope(scope, record) &&
      !active.has(record.attemptId) &&
      !observed.has(record.attemptId) &&
      seen[record.attemptId]?.generation !== generation,
  );
};
const empty: RecoveryView = {
  owner: null,
  operations: [],
  finals: {},
  presentations: {},
  failures: {},
  busy: null,
  coordinationUnavailable: false,
  journalIssues: [],
};

type UpdateRecovery = (change: (previous: RecoveryView) => RecoveryView) => void;
/** The attempt has its final answer, so this browser no longer has to remember it. */
const forgetSettled = async (record: RecoveryRecord, { journal, update }: Workspace) => {
  const withCleanup = (
    finals: RecoveryAnswers["finals"],
    cleanup: Notice | null,
  ): RecoveryAnswers["finals"] => {
    const answer = finals[record.attemptId];
    return answer === undefined
      ? finals
      : { ...finals, [record.attemptId]: { ...answer, cleanup } };
  };
  try {
    await (journal.confirm?.(record) ?? journal.remove(record));
    update((previous) => ({
      ...previous,
      finals: withCleanup(previous.finals, null),
      operations: previous.operations.filter((item) => item.attemptId !== record.attemptId),
    }));
  } catch {
    update((previous) => ({
      ...previous,
      finals: withCleanup(previous.finals, {
        kind: "local",
        reason: "recoveryCleanupUnavailable",
      }),
    }));
  }
};

const observeReceipt = (result: RecoveryReply, cache: EndpointCache, initial: number) => {
  let generation = initial;
  if (isDisclosureRefused(result)) {
    cache.invalidate();
  }
  const outcome = result.kind === "outcome" ? result.value.outcome : null;
  let disclose = true;
  if (outcome?.kind === "ACCEPTED" && outcome.byRequester) {
    const wasCurrent = generation === cache.invalidation();
    disclose = cache.observeAttachmentReceipt(outcome.document);
    if (wasCurrent) {
      generation = cache.invalidation();
    }
  }
  return { disclose, generation };
};

const renewNothing = (_record: RecoveryRecord): Promise<RefreshResult> =>
  Promise.resolve({ kind: "SUPERSEDED" });

type Workspace = {
  owner: RecoveryOwner;
  /** What the next request is sent with. The session may get another meanwhile. */
  credential: () => string;
  journal: ReturnType<typeof useRecoveryJournal>;
  cache: EndpointCache;
  update: UpdateRecovery;
  observe: (record: RecoveryRecord, answer: RecoveryAnswer) => void;
  /** The attempt has its final answer. */
  settled: (record: RecoveryRecord) => void;
};

/** Keeps no failure that no card shows, such as that of a change which another tab has settled. */
const withShownReply = (
  previous: RecoveryView,
  record: RecoveryRecord,
  reply: Parameters<typeof withReply>[2],
): RecoveryView => withKnownFailures(withReply(previous, record, reply), previous.operations);

/** Shows what a reply says about the attempt, and tells whether its facts may still be shown. */
const showReply = (
  record: RecoveryRecord,
  { reply: result, asked }: RecoveryAnswer,
  { cache, update }: Workspace,
): boolean => {
  const { disclose, generation } = observeReceipt(result, cache, asked.generation);
  const disclosed = disclose && generation === cache.invalidation();
  update((previous) =>
    withShownReply(previous, record, {
      generation,
      sent: asked.sent,
      disclosed,
      refused: isDisclosureRefused(result),
      feedback: attemptFeedback(result),
    }),
  );
  return disclosed;
};

const publishReply = async (
  record: RecoveryRecord,
  answer: RecoveryAnswer,
  workspace: Workspace,
) => {
  if (showReply(record, answer, workspace)) {
    workspace.observe(record, answer);
  }
  if (attemptFeedback(answer.reply).kind === "final") {
    await forgetSettled(record, workspace);
    workspace.settled(record);
  }
};

const checkFailed = (record: RecoveryRecord, asked: Asked, { update }: Workspace) => {
  update((previous) =>
    withShownReply(previous, record, {
      generation: asked.generation,
      sent: asked.sent,
      disclosed: false,
      refused: false,
      feedback: {
        kind: "notice",
        notice: { kind: "local", reason: "recoveryListingUnavailable" },
      },
    }),
  );
};

const checkAttempt = async (
  record: RecoveryRecord,
  workspace: Workspace,
  signal: AbortSignal,
  current: () => boolean,
  automatic: boolean,
) => {
  const {
    owner,
    cache: { asking },
  } = workspace;
  // A check that fails before it was sent asked nothing. Counting from here, it hides no answer.
  let asked = asking();
  const releases = workspace.cache.press.releases();
  try {
    const result = await recoveryLookup(
      record,
      workspace.credential(),
      owner.sessionEpoch,
      signal,
      {
        asking,
        admitted: current,
        automatic,
      },
    );
    if (automatic) {
      await workspace.cache.pressBefore(result.reply, releases);
    }
    if (current() && result.asked !== null) {
      ({ asked } = result);
      await publishReply(record, result, workspace);
    }
  } catch {
    checkFailed(record, asked, workspace);
  }
};

/** Asks at once, beside the schedule of the checks, for facts that are on screen or were hidden. */
const renewAttempt = async (
  record: RecoveryRecord,
  known: RecoveryFinalAnswer | undefined,
  workspace: Workspace,
  signal: AbortSignal,
  current: () => boolean,
): Promise<RefreshResult> => {
  const { cache } = workspace;
  const asked = cache.asking();
  const releases = cache.press.releases();
  const result = await service.operationGet(
    record.operationId,
    workspace.credential(),
    record.installationId,
    signal,
  );
  await cache.pressBefore(result, releases);
  if (!current()) {
    return { kind: "SUPERSEDED" };
  }
  const feedback = attemptFeedback(result);
  if (feedback.kind === "notice" && !isDisclosureRefused(result)) {
    // The earlier answer stands with its own deadline.
    return { kind: "FAILED", reply: result };
  }
  if (known === undefined || feedback.kind !== "final") {
    await publishReply(record, { reply: result, asked }, workspace);
    return { kind: "RENEWED" };
  }
  // The attempt is settled, so only its facts are replaced.
  const disclosed = showReply(record, { reply: result, asked }, workspace);
  return { kind: disclosed ? "RENEWED" : "SUPERSEDED" };
};

/** Repeated identity-only reads become final on the service; recovery never resubmits a change. */
const verifiedRecoveryIdentity = (identity: OwnerScope | null, epoch: number) =>
  identity?.serviceOrigin === location.origin && identity.sessionEpoch === epoch ? identity : null;
const useRecoveryNotice = (identity: OwnerScope | null) => {
  const cache = useEndpointCache();
  if (cache === null) {
    throw new Error("Recovery requires its endpoint cache.");
  }
  const generation = useSyncExternalStore(
    cache.subscribeInvalidation,
    cache.invalidation,
    cache.invalidation,
  );
  const credential = useCredential();
  const { epoch } = useSessionContext().state;
  const requester = useRequesterContext();
  const identified = verifiedRecoveryIdentity(identity, epoch);
  const actorId = identified?.actorId;
  const installationId = identified?.installationId;
  const verified =
    requester !== null &&
    requester.subject.actorId === actorId &&
    requester.subject.installationId === installationId;
  const journal = useRecoveryJournal();
  const scope = useMemo<RecoveryScope | null>(
    () =>
      actorId === undefined || installationId === undefined
        ? null
        : {
            serviceOrigin: location.origin,
            installationId,
            actorId,
          },
    [actorId, installationId],
  );
  const owner = useMemo<RecoveryOwner | null>(
    () => (scope === null ? null : { ...scope, scope, sessionEpoch: epoch }),
    [scope, epoch],
  );
  const latest = useRef(owner);
  const latestCredential = useRef(credential);
  useLayoutEffect(() => {
    latest.current = owner;
    latestCredential.current = credential;
  }, [owner, credential]);
  const [view, setView] = useState<RecoveryView>(empty);
  const viewRef = useRef(view);
  useLayoutEffect(() => {
    viewRef.current = view;
  }, [view]);
  useEffect(
    () =>
      cache.subscribeInvalidation(() => {
        const currentGeneration = cache.invalidation();
        setView((previous) =>
          disclosedAnswers(previous, (answer) => answer.generation === currentGeneration),
        );
      }),
    [cache],
  );
  const observers = useRef(new Map<string, Set<RecoveryObserver>>());
  const subscribe = useCallback((operationId: string, observer: RecoveryObserver) => {
    const listeners = observers.current.get(operationId) ?? new Set<RecoveryObserver>();
    observers.current.set(operationId, listeners);
    listeners.add(observer);
    return () => {
      listeners.delete(observer);
      if (listeners.size === 0) {
        observers.current.delete(operationId);
      }
    };
  }, []);
  const ownSends = useMemo(() => createOwnSends(), []);
  const check = useRef<(record: RecoveryRecord) => void>(() => undefined);
  const renew = useRef(renewNothing);
  useEffect(() => {
    if (owner === null) {
      return;
    }
    let leader: RecoveryLeadership | null = null;
    const listing = new Set<string>();
    const issuesByRead = new Map<string, ReadonlySet<JournalIssue | "unavailable">>();
    let pendingRecords: ReadonlyArray<RecoveryRecord> = [];
    let confirmations: ReadonlyArray<RecoveryRecord> = [];
    let coordinationFailed = false;
    let automaticChecks = new AbortController();
    const controller = new AbortController();
    const observed = new Set<string>();
    const scheduled = new Map<string, { automatic: boolean; request: AbortController }>();
    const current = () => !controller.signal.aborted && latest.current === owner;
    const update = (change: (previous: RecoveryView) => RecoveryView) => {
      if (current()) {
        setView((previous) => change(previous.owner === owner ? previous : { ...empty, owner }));
      }
    };
    const workspace: Workspace = {
      owner,
      credential: () => latestCredential.current,
      journal,
      cache,
      update,
      observe: (record, answer) => {
        for (const observer of observers.current.get(record.operationId) ?? []) {
          observer(answer, owner);
        }
      },
      settled: (record) => {
        observed.add(record.attemptId);
      },
    };
    /**
     * The page that sent the change may have settled it after it was listed here. While the journal
     * cannot be read, nothing is checked, and the next listing reports the reason.
     */
    const stillListed = async (record: RecoveryRecord) => {
      try {
        const known = [
          await journal.list(owner.scope),
          (await journal.confirmed?.(owner.scope)) ?? [],
        ].flat();
        return known.some(({ attemptId }) => attemptId === record.attemptId);
      } catch {
        return false;
      }
    };
    const enqueue = (
      record: RecoveryRecord,
      automatic: boolean,
      leadership?: RecoveryLeadership,
    ) => {
      const request = new AbortController();
      const signal = automatic
        ? AbortSignal.any([
            controller.signal,
            request.signal,
            automaticChecks.signal,
            leadership?.signal ?? controller.signal,
          ])
        : controller.signal;
      const attemptCurrent = () => !signal.aborted && current() && (leadership?.current() ?? true);
      if (
        !attemptCurrent() ||
        (automatic && coordinationFailed) ||
        scheduled.has(record.attemptId) ||
        !sameRecoveryScope(owner.scope, record)
      ) {
        return;
      }
      scheduled.set(record.attemptId, { automatic, request });
      const checking = (checkSignal: AbortSignal) => {
        const stillCurrent = () => !checkSignal.aborted && attemptCurrent();
        update((previous) => ({ ...previous, busy: record.attemptId }));
        return checkAttempt(record, workspace, checkSignal, stillCurrent, automatic);
      };
      const checked =
        leadership === undefined
          ? checking(signal)
          : claimAttempt(record, signal, async (claimed) => {
              if (await stillListed(record)) {
                await checking(claimed);
              }
            });
      void checked.finally(() => {
        scheduled.delete(record.attemptId);
        update((previous) => ({
          ...previous,
          busy: previous.busy === record.attemptId ? null : previous.busy,
        }));
      });
    };
    /** Another tab showed the result, or a page of this one sends the change again. */
    const withdrawChecks = (candidates: ReadonlyArray<RecoveryRecord>) => {
      const wanted = new Set(candidates.map((record) => record.attemptId));
      for (const [attemptId, { automatic, request }] of scheduled) {
        if (automatic && !wanted.has(attemptId)) {
          request.abort();
        }
      }
    };
    const scheduleCandidates = (
      operations: ReadonlyArray<RecoveryRecord>,
      handoffs: ReadonlyArray<RecoveryRecord>,
    ) => {
      withdrawChecks([...operations, ...handoffs]);
      const authority = leader?.current() === true ? leader : null;
      const listed = authority === null ? [...operations, ...handoffs] : operations;
      update((previous) => ({
        ...withKnownFailures(previous, listed),
        operations: listed,
      }));
      if (authority === null) {
        // A waiting editor needs its own authorized receipt after another tab settles.
        for (const record of handoffs) {
          if (observers.current.has(record.operationId)) {
            enqueue(record, true);
          }
        }
      } else {
        for (const record of [...operations, ...handoffs]) {
          enqueue(record, true, authority);
        }
      }
    };
    const schedule = () => {
      const seen = viewRef.current.owner === owner ? viewRef.current.finals : {};
      const unattended = (record: RecoveryRecord) => !ownSends.withholds(record.attemptId);
      const operations = pendingRecords.filter(unattended);
      scheduleCandidates(
        operations,
        unobservedHandoffs(
          owner.scope,
          operations,
          confirmations.filter(unattended),
          observed,
          seen,
          cache.invalidation(),
        ),
      );
    };
    const discover = async (
      name: string,
      read: (issue: (fault: JournalIssue) => void) => Promise<void>,
    ) => {
      if (listing.has(name) || !current()) {
        return;
      }
      listing.add(name);
      const issues = new Set<JournalIssue | "unavailable">();
      try {
        await read((fault) => {
          issues.add(fault);
        });
      } catch {
        issues.add("unavailable");
      } finally {
        listing.delete(name);
        if (current()) {
          issuesByRead.set(name, issues);
          const combined = new Set(
            [...issuesByRead.values()].flatMap((value) => Array.from(value)),
          );
          update((previous) => ({ ...previous, journalIssues: [...combined] }));
          if (name !== "diagnostics") {
            schedule();
          }
        }
      }
    };
    const run = () => {
      void discover("attempts", async (issue) => {
        // Asked on both sides of the listing: a change may be sent or settled during it.
        const sentBefore = await attemptsBeingSent();
        const listed = await journal.list(owner.scope, issue);
        const sentAfter = await attemptsBeingSent();
        pendingRecords = listed.filter(
          (record) =>
            sameRecoveryScope(owner.scope, record) && !sentBefore(record) && !sentAfter(record),
        );
      });
      void discover("confirmations", async (issue) => {
        confirmations = (await journal.confirmed?.(owner.scope, issue)) ?? [];
      });
      if (journal.diagnose !== undefined) {
        void discover("diagnostics", async (issue) => {
          await journal.diagnose?.(issue);
        });
      }
    };
    const checkSelected = (record: RecoveryRecord) => {
      enqueue(record, false);
    };
    check.current = checkSelected;
    const renewKnown = (record: RecoveryRecord) =>
      renewAttempt(
        record,
        viewRef.current.finals[record.attemptId],
        workspace,
        controller.signal,
        current,
      );
    renew.current = renewKnown;
    leadRecovery(
      owner.scope,
      controller.signal,
      (leadership) => {
        leader = leadership;
        run();
      },
      (coordinationUnavailable) => {
        coordinationFailed = coordinationUnavailable;
        if (coordinationUnavailable) {
          automaticChecks.abort();
        } else {
          automaticChecks = new AbortController();
          run();
        }
        update((previous) => ({ ...previous, coordinationUnavailable }));
      },
    );
    run();
    const timer = window.setInterval(run, 1000);
    const unsubscribe = subscribeRecovery(run);
    const unsubscribeSends = ownSends.subscribe(() => {
      schedule();
      run();
    });
    return () => {
      controller.abort();
      window.clearInterval(timer);
      unsubscribe();
      unsubscribeSends();
      if (check.current === checkSelected) {
        check.current = () => undefined;
      }
      if (renew.current === renewKnown) {
        renew.current = renewNothing;
      }
    };
  }, [owner, journal, cache, ownSends]);
  const visible = view.owner === owner && owner !== null ? view : empty;
  // What is wrong with this browser's storage is no private fact, so a mask leaves it in its place.
  const disclosed = verified ? visible : { ...visible, failures: {} };
  // Invalidation hides disclosed results synchronously without aborting an identity-only check.
  const answers = disclosedAnswers(
    disclosed,
    (answer) => verified && answer.generation === generation,
  );
  const expire = () => {
    const now = readClocks();
    setView((previous) => disclosedAnswers(previous, (answer) => withinLifetime(answer, now)));
  };
  // Answers that no card shows, and so nothing renews, leave at their deadline too.
  useHeldFacts(oldestReading(askedAt(answers)), { refresh: null, expire });
  return {
    ...answers,
    presentations: Object.fromEntries(
      Object.entries(answers.presentations).flatMap(([id, { view: shown }]) =>
        shown === null ? [] : [[id, shown]],
      ),
    ),
    answered: renewableAnswers(answers),
    expire,
    renew: (record: RecoveryRecord) => renew.current(record),
    owner,
    subscribe,
    ownSends,
    check: (record: RecoveryRecord) => {
      check.current(record);
    },
  };
};

const RecoveryContext = createContext<ReturnType<typeof useRecoveryNotice> | null>(null);
/** One authenticated workspace owns recovery across route and loading boundaries. */
export const RecoveryProvider = ({
  children,
  identity,
}: {
  children: ReactNode;
  identity: OwnerScope | null;
}) => {
  const recovery = useRecoveryNotice(identity);
  return <RecoveryContext value={recovery}>{children}</RecoveryContext>;
};
export const useRecovery = () => {
  const recovery = useContext(RecoveryContext);
  if (recovery === null) {
    throw new Error("Recovery requires its workspace owner.");
  }
  return recovery;
};

/** What an editor shares with the recovery of its workspace. */
export const useEditorRecovery = () => useContext(RecoveryContext);
