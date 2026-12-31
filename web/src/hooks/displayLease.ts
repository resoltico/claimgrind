import type { ApiResult, EndpointOutcome } from "../protocol/types";

/** How long private facts may be painted after the request that authorized them was sent. */
export const privateDisplayLifetimeMs = 15_000;
/** Fresh access is requested this long after the oldest answer on screen was requested. */
export const displayRefreshMs = 12_000;

/** Browsers may stop the monotonic clock while the computer sleeps, so a lease reads both. */
export type ClockReading = Readonly<{ monotonic: number; wall: number }>;
export const readClocks = (): ClockReading => ({ monotonic: performance.now(), wall: Date.now() });

/** An answer counts from the sending of its request, whoever joined that one later. */
export type Answered<R = EndpointOutcome> = Readonly<{ result: ApiResult<R>; sent: ClockReading }>;

/** Larger than the clocks' ordinary drift apart over one lease. */
const wallClockStepMs = 1_000;

/** The longer of both elapsed times. After a wall clock was set back, the age is unknown. */
export const elapsedSince = (since: ClockReading, now: ClockReading): number => {
  const monotonic = now.monotonic - since.monotonic;
  const wall = now.wall - since.wall;
  return wall < monotonic - wallClockStepMs ? Number.POSITIVE_INFINITY : Math.max(monotonic, wall);
};

export const oldestReading = (readings: ReadonlyArray<ClockReading>): ClockReading | null => {
  const now = readClocks();
  return readings.reduce<ClockReading | null>(
    (oldest, reading) =>
      oldest === null || elapsedSince(reading, now) > elapsedSince(oldest, now) ? reading : oldest,
    null,
  );
};

/**
 * RENEWED: a fresh answer is on screen. FAILED: the earlier answer stands with its own deadline.
 * WITHDRAWN: access was refused or belongs to someone else. SUPERSEDED: a newer request for the
 * same facts replaced this one, or their view left the page, so it says nothing about the server.
 */
export type RefreshResult =
  | Readonly<{ kind: "RENEWED" }>
  | Readonly<{ kind: "WITHDRAWN" }>
  | Readonly<{ kind: "SUPERSEDED" }>
  | Readonly<{ kind: "FAILED"; reply: ApiResult<EndpointOutcome> }>;

/** Of a view that judges its answers itself. Only a server that said nothing about it failed. */
export const refreshOutcome = (failure: ApiResult<EndpointOutcome> | null): RefreshResult =>
  failure === null ? { kind: "RENEWED" } : { kind: "FAILED", reply: failure };

/** `lifetimeMs` ends the facts earlier than others, because what permitted them ends then. */
export type PrivateAnswer = Readonly<{ sent: ClockReading; facts: boolean; lifetimeMs?: number }>;
export const answerExpired = ({ sent, lifetimeMs }: PrivateAnswer, now: ClockReading): boolean =>
  elapsedSince(sent, now) >=
  Math.min(privateDisplayLifetimeMs, lifetimeMs ?? privateDisplayLifetimeMs);

export type PrivateView = Readonly<{
  /** Two views of one answer share its key, so one refresh serves both. */
  key: string | symbol;
  /** The verified requester decides whether the other views may be read at all. */
  leads: boolean;
  answer: () => PrivateAnswer | null;
  /** Null when nothing can renew these facts. */
  refresh: (() => Promise<RefreshResult>) | null;
  /** Removes these facts alone at their deadline, so that they do not end the lease. */
  expire?: () => void;
}>;

const ages = (views: Iterable<PrivateView>, now: ClockReading) =>
  [...views].flatMap((view) => {
    const answer = view.answer();
    return answer === null ? [] : [{ view, age: elapsedSince(answer.sent, now) }];
  });

export const leaseExpired = (views: Iterable<PrivateView>, now: ClockReading): boolean =>
  [...views].some((view) => {
    const answer = view.answer();
    return view.expire === undefined && answer?.facts === true && answerExpired(answer, now);
  });

/** A refresh is pointless when facts that nothing can renew end the lease first. */
export const refreshDue = (views: Iterable<PrivateView>, now: ClockReading): boolean => {
  const answered = ages(views, now);
  const oldest = (counts: (view: PrivateView) => boolean) =>
    Math.max(
      Number.NEGATIVE_INFINITY,
      ...answered.flatMap(({ view, age }) => (counts(view) ? [age] : [])),
    );
  const renewable = oldest(({ refresh }) => refresh !== null);
  const ending = oldest(({ refresh, expire }) => refresh === null && expire === undefined);
  return renewable >= displayRefreshMs && renewable > ending;
};
