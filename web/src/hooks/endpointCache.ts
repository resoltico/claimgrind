import { HeldPlaces } from "./listPlace";
import { PointerPress } from "./pointerPress";
import { Transfers } from "./transfers";
import { Openings } from "../operation/opening";
import { isDisclosureRefused } from "../api/outcomes";
import type { EndpointId, HumanDocument, Representation } from "@contracts/client";
import {
  linkedCaseReceipt,
  type ApiResult,
  type EndpointOutcome,
  type ServiceResponse,
} from "../protocol/types";
import { localNotice } from "../protocol/notices";
import {
  answerExpired,
  elapsedSince,
  leaseExpired,
  displayRefreshMs,
  privateDisplayLifetimeMs,
  readClocks,
  refreshDue,
  type Answered,
  type ClockReading,
  type PrivateView,
  type RefreshResult,
} from "./displayLease";
export type CacheSnapshot = Readonly<{
  result: ApiResult<EndpointOutcome> | null;
  previous: EndpointOutcome | null;
  loading: boolean;
  version: number;
}>;
export const isReadBusy = (result: ApiResult<EndpointOutcome>): boolean =>
  result.kind === "hostFailure" && result.failure.code === "RATE_LIMITED";

export const noAnswer: CacheSnapshot = { result: null, previous: null, loading: true, version: 0 };
/** A request under way. */
type Pending = Readonly<{
  answer: Promise<ApiResult<EndpointOutcome>>;
  sent: ClockReading;
  /** Its place among all requests of the cache. */
  order: number;
}>;
type Entry = {
  snapshot: CacheSnapshot;
  /** When the request behind the shown answer was sent. */
  sent: ClockReading | null;
  listeners: Set<() => void>;
  controller: AbortController | null;
  pending: Pending | null;
  request: ((signal: AbortSignal) => Promise<ApiResult<EndpointOutcome>>) | null;
  /** Names what is read, across the generations of a page. */
  read: string;
};
const compareNames = (left: string, right: string): number => {
  if (left < right) {
    return -1;
  }
  return left > right ? 1 : 0;
};
const previousOutcome = (result: ApiResult<EndpointOutcome>) => {
  if (result.kind === "outcome" && ["SUCCEEDED", "ACCEPTED"].includes(result.value.outcome.kind)) {
    return result.value;
  }
  return null;
};
type AttachmentInvalidation = { caseId: string; sequence: number | undefined };

const admittedRead = (reply: EndpointOutcome | null): HumanDocument | null => {
  if (reply === null || !("representation" in reply) || reply.representation !== "HUMAN") {
    return null;
  }
  const { outcome } = reply;
  return outcome.kind === "SUCCEEDED" && "document" in outcome ? outcome.document : null;
};

const retainsStaleAttachments = (
  previous: EndpointOutcome | null,
  change: AttachmentInvalidation,
) => {
  const basis = admittedRead(previous)?.attachmentObservation;
  return (
    basis?.caseId === change.caseId &&
    (change.sequence === undefined || basis.sequence < change.sequence)
  );
};

const isErasedCaseRead = (result: ApiResult<EndpointOutcome> | null, caseId: string) => {
  const document = admittedRead(result?.kind === "outcome" ? result.value : null);
  return (
    document?.subject.kind === "CASE" &&
    document.subject.caseId === caseId &&
    document.disclosure === "ERASED"
  );
};
/** The answer that brought a change of the attachments already shows it, so it need not be asked again. */
const showsChange = (
  result: ApiResult<EndpointOutcome> | null,
  { caseId, sequence }: AttachmentInvalidation,
) => {
  const basis = admittedRead(
    result?.kind === "outcome" ? result.value : null,
  )?.attachmentObservation;
  return sequence !== undefined && basis?.caseId === caseId && basis.sequence >= sequence;
};
const canonicalInput = (value: unknown): string => {
  if (Array.isArray(value)) {
    return `[${value.map(canonicalInput).join(",")}]`;
  }
  if (typeof value === "object" && value !== null) {
    return `{${Object.entries(value)
      .sort(([left], [right]) => compareNames(left, right))
      .map(([key, item]) => `${JSON.stringify(key)}:${canonicalInput(item)}`)
      .join(",")}}`;
  }
  return JSON.stringify(value) ?? "null";
};
/** Transport observations differ by owner, binding and representation; business identity does not. */
export const endpointCacheKey = (
  scope: string,
  endpoint: EndpointId,
  input: unknown,
  representation: Representation,
  installationId?: string,
): string =>
  `${scope}\u001f${installationId ?? ""}\u001f${representation}\u001f${endpoint}:${canonicalInput(input)}`;
