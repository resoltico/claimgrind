import {
  askedAt,
  attemptFeedback,
  disclosedAnswers,
  finalWithoutFacts,
  renewableAnswers,
  withinLifetime,
  withoutAttempt,
  type RecoveryAnswers,
  type RecoveryFinalAnswer,
} from "./recoveryAnswers";
import {
  leadRecovery,
  lookupHasFeedback,
  recoveryLookup,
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
import {
  oldestReading,
  readClocks,
  type ClockReading,
  type RefreshResult,
} from "../hooks/displayLease";
import { useEndpointCache, useHeldFacts } from "../hooks/EndpointProvider";
import { useRecoveryJournal } from "./JournalContext";
import { subscribeRecovery } from "./indexedJournal";
import {
  sameRecoveryScope,
  type JournalIssue,
  type RecoveryScope,
  type RecoveryRecord,
} from "../protocol/recoveryJournal";
import { service } from "../api/service";
import { isDisclosureRefused } from "../api/outcomes";

import type { Notice } from "../protocol/notices";
import type { EndpointCache } from "../hooks/endpointCache";

type RecoveryOwner = OwnerScope & { scope: RecoveryScope; credential: string };
type RecoveryOwnerIdentity = OwnerScope & { credential: string };
type RecoveryObserver = (reply: RecoveryReply, owner: RecoveryOwner) => void;

type RecoveryView = RecoveryAnswers & {
  owner: RecoveryOwner | null;
  operations: ReadonlyArray<RecoveryRecord>;
  busy: string | null;
  notice: Notice | null;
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
  busy: null,
  notice: null,
  coordinationUnavailable: false,
  journalIssues: [],
};

type UpdateRecovery = (change: (previous: RecoveryView) => RecoveryView) => void;
const settleFinal = async (
  final: RecoveryFinalAnswer,
  disclose: boolean,
  journal: ReturnType<typeof useRecoveryJournal>,
  update: UpdateRecovery,
  cache: EndpointCache,
) => {
  const { attemptId } = final.record;
  // An answer that may no longer be shown says all the same what became of the change.
  const show = (previous: RecoveryView): RecoveryAnswers["finals"][string] =>
    disclose && final.generation === cache.invalidation()
      ? final
      : { ...finalWithoutFacts(final), ...previous.finals[attemptId], cleanup: null };
  update((previous) => ({
    ...previous,
    notice: null,
    finals: { ...previous.finals, [attemptId]: show(previous) },
    presentations: withoutAttempt(previous.presentations, attemptId),
  }));
  try {
    await (journal.confirm?.(final.record) ?? journal.remove(final.record));
    update((previous) => ({
      ...previous,
      operations: previous.operations.filter((item) => item.attemptId !== attemptId),
    }));
  } catch {
    update((previous) => ({
      ...previous,
      finals: {
        ...previous.finals,
        [attemptId]: {
          ...(previous.finals[attemptId] ?? finalWithoutFacts(final)),
          cleanup: { kind: "local", reason: "recoveryCleanupUnavailable" },
        },
      },
    }));
  }
};

/** After a refusal, the change stays known as recorded or not, without its facts. */
const withoutRenewal = (finals: RecoveryAnswers["finals"], attemptId: string) => {
  const answer = finals[attemptId];
  return answer === undefined
    ? finals
    : { ...finals, [attemptId]: { ...finalWithoutFacts(answer), renews: false } };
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
  journal: ReturnType<typeof useRecoveryJournal>;
  cache: EndpointCache;
  update: UpdateRecovery;
  observe: (record: RecoveryRecord, reply: RecoveryReply) => void;
  /** The attempt has its final answer. */
  settled: (record: RecoveryRecord) => void;
};
type Asked = { generation: number; sent: ClockReading };
const asking = (cache: EndpointCache): Asked => ({
  generation: cache.invalidation(),
  sent: readClocks(),
});

const publishReply = async (
  record: RecoveryRecord,
  result: RecoveryReply,
  asked: Asked,
  { journal, cache, update, observe, settled }: Workspace,
) => {
  const { sent } = asked;
  const { disclose, generation } = observeReceipt(result, cache, asked.generation);
  if (disclose && generation === cache.invalidation()) {
    observe(record, result);
  }
  const feedback = attemptFeedback(result);
  if (feedback.kind === "pending") {
    update((previous) => ({
      ...previous,
      notice: null,
      finals: withoutAttempt(previous.finals, record.attemptId),
      presentations: {
        ...previous.presentations,
        [record.attemptId]: { generation, sent, renews: true, view: feedback.view },
      },
    }));
    return;
  }
  if (feedback.kind === "notice") {
    update((previous) => ({
      ...previous,
      notice: feedback.notice,
      finals: isDisclosureRefused(result)
        ? withoutRenewal(previous.finals, record.attemptId)
        : previous.finals,
      presentations: withoutAttempt(previous.presentations, record.attemptId),
    }));
    return;
  }
  await settleFinal(
    {
      record,
      generation,
      sent,
      renews: feedback.renews,
      outcome: feedback.outcome,
      cleanup: null,
    },
    disclose,
    journal,
    update,
    cache,
  );
  settled(record);
};

const checkAttempt = async (
  record: RecoveryRecord,
  workspace: Workspace,
  signal: AbortSignal,
  current: () => boolean,
  automatic: boolean,
) => {
  const { owner, cache } = workspace;
  const asked = asking(cache);
  const result = await recoveryLookup(record, owner.credential, owner.sessionEpoch, signal, {
    admitted: current,
    automatic,
  });
  if (current() && lookupHasFeedback(result)) {
    await publishReply(record, result, asked, workspace);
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
  const { owner, cache, update } = workspace;
  const asked = asking(cache);
  const result = await service.operationGet(
    record.operationId,
    owner.credential,
    record.installationId,
    signal,
  );
  if (!current()) {
    return { kind: "SUPERSEDED" };
  }
  const feedback = attemptFeedback(result);
  if (feedback.kind === "notice" && !isDisclosureRefused(result)) {
    // The earlier answer stands with its own deadline.
    return { kind: "FAILED", reply: result };
  }
  if (known === undefined || feedback.kind !== "final") {
    await publishReply(record, result, asked, workspace);
    return { kind: "RENEWED" };
  }
  // The attempt is settled, so only its facts are replaced.
  const { disclose, generation } = observeReceipt(result, cache, asked.generation);
  if (!disclose || generation !== cache.invalidation()) {
    return { kind: "SUPERSEDED" };
  }
  update((previous) => {
    const answer = previous.finals[record.attemptId];
    return answer === undefined
      ? previous
      : {
          ...previous,
          finals: {
            ...previous.finals,
            [record.attemptId]: {
              ...answer,
              generation,
              sent: asked.sent,
              renews: feedback.renews,
              outcome: feedback.outcome,
            },
          },
        };
  });
  return { kind: "RENEWED" };
};

/** Repeated identity-only reads become final on the service; recovery never resubmits a change. */
const verifiedRecoveryIdentity = (
  identity: RecoveryOwnerIdentity | null,
  credential: string,
  epoch: number,
) =>
  identity?.credential === credential &&
  identity.serviceOrigin === location.origin &&
  identity.sessionEpoch === epoch
    ? identity
    : null;
const useRecoveryNotice = (identity: RecoveryOwnerIdentity | null) => {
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
  const identified = verifiedRecoveryIdentity(identity, credential, epoch);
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
    () => (scope === null ? null : { ...scope, scope, credential, sessionEpoch: epoch }),
    [scope, credential, epoch],
  );
  const latest = useRef(owner);
  useLayoutEffect(() => {
    latest.current = owner;
  }, [owner]);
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
    const scheduled = new Set<string>();
    const current = () => !controller.signal.aborted && latest.current === owner;
    const update = (change: (previous: RecoveryView) => RecoveryView) => {
      if (current()) {
        setView((previous) => change(previous.owner === owner ? previous : { ...empty, owner }));
      }
    };
    const workspace: Workspace = {
      owner,
      journal,
      cache,
      update,
      observe: (record, reply) => {
        for (const observer of observers.current.get(record.operationId) ?? []) {
          observer(reply, owner);
        }
      },
      settled: (record) => {
        observed.add(record.attemptId);
      },
    };
    const unavailable = () => {
      update((previous) => ({
        ...previous,
        notice: { kind: "local", reason: "recoveryListingUnavailable" },
      }));
    };
    const enqueue = (
      record: RecoveryRecord,
      automatic: boolean,
      leadership?: RecoveryLeadership,
    ) => {
      const signal = automatic
        ? AbortSignal.any([
            controller.signal,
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
      scheduled.add(record.attemptId);
      update((previous) => ({ ...previous, busy: record.attemptId }));
      void checkAttempt(record, workspace, signal, attemptCurrent, automatic)
        .catch(unavailable)
        .finally(() => {
          scheduled.delete(record.attemptId);
          update((previous) => ({
            ...previous,
            busy: previous.busy === record.attemptId ? null : previous.busy,
          }));
        });
    };
    const scheduleCandidates = (
      operations: ReadonlyArray<RecoveryRecord>,
      handoffs: ReadonlyArray<RecoveryRecord>,
    ) => {
      const authority = leader?.current() === true ? leader : null;
      update((previous) => ({
        ...previous,
        operations: authority === null ? [...operations, ...handoffs] : operations,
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
      scheduleCandidates(
        pendingRecords,
        unobservedHandoffs(
          owner.scope,
          pendingRecords,
          confirmations,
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
        pendingRecords = (await journal.list(owner.scope, issue)).filter((record) =>
          sameRecoveryScope(owner.scope, record),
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
    return () => {
      controller.abort();
      window.clearInterval(timer);
      unsubscribe();
      if (check.current === checkSelected) {
        check.current = () => undefined;
      }
      if (renew.current === renewKnown) {
        renew.current = renewNothing;
      }
    };
  }, [owner, journal, cache]);
  const visible = view.owner === owner && owner !== null ? view : empty;
  const disclosed = verified
    ? visible
    : {
        ...visible,
        notice: null,
        coordinationUnavailable: false,
        journalIssues: [],
      };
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
  identity: RecoveryOwnerIdentity | null;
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

export const useRecoverySubscription = () => useContext(RecoveryContext)?.subscribe ?? null;
