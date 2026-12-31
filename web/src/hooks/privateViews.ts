import {
  answerExpired,
  leaseExpired,
  readClocks,
  type ClockReading,
  type PrivateView,
} from "./displayLease";

/** The mounted views that show private facts, and which of their answers still count. */
export class PrivateViews {
  private readonly views = new Set<PrivateView>();
  /** Answers that a mask removed. A view may hold one until it reloads; it no longer counts. */
  private readonly masked = new WeakSet<ClockReading>();
  private readonly listeners = new Set<() => void>();

  /** Every mounted view that shows private facts registers here; the oldest one ends the lease. */
  register = (view: PrivateView) => {
    this.views.add(view);
    this.changed();
    return () => {
      this.views.delete(view);
      this.changed();
    };
  };
  has = (view: PrivateView): boolean => this.views.has(view);

  /** Reports that views came or left, or got another answer. */
  subscribe = (listener: () => void) => {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  };
  /** A view that keeps its answer itself calls this once it shows another one. */
  changed = (): void => {
    this.listeners.forEach((listener) => {
      listener();
    });
  };

  /** Whether every view has its answer, a failure included. */
  areAnswered = (): boolean =>
    [...this.views].every((view) => {
      const answer = view.answer();
      return view.refresh === null || (answer !== null && !this.masked.has(answer.sent));
    });

  shown = (): PrivateView[] =>
    [...this.views].filter((view) => {
      const answer = view.answer();
      return answer !== null && !this.masked.has(answer.sent);
    });

  leaseExpired = (): boolean => leaseExpired(this.shown(), readClocks());

  /** The kept answers whose own time is up. They leave alone; the rest of the page stays. */
  expired = (): (() => void)[] => {
    const now = readClocks();
    return [...this.views].flatMap(({ answer, expire }) => {
      const shown = answer();
      return expire !== undefined && shown !== null && answerExpired(shown, now) ? [expire] : [];
    });
  };

  mask = (): void => {
    for (const view of this.views) {
      const answer = view.answer();
      if (answer?.facts === true) {
        this.masked.add(answer.sent);
      }
    }
  };
}