export function typedResult<K extends EndpointId>(
  endpoint: K,
  result: ApiResult<EndpointOutcome> | null,
): ApiResult<ServiceResponse<K>> | null;
export function typedResult<K extends EndpointId, R extends Representation>(
  endpoint: K,
  result: ApiResult<EndpointOutcome> | null,
  representation: R,
): ApiResult<ServiceResponse<K, R>> | null;
export function typedResult<K extends EndpointId>(
  _endpoint: K,
  result: ApiResult<EndpointOutcome> | null,
  representation: Representation = "HUMAN",
): ApiResult<ServiceResponse<K, Representation>> | null {
  if (result === null || result.kind !== "outcome") {
    return result;
  }
  if ("representation" in result.value && result.value.representation !== representation) {
    return { kind: "deliveryFailure", notice: localNotice("incomplete") };
  }
  // oxlint-disable-next-line typescript/no-unsafe-type-assertion -- Cache keys bind endpoint and representation; the server owns payload admission.
  return result as ApiResult<ServiceResponse<K, Representation>>;
}

/** Identifies whose access an answer shows; null for views other than the requester's own. */
const requesterAuthority = (reply: EndpointOutcome | null): string | null => {
  const subject = admittedRead(reply)?.subject;
  return subject?.kind === "REQUESTER"
    ? JSON.stringify([
        subject.installationId,
        subject.actorId,
        subject.state,
        subject.authorityVersion,
      ])
    : null;
};
/** Refusals and erasures. Without an answer, nothing on screen changes. */
const takesFactsAway = (result: ApiResult<EndpointOutcome>): boolean => {
  if (result.kind !== "outcome") {
    return true;
  }
  const { outcome } = result.value;
  return (
    outcome.kind === "REJECTED" ||
    ("document" in outcome && outcome.document.disclosure === "ERASED")
  );
};
/** Classifies a refresh of facts on screen. Only a server that did not answer lets them stand. */
export const refreshResult = (result: ApiResult<EndpointOutcome>): RefreshResult => {
  if (previousOutcome(result) !== null) {
    return { kind: "RENEWED" };
  }
  if (result.kind === "outcome") {
    return result.value.outcome.kind === "FAILED"
      ? { kind: "FAILED", reply: result }
      : { kind: "WITHDRAWN" };
  }
  if (result.kind === "hostFailure" && result.status < 500 && !isReadBusy(result)) {
    return { kind: "WITHDRAWN" };
  }
  return { kind: "FAILED", reply: result };
};
/** Makes a view due as soon as the wait after a failed refresh ends. */
const neverSent: ClockReading = {
  monotonic: Number.NEGATIVE_INFINITY,
  wall: Number.NEGATIVE_INFINITY,
};
const firstRetryMs = 1_000;
/**
 * No refresh starts by itself sooner after another, whatever came of that one. A view whose answer did
 * not get younger is still due, and would otherwise be asked again before every paint.
 */
const refreshPauseMs = 1_000;
/** The requester is read first, then this many views at once. */
const concurrentRefreshes = 3;

const incomplete = (): ApiResult<EndpointOutcome> => ({
  kind: "deliveryFailure",
  notice: localNotice("incomplete"),
});

/** The answer of a request whose place a newer one took, or that nobody waits for any more. */
const superseded = incomplete();

/** When a request was sent, and what its answer may still show depends on. */
export type Asked = Readonly<{ sent: ClockReading; generation: number; display: number }>;

export class EndpointCache {
  private readonly entries = new Map<string, Entry>();
  private generation = 0;
  readonly places = new HeldPlaces();
  readonly transfers = new Transfers();
  readonly press = new PointerPress();
  private readonly views = new Set<PrivateView>();
  private round: Promise<RefreshResult> | null = null;
  private nextRound: Promise<RefreshResult> | null = null;
  private roundEnded: ClockReading | null = null;
  /** How many requests were sent so far, and how many of them came before the round under way. */
  private requests = 0;
  private tooEarly = 0;
  private failures = 0;
  private heldBack: {
    from: ClockReading;
    delayMs: number;
    reply: ApiResult<EndpointOutcome>;
  } | null = null;
  /** Answers that a mask removed. A view may hold one until it reloads; it no longer counts. */
  private readonly masked = new WeakSet<ClockReading>();
  private displayGeneration = 0;
  private displayOpen: boolean;
  private readonly available: () => boolean;

