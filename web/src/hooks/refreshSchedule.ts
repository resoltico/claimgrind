import type { ApiResult, EndpointOutcome } from "../protocol/types";
import {
  displayRefreshMs,
  elapsedSince,
  privateDisplayLifetimeMs,
  readClocks,
  refreshDue,
  type ClockReading,
  type PrivateView,
  type RefreshResult,
} from "./displayLease";
import type { PrivateViews } from "./privateViews";

export const isReadBusy = (result: ApiResult<EndpointOutcome>): boolean =>
  result.kind === "hostFailure" && result.failure.code === "RATE_LIMITED";

const firstRetryMs = 1_000;
/**
 * No refresh starts by itself sooner after another, whatever came of that one. A view whose answer did
 * not get younger is still due, and would otherwise be asked again before every paint.
 */
const refreshPauseMs = 1_000;
/** The requester is read first, then this many views at once. */
const concurrentRefreshes = 3;

/** What a refresh needs to know of the cache whose answers it renews. */
type RefreshSource = Readonly<{
  /** How many requests were sent so far. */
  requestsSent: () => number;
  /** Changes with every mask and invalidation. */
  generation: () => number;
  /** Takes the facts off the page after access to one of them was refused. */
  withdraw: () => void;
}>;

/** Decides when the views on the page ask again: before their lease ends, or because someone asks. */
export class RefreshSchedule {
  private round: Promise<RefreshResult> | null = null;
  private nextRound: Promise<RefreshResult> | null = null;
  private roundEnded: ClockReading | null = null;
  /** How many requests came before the round under way, if their answers do not count for it. */
  private tooEarly = 0;
  private failures = 0;
  private heldBack: {
    from: ClockReading;
    delayMs: number;
    reply: ApiResult<EndpointOutcome>;
  } | null = null;
  private readonly views: PrivateViews;
  private readonly source: RefreshSource;

  constructor(views: PrivateViews, source: RefreshSource) {
    this.views = views;
    this.source = source;
  }

  /** Whether the answer to the request of this place counts for a refresh. */
  admitsRequest = (order: number): boolean => order > this.tooEarly;

  /** After a failed refresh, no other one starts by itself until the wait is over. */
  private waitingReply(): ApiResult<EndpointOutcome> | null {
    return this.heldBack !== null &&
      elapsedSince(this.heldBack.from, readClocks()) < this.heldBack.delayMs
      ? this.heldBack.reply
      : null;
  }

  /** Only a busy server holds back a view that someone opens. Another failure was not its own. */
  busyReply(): ApiResult<EndpointOutcome> | null {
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
  startWhenDue = (): void => {
    if (
      this.round === null &&
      !this.pausing() &&
      this.waitingReply() === null &&
      refreshDue(this.views.shown(), readClocks())
    ) {
      void this.startRound("BEFORE_DEADLINE");
    }
  };

  /**
   * Requests fresh access for someone who came back to a window that kept its lease. A refresh
   * under way may have asked before they left, so one more follows it, unless the server is busy.
   */
  startOnReturn = async (): Promise<void> => {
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
    this.tooEarly = reason === "NOW" ? this.source.requestsSent() : 0;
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
    const generation = this.source.generation();
    const now = readClocks();
    const due = new Map<PrivateView["key"], PrivateView>();
    for (const view of this.views.shown()) {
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
      if (generation !== this.source.generation()) {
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
        this.source.withdraw();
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
}
