import type { ApiResult, EndpointOutcome } from "../api/service";
import { readClocks, type ClockReading } from "./displayLease";

/**
 * The cursors of the pages the person came through. The last one belongs to the page on screen; the
 * first page has none. The server seals a cursor, so it may stay while the page itself is masked.
 */
export type Place = readonly [null, ...string[]];
export const firstPlace: Place = [null];
export const placeCursor = (place: Place): string | null => place.at(-1) ?? null;
export const placeAfter = (place: Place, cursor: string): Place => [...place, cursor];
export const placeBefore = ([first, ...further]: Place): Place => [first, ...further.slice(0, -1)];

/** Where the person stands in a list. It outlives the page, so that a mask does not lose it. */
export type Standing = Readonly<{ place: Place; restarted: boolean; restarts: number }>;
/**
 * A mask may take the whole view away, for example while access is checked. The list's place waits
 * here for the view that returns. Each belongs to one list with one filter and one requester, and to
 * one visit of a route: whoever leaves the route starts at the first page again.
 */
export class HeldPlaces {
  private readonly held = new Map<string, Standing>();
  private visit: number | null = null;
  /** A new visit begins. The keys hold search text, so nothing of the one before stays. */
  enter = (visit: number): void => {
    if (visit !== this.visit) {
      this.visit = visit;
      this.held.clear();
    }
  };
  /** A view that leaves together with its route comes too late. */
  hold = (scope: string, standing: Standing, visit: number): void => {
    if (visit === this.visit) {
      this.held.set(scope, standing);
    }
  };
  take = (scope: string): Standing | null => {
    const standing = this.held.get(scope) ?? null;
    this.held.delete(scope);
    return standing;
  };
}

const refusedPlaces = new Set(["diagnostic.INVALID_CURSOR", "diagnostic.TRAVERSAL_CHANGED"]);
const refusesPlace = (result: ApiResult<EndpointOutcome>): boolean => {
  if (result.kind !== "outcome" || !("representation" in result.value)) {
    return false;
  }
  const { outcome } = result.value;
  return (
    result.value.representation === "HUMAN" &&
    outcome.kind === "REJECTED" &&
    "advice" in outcome.rejection &&
    refusedPlaces.has(outcome.rejection.advice.message.messageId)
  );
};

/** A refresh decides itself when the server may be asked, so it always sends its request. */
export type PlaceRequest<R> = (
  cursor: string | null,
  signal: AbortSignal,
  refresh: boolean,
) => Promise<ApiResult<R>>;
export type PlaceRead<R> = Readonly<{
  result: ApiResult<R>;
  sent: ClockReading;
  place: Place;
  /** The server no longer accepted the place asked for, so this is the first page. */
  restarted: boolean;
}>;
export const readPlace = async <R extends EndpointOutcome>(
  request: PlaceRequest<R>,
  place: Place,
  signal: AbortSignal,
  refresh: boolean,
): Promise<PlaceRead<R>> => {
  const cursor = placeCursor(place);
  const sent = readClocks();
  const result = await request(cursor, signal, refresh);
  return cursor !== null && !signal.aborted && refusesPlace(result)
    ? { ...(await readPlace(request, firstPlace, signal, refresh)), restarted: true }
    : { result, sent, place, restarted: false };
};