  constructor(available: () => boolean = () => true) {
    this.available = available;
    this.displayOpen = available();
  }

  /** Every mounted view that shows private facts registers here; the oldest one ends the lease. */
  registerView = (view: PrivateView) => {
    this.views.add(view);
    this.viewsChanged();
    return () => {
      this.views.delete(view);
      this.viewsChanged();
    };
  };

  private readonly viewListeners = new Set<() => void>();
  /** Reports that views came or left, or got another answer. */
  subscribeViews = (listener: () => void) => {
    this.viewListeners.add(listener);
    return () => {
      this.viewListeners.delete(listener);
    };
  };
  /** A view that keeps its answer itself calls this once it shows another one. */
  viewsChanged = (): void => {
    this.viewListeners.forEach((listener) => {
      listener();
    });
  };
  /**
   * Whether every view on the page has its answer, a failure included: what the page does not show
   * now is then not on its way either.
   */
  isAnswered = (): boolean =>
    this.displayOpen &&
    this.available() &&
    [...this.views].every((view) => {
      const answer = view.answer();
      return view.refresh === null || (answer !== null && !this.masked.has(answer.sent));
    });

  display = (): number => this.displayGeneration;
  admitsDisplay = (generation: number): boolean =>
    this.admitsReply(generation) && !leaseExpired(this.shownViews(), readClocks());

  /** A fresh answer may be kept although an older one elsewhere ended the lease. */
  private admitsReply(generation: number): boolean {
    return generation === this.displayGeneration && this.displayOpen && this.available();
  }

  /** Whether an answer may still be shown: neither masked since its request nor too old. */
  admitsAnswer = ({ sent, display }: Readonly<{ sent: ClockReading; display: number }>): boolean =>
    this.admitsReply(display) && elapsedSince(sent, readClocks()) < privateDisplayLifetimeMs;

  /** The kept answers whose own time is up. They leave alone; the rest of the page stays. */
  expiredAnswers = (): (() => void)[] => {
    const now = readClocks();
    return [...this.views].flatMap(({ answer, expire }) => {
      const shown = answer();
      return expire !== undefined && shown !== null && answerExpired(shown, now) ? [expire] : [];
    });
  };

  private shownViews(): PrivateView[] {
    return [...this.views].filter((view) => {
      const answer = view.answer();
      return answer !== null && !this.masked.has(answer.sent);
    });
  }

  private readonly maskListeners = new Set<() => void>();
  /** Reports that access is about to be checked, while the page still shows its facts. */
  subscribeMask = (listener: () => void) => {
    this.maskListeners.add(listener);
    return () => {
      this.maskListeners.delete(listener);
    };
  };

  changeDisplay = (active: boolean): void => {
    this.maskListeners.forEach((listener) => {
      listener();
    });
    this.displayOpen = active;
    this.maskDisplay();
  };

  maskDisplay = (): void => {
    this.press.forget();
    this.displayGeneration += 1;
    for (const view of this.views) {
      const answer = view.answer();
      if (answer?.facts === true) {
        this.masked.add(answer.sent);
      }
    }
    this.invalidateSnapshots(undefined, true);
  };

  /** After a failed refresh, no other one starts by itself until the wait is over. */
  private waitingReply(): ApiResult<EndpointOutcome> | null {
    return this.heldBack !== null &&
      elapsedSince(this.heldBack.from, readClocks()) < this.heldBack.delayMs
      ? this.heldBack.reply
      : null;
  }

  /** Only a busy server holds back a view that someone opens. Another failure was not its own. */
  private busyReply(): ApiResult<EndpointOutcome> | null {
    const waiting = this.waitingReply();
    return waiting !== null && isReadBusy(waiting) ? waiting : null;
  }

  private holdBack(reply: ApiResult<EndpointOutcome>): void {
    this.failures += 1;
    const advised = reply.kind === "hostFailure" ? (reply.retryAfterMs ?? 0) : 0;
    const growing = Math.min(firstRetryMs * 2 ** (this.failures - 1), privateDisplayLifetimeMs);
    this.heldBack = { from: readClocks(), delayMs: Math.max(advised, growing), reply };
  }

  private readonly pausing = (): boolean =>
    this.roundEnded !== null && elapsedSince(this.roundEnded, readClocks()) < refreshPauseMs;

  /** Starts a refresh before the lease ends, unless the server asked to wait. */
  refreshWhenDue = (): void => {
    if (
      this.round === null &&
      !this.pausing() &&
      this.waitingReply() === null &&
      refreshDue(this.shownViews(), readClocks())
    ) {
      void this.startRound("BEFORE_DEADLINE");
    }
  };

  /**
   * Requests fresh access for someone who came back to a window that kept its lease. A refresh
   * under way may have asked before they left, so one more follows it, unless the server is busy.
   */
  refreshOnReturn = async (): Promise<void> => {
    await this.round;
    if (this.round === null && this.nextRound === null && this.waitingReply() === null) {
      await this.startRound("NOW");
    }
  };

  /** Requests fresh access now. A caller during a refresh gets the one that starts after it. */
  revalidate = (): Promise<RefreshResult> => {
    if (this.round === null) {
      return this.startRound("NOW");
    }
    this.nextRound ??= this.round.then(() => {
      this.nextRound = null;
      return this.startRound("NOW");
    });
    return this.nextRound;
  };

  /**
   * Before a deadline, views whose answer is young are left alone, and a request already under way
   * serves. Someone who asks now may do so because something changed, so an answer to an earlier
   * request does not count.
   */
  private startRound(reason: "BEFORE_DEADLINE" | "NOW"): Promise<RefreshResult> {
    this.tooEarly = reason === "NOW" ? this.requests : 0;
    const round = this.refreshViews(
      reason === "NOW" ? 0 : privateDisplayLifetimeMs - displayRefreshMs,
    ).finally(() => {
      this.round = null;
      this.roundEnded = readClocks();
    });
    this.round = round;
    return round;
  }

  private async refreshViews(minimumAgeMs: number): Promise<RefreshResult> {
    const { generation } = this;
    const now = readClocks();
    const due = new Map<PrivateView["key"], PrivateView>();
    for (const view of this.shownViews()) {
      const answer = view.answer();
      if (
        view.refresh !== null &&
        answer !== null &&
        (!answer.facts || elapsedSince(answer.sent, now) >= minimumAgeMs)
      ) {
        due.set(view.key, view);
      }
    }
    const leading = [...due.values()].filter((view) => view.leads);
    const others = [...due.values()].filter((view) => !view.leads);
    let outcome: RefreshResult = { kind: "RENEWED" };
    let stopped = false;
    const refresh = async (view: PrivateView): Promise<void> => {
      if (stopped || !this.views.has(view) || view.refresh === null) {
        return;
      }
      const result = await view.refresh();
      if (generation !== this.generation) {
        // A mask or an invalidation since then requests its own answers.
        stopped = true;
        return;
      }
      if (result.kind === "RENEWED" || result.kind === "SUPERSEDED") {
        return;
      }
      stopped = true;
      outcome = result;
      if (result.kind === "WITHDRAWN") {
        this.changeDisplay(true);
      } else {
        this.holdBack(result.reply);
      }
    };
    await Promise.all(leading.map(refresh));
    const work = async (): Promise<void> => {
      const view = others.shift();
      if (view !== undefined) {
        await refresh(view);
        await work();
      }
    };
    await Promise.all(Array.from({ length: concurrentRefreshes }, work));
    if (!stopped) {
      this.failures = 0;
      this.heldBack = null;
    }
    return outcome;
  }

  private readonly attachmentDisclosures = new Map<string, number>();
  private readonly erasedAttachmentCases = new Set<string>();
  attachmentsErased = (caseId: string): boolean => this.erasedAttachmentCases.has(caseId);
  observeAttachmentErasure = (caseId: string): boolean => {
    if (this.attachmentsErased(caseId)) {
      return false;
    }
    this.erasedAttachmentCases.add(caseId);
    this.reportRefusal();
    this.invalidateSnapshots({ caseId, sequence: undefined });
    return true;
  };
  observeCaseErasure = (document: HumanDocument): void => {
    if (document.subject.kind === "CASE" && document.disclosure === "ERASED") {
      this.observeAttachmentErasure(document.subject.caseId);
    }
  };
  permitsAttachmentReceipt = (receipt: HumanDocument): boolean => {
    const fields = receipt.attachmentObservation;
    return (
      receipt.subject.kind !== "RECEIPT" ||
      fields === undefined ||
      receipt.disclosure === "ERASED" ||
      !this.attachmentsErased(fields.caseId)
    );
  };
  observeAttachmentReceipt = (receipt: HumanDocument): boolean => {
    if (receipt.subject.kind !== "RECEIPT") {
      return true;
    }
    const fields = receipt.attachmentObservation;
    if (receipt.disclosure === "ERASED") {
      const caseId = fields?.caseId ?? linkedCaseReceipt(receipt)?.caseId;
      if (caseId !== undefined) {
        this.observeAttachmentErasure(caseId);
      }
      return true;
    }
    if (fields === undefined) {
      return true;
    }
    const { caseId, sequence } = fields;
    if (this.attachmentsErased(caseId)) {
      return false;
    }
    this.confirmAttachmentChange(caseId, sequence);
    return true;
  };
  attachmentDisclosure = (caseId: string): number | undefined =>
    this.attachmentDisclosures.get(caseId);
  private admitAttachmentSequence(caseId: string, sequence: number, confirmedChange: boolean) {
    if (this.attachmentsErased(caseId)) {
      return false;
    }
    const last = this.attachmentDisclosure(caseId);
    if (last === undefined || sequence > last) {
      this.attachmentDisclosures.set(caseId, sequence);
      if (last !== undefined || confirmedChange) {
        this.invalidateSnapshots({ caseId, sequence });
      }
      return true;
    }
    return sequence === last;
  }
  observeAttachmentDisclosure = (caseId: string, sequence: number): boolean =>
    this.admitAttachmentSequence(caseId, sequence, false);
  confirmAttachmentChange = (caseId: string, sequence: number): void => {
    this.admitAttachmentSequence(caseId, sequence, true);
  };
  private readonly refusalListeners = new Set<() => void>();
  /** Reports refused reads and erased cases. What a mask set aside must then not return. */
  subscribeRefusal = (listener: () => void) => {
    this.refusalListeners.add(listener);
    return () => {
      this.refusalListeners.delete(listener);
    };
  };
  /** The reads whose last answer was a refusal. */
  private readonly refusedReads = new Set<string>();
  private readonly repeated = new WeakSet<ApiResult<EndpointOutcome>>();
  private observeRefusal(read: string, result: ApiResult<EndpointOutcome>): void {
    if (this.refusedReads.has(read)) {
      this.repeated.add(result);
    } else {
      this.refusedReads.add(read);
      this.reportRefusal();
    }
  }
  /** A read that was refused before and is refused again takes nothing away from the page. */
  repeatsRefusal = (result: ApiResult<EndpointOutcome>): boolean => this.repeated.has(result);
  /** What the page's editors were opened with. */
  readonly openings = new Openings();
  private authority: string | null = null;
  private changesAccess(result: ApiResult<EndpointOutcome>): boolean {
    const authority = requesterAuthority(previousOutcome(result));
    return this.authority !== null && authority !== null && authority !== this.authority;
  }
  /**
   * What an answer waits for before it may replace something on screen, or null. One that takes facts
   * away never waits. The time in which an answer may be shown goes on meanwhile.
   */
  pressBefore = (
    result: ApiResult<EndpointOutcome>,
    releasesAtSending: number,
  ): Promise<void> | null =>
    takesFactsAway(result) || this.changesAccess(result)
      ? null
      : this.press.over(releasesAtSending);
  /**
   * Whether an answer about the requester shows another person or changed access. Everything else
   * was then read under access that no longer holds, so it goes. Only this answer is current.
   */
  private releasesEarlierAccess(result: ApiResult<EndpointOutcome>): boolean {
    const authority = requesterAuthority(previousOutcome(result));
    if (authority === null || authority === this.authority) {
      return false;
    }
    const changed = this.changesAccess(result);
    this.authority = authority;
    if (changed) {
      this.reportRefusal();
      this.maskDisplay();
    }
    return changed;
  }
  /** A refused operation takes the same away as a refused read, and every view is asked again. */
  observeOperationRefusal = (): void => {
    this.reportRefusal();
    this.maskDisplay();
  };
  private reportRefusal(): void {
    this.openings.release();
    this.transfers.refuse();
    this.refusalListeners.forEach((listener) => {
      listener();
    });
  }
  private readonly invalidationListeners = new Set<() => void>();
  invalidation = (): number => this.generation;
  /** To be read as a request is sent: its answer counts from then, and a mask since hides it. */
  asking = (): Asked => ({
    sent: readClocks(),
    generation: this.generation,
    display: this.displayGeneration,
  });
  subscribeInvalidation = (listener: () => void) => {
    this.invalidationListeners.add(listener);
    return () => {
      this.invalidationListeners.delete(listener);
    };
  };
  private entry(key: string): Entry {
    let entry = this.entries.get(key);
    if (entry === undefined) {
      entry = {
        snapshot: noAnswer,
        sent: null,
        listeners: new Set(),
        controller: null,
        pending: null,
        request: null,
        read: key,
      };
      this.entries.set(key, entry);
    }
    return entry;
  }
  snapshot = (key: string): CacheSnapshot =>
    this.admitsDisplay(this.displayGeneration)
      ? (this.entries.get(key)?.snapshot ?? noAnswer)
      : noAnswer;
  subscribe = (key: string, listener: () => void) => {
    const entry = this.entry(key);
    entry.listeners.add(listener);
    return () => {
      entry.listeners.delete(listener);
      if (entry.listeners.size === 0) {
        entry.controller?.abort();
        this.entries.delete(key);
      }
    };
  };
  private publish(entry: Entry, next: Omit<CacheSnapshot, "version">): void {
    entry.snapshot = { ...next, version: entry.snapshot.version + 1 };
    entry.listeners.forEach((listener) => {
      listener();
    });
    this.viewsChanged();
  }
  /**
   * Reads what a view does not have yet, or `renews` a list's page. Requests for the same share an
   * answer, but a refresh joins only one that is not too early for it.
   */
  fetch = (
    key: string,
    request: (signal: AbortSignal) => Promise<ApiResult<EndpointOutcome>>,
    renews = false,
    read = key,
  ): Promise<Answered> => {
    const entry = this.entry(key);
    entry.read = read;
    if (!this.admitsDisplay(this.displayGeneration)) {
      return Promise.resolve({ result: incomplete(), sent: readClocks() });
    }
    const underWay = renews ? this.recentRequest(entry) : entry.pending;
    if (underWay !== null) {
      if (!entry.snapshot.loading) {
        this.startLoading(entry);
      }
      return this.answerTo(underWay);
    }
    const waiting = renews ? null : this.busyReply();
    if (waiting !== null) {
      entry.sent = neverSent;
      this.publish(entry, { result: waiting, previous: null, loading: false });
      return Promise.resolve({ result: waiting, sent: readClocks() });
    }
    this.startLoading(entry);
    return this.answerTo(this.send(entry, request));
  };
  private startLoading(entry: Entry): void {
    this.publish(entry, { result: null, previous: entry.snapshot.previous, loading: true });
  }
  /** One already under way, as after an invalidation, serves a refresh unless it was sent too early. */
  private recentRequest({ pending }: Entry): Pending | null {
    return pending !== null && pending.order > this.tooEarly ? pending : null;
  }
  /** Whoever waits for a request whose place a newer one took gets the answer to that one. */
  private async answerTo(request: Pending): Promise<Answered> {
    const result = await request.answer;
    const next = result === superseded ? this.replacements.get(request) : undefined;
    return next === undefined ? { result, sent: request.sent } : this.answerTo(next);
  }
  /** The newer request that took the place of one under way. */
  private readonly replacements = new WeakMap<Pending, Pending>();
  /** The shown answer stays until a fresh one arrives, and stands if the server fails. */
  refresh = async (
    key: string,
    request: (signal: AbortSignal) => Promise<ApiResult<EndpointOutcome>>,
  ): Promise<RefreshResult> => {
    const entry = this.entry(key);
    const { result: answered, previous } = entry.snapshot;
    const shown = answered === null ? previous : previousOutcome(answered);
    const judge = (result: ApiResult<EndpointOutcome>): RefreshResult => {
      const judged = refreshResult(result);
      if (shown === null) {
        // No facts wait for this answer. Only a busy server concerns the other views.
        return isReadBusy(result) ? judged : { kind: "RENEWED" };
      }
      return judged;
    };
    const { answer } =
      this.recentRequest(entry) ??
      this.send(entry, request, (reply) => shown === null || judge(reply).kind === "RENEWED");
    const result = await answer;
    return result === superseded ? { kind: "SUPERSEDED" } : judge(result);
  };
  /** While the entry loads, every answer ends that. Otherwise `replaces` decides about it. */
  private send(
    entry: Entry,
    request: (signal: AbortSignal) => Promise<ApiResult<EndpointOutcome>>,
    replaces: (result: ApiResult<EndpointOutcome>) => boolean = () => true,
  ): Pending {
    const generation = this.displayGeneration;
    entry.request = request;
    entry.controller?.abort();
    const controller = new AbortController();
    entry.controller = controller;
    this.requests += 1;
    const order = this.requests;
    const sent = readClocks();
    const receive = (result: ApiResult<EndpointOutcome>): ApiResult<EndpointOutcome> => {
      if (entry.controller !== controller || controller.signal.aborted) {
        return superseded;
      }
      entry.pending = null;
      let released = false;
      if (isDisclosureRefused(result)) {
        this.observeRefusal(entry.read, result);
      } else if (result.kind === "outcome") {
        this.refusedReads.delete(entry.read);
        released = this.releasesEarlierAccess(result);
      }
      const display = released ? this.displayGeneration : generation;
      const admitted = this.admitsAnswer({ sent, display }) ? result : incomplete();
      if (released || entry.snapshot.loading || replaces(admitted)) {
        entry.sent = sent;
        this.publish(entry, {
          result: admitted,
          loading: false,
          previous: previousOutcome(admitted),
        });
      }
      return admitted;
    };
    const releases = this.press.releases();
    const answer = request(controller.signal).then(
      (result) =>
        this.pressBefore(result, releases)?.then(() => receive(result)) ?? receive(result),
    );
    const pending = { answer, sent, order };
    if (entry.pending !== null) {
      this.replacements.set(entry.pending, pending);
    }
    entry.pending = pending;
    return pending;
  }
  /** An answer nobody showed may have outlived its deadline without ending the lease. */
  dropExpired = (key: string): void => {
    const entry = this.entries.get(key);
    if (
      entry !== undefined &&
      entry.sent !== null &&
      entry.pending === null &&
      elapsedSince(entry.sent, readClocks()) >= privateDisplayLifetimeMs
    ) {
      entry.sent = null;
      this.publish(entry, { result: null, previous: null, loading: true });
    }
  };
  /** What the lease needs to know about a cached answer, including one kept while it reloads. */
  answer = (key: string): ReturnType<PrivateView["answer"]> => {
    const entry = this.entries.get(key);
    if (entry === undefined || entry.sent === null) {
      return null;
    }
    const { result, previous } = entry.snapshot;
    return result === null && previous === null
      ? null
      : { sent: entry.sent, facts: previous !== null };
  };
  /**
   * Always sends: someone who asks again may do so because something changed, which a request under
   * way need not show.
   */
  retry = (key: string): void => {
    const entry = this.entries.get(key);
    if (entry?.request && this.admitsDisplay(this.displayGeneration)) {
      this.startLoading(entry);
      this.send(entry, entry.request);
    }
  };
  invalidate = (): void => {
    this.invalidateSnapshots();
  };
  private invalidateSnapshots(change?: AttachmentInvalidation, mask = false): void {
    this.generation += 1;
    for (const entry of this.entries.values()) {
      if (
        change !== undefined &&
        (showsChange(entry.snapshot.result, change) ||
          (this.attachmentsErased(change.caseId) &&
            isErasedCaseRead(entry.snapshot.result, change.caseId)))
      ) {
        continue;
      }
      entry.controller?.abort();
      entry.pending = null;
      const { previous } = entry.snapshot;
      this.publish(entry, {
        result: null,
        previous:
          mask || (change !== undefined && retainsStaleAttachments(previous, change))
            ? null
            : previous,
        loading: true,
      });
    }
    this.invalidationListeners.forEach((listener) => {
      listener();
    });
  }
}
