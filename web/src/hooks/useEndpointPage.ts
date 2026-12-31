import type {
  WorkDateBasis,
  Screen,
  EndpointId,
  RequestByEndpoint,
  HumanDocument,
} from "@contracts/client";
import {
  type PresentedPage,
  type ServiceResponse,
  requestEndpoint,
  type ApiResult,
  type EndpointOutcome,
  readerNotice,
  type ReaderEndpoint,
} from "../api/service";

import { useEndpointCache } from "./EndpointProvider";
import { isReadBusy } from "./refreshSchedule";
import { endpointCacheKey, refreshResult, typedResult, type EndpointCache } from "./endpointCache";
import { useCredential, useSessionContext } from "../session/SessionContext";
import type { OpenNotice } from "../protocol/notices";
import type { ClockReading, PrivateAnswer, RefreshResult } from "./displayLease";
import type { ReadApproval } from "./readApproval";
import {
  useCallback,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  useSyncExternalStore,
} from "react";
import {
  firstPlace,
  placeAfter,
  placeBefore,
  placeCursor,
  readPlace,
  type Place,
  type PlaceRead,
  type PlaceRequest,
  type Standing,
} from "./listPlace";

import { isDisclosureRefused } from "../api/outcomes";
import { routeRevisionSnapshot, subscribeRoute } from "../routing/navigation";

type Page<T> = {
  readonly items: ReadonlyArray<T>;
  readonly nextCursor: string | null;
  readonly basis: WorkDateBasis;
  readonly screen: Screen;
  readonly disclosure: HumanDocument["disclosure"];
};

/** `repeated` tells that the same read was refused before, so that this takes nothing away. */
type DisclosureChanged = (notice?: OpenNotice, repeated?: boolean) => void;
/** Asks the page's views again after a refusal, but not after the same refusal once more. */
export const useNewRefusal = (ask: (() => void) | undefined): DisclosureChanged =>
  useCallback(
    (_notice, repeated = false) => {
      if (!repeated) {
        ask?.();
      }
    },
    [ask],
  );
/** One page of a list, or why there is none. */
type Shown<P> = Readonly<{
  /** The read it belongs to. Another person, filter or invalidation makes it stale. */
  owner: string;
  place: Place;
  page: P | null;
  message: OpenNotice | null;
  /** The person's place was refused, and they have not moved on from the first page since. */
  restarted: boolean;
  /** How often that happened since the list was opened. */
  restarts: number;
}>;
type PageReader<R, P> = Readonly<{
  endpoint: ReaderEndpoint;
  /** The list, whatever was read of it: who asks, for what and with which filter. */
  scope: string;
  /** The same with the invalidation after which the page on screen is read again. */
  owner: string;
  request: PlaceRequest<R>;
  select: (response: R, sent: ClockReading) => P | null;
  /** The owner of a read of this list that would start now. */
  currentOwner: (scope: string) => string;
  places: EndpointCache["places"];
  repeatsRefusal: EndpointCache["repeatsRefusal"];
  onDisclosureChanged: DisclosureChanged | undefined;
  continuationKey: ((page: P) => string) | undefined;
  approval: ReadApproval | undefined;
}>;
/** Where the person stands in which list, and the read that last showed it. */
type StandingHere = Standing & Readonly<{ scope: string; shownBy: string | null }>;

const renewedPage = <R extends EndpointOutcome, P>(
  { result, sent }: PlaceRead<R>,
  select: PageReader<R, P>["select"],
): P | null =>
  result.kind === "outcome" && refreshResult(result).kind === "RENEWED"
    ? select(result.value, sent)
    : null;
/** What a refresh without a page means for the facts on screen, if there are any. */
const judgeWithoutPage = (judged: RefreshResult, facts: boolean): RefreshResult => {
  if (facts) {
    return judged.kind === "RENEWED" ? { kind: "WITHDRAWN" } : judged;
  }
  // No facts wait for this answer. Only a busy server concerns the other views.
  return judged.kind === "FAILED" && isReadBusy(judged.reply) ? judged : { kind: "RENEWED" };
};

const usePage = <R extends EndpointOutcome, T, P extends Page<T>>({
  endpoint,
  scope,
  owner,
  request,
  select,
  currentOwner,
  places,
  repeatsRefusal,
  onDisclosureChanged,
  continuationKey,
  approval,
}: PageReader<R, P>) => {
  /** Whose reads still count; null once the view is gone. */
  const activeOwner = useRef<string | null>(owner);
  /** When the page on screen was requested. A shown failure has no facts. */
  const answer = useRef<PrivateAnswer | null>(null);
  useLayoutEffect(() => {
    activeOwner.current = owner;
    // It answered a read of the owner before. Nothing shows it any more.
    answer.current = null;
    return () => {
      activeOwner.current = null;
    };
  }, [owner]);
  const current = useCallback(() => activeOwner.current === owner, [owner]);
  const [shown, setShown] = useState<Shown<P> | null>(null);
  const [loading, setLoading] = useState(true);
  const [refreshFailed, setRefreshFailed] = useState(false);
  const standing = useRef<StandingHere | null>(null);
  const visit = useSyncExternalStore(subscribeRoute, routeRevisionSnapshot);
  /** The visit of the route that this view last belonged to. A view that leaves with it keeps it. */
  const visited = useRef(visit);
  useLayoutEffect(() => {
    visited.current = visit;
  }, [visit]);
  const previousPage = useRef<P | null>(null);
  const controller = useRef<AbortController | null>(null);
  const pending = useRef<{ cursor: string | null; task: Promise<void> } | null>(null);

  const show = useCallback(
    (read: PlaceRead<R>, page: P | null) => {
      const before = standing.current;
      const stands = {
        place: read.place,
        restarted: read.restarted || before?.restarted === true,
        restarts: (before?.restarts ?? 0) + Number(read.restarted),
      };
      standing.current = { scope, shownBy: owner, ...stands };
      const lifetimeMs =
        page === null ? null : (approval?.lifetimeMs(page.basis.observedAt, read.sent) ?? null);
      answer.current = {
        sent: read.sent,
        facts: page !== null,
        ...(lifetimeMs === null ? {} : { lifetimeMs }),
      };
      previousPage.current = page;
      setRefreshFailed(false);
      setShown({
        owner,
        page,
        message: page === null ? readerNotice(endpoint, read.result) : null,
        ...stands,
      });
    },
    [approval, endpoint, owner, scope],
  );
  /** Tells the page's owner about a refusal, or that access differs from the page before. */
  const report = useCallback(
    (read: PlaceRead<R>, page: P | null, earlier: P | null) => {
      if (page === null) {
        if (isDisclosureRefused(read.result)) {
          onDisclosureChanged?.(readerNotice(endpoint, read.result), repeatsRefusal(read.result));
        }
      } else if (
        earlier !== null &&
        (earlier.disclosure !== page.disclosure ||
          (continuationKey !== undefined && continuationKey(earlier) !== continuationKey(page)))
      ) {
        onDisclosureChanged?.();
      }
    },
    [endpoint, onDisclosureChanged, repeatsRefusal, continuationKey],
  );
  const load = useCallback(
    (place: Place): Promise<void> => {
      const cursor = placeCursor(place);
      setRefreshFailed(false);
      setLoading(true);
      if (pending.current?.cursor === cursor) {
        return pending.current.task;
      }
      controller.current?.abort();
      const attempt = new AbortController();
      controller.current = attempt;
      const read = async () => {
        const answered = await readPlace(request, place, attempt.signal, false);
        if (attempt.signal.aborted || !current()) {
          return;
        }
        const { result, sent } = answered;
        const page = result.kind === "outcome" ? select(result.value, sent) : null;
        const earlier = previousPage.current;
        show(answered, page);
        setLoading(false);
        report(answered, page, earlier);
      };
      const task = read().finally(() => {
        if (pending.current?.task === task) {
          pending.current = null;
        }
      });
      pending.current = { cursor, task };
      return task;
    },
    [request, select, show, report, current],
  );
  /** The person leaves the page on screen, so what was said about reaching it no longer counts. */
  const move = useCallback(
    (place: Place): Promise<void> => {
      const { restarts = 0 } = standing.current ?? {};
      standing.current = { scope, shownBy: owner, place, restarted: false, restarts };
      return load(place);
    },
    [load, owner, scope],
  );
  const refresh = useCallback(async (): Promise<RefreshResult> => {
    // A page the person is loading comes first. Meanwhile this refresh may have lost its list.
    while (pending.current !== null) {
      // oxlint-disable-next-line no-await-in-loop -- Another page may have been asked for since.
      await pending.current.task;
      if (!current()) {
        return { kind: "SUPERSEDED" };
      }
    }
    const facts = answer.current?.facts === true;
    const attempt = new AbortController();
    controller.current = attempt;
    const place = standing.current?.place ?? firstPlace;
    const read = await readPlace(request, place, attempt.signal, true);
    if (attempt.signal.aborted || !current()) {
      return { kind: "SUPERSEDED" };
    }
    const page = renewedPage(read, select);
    if (page !== null) {
      show(read, page);
      return { kind: "RENEWED" };
    }
    if (!facts) {
      answer.current = { sent: read.sent, facts: false };
    }
    return judgeWithoutPage(refreshResult(read.result), facts);
  }, [request, select, show, current]);
  useEffect(() => {
    let active = true;
    void Promise.resolve().then(() => {
      if (active) {
        const held = standing.current?.scope === scope ? standing.current : places.take(scope);
        const stood = held === null ? null : { scope, shownBy: null, ...held };
        standing.current = stood;
        previousPage.current = null;
        answer.current = null;
        void load(stood?.place ?? firstPlace);
      }
    });
    return () => {
      active = false;
      controller.current?.abort();
      pending.current = null;
    };
  }, [load, places, scope]);
  useEffect(
    () => () => {
      const { current: stood } = standing;
      if (stood !== null && stood.shownBy !== currentOwner(stood.scope)) {
        places.hold(stood.scope, stood, visited.current);
      }
    },
    [currentOwner, places],
  );
  const view = useMemo(
    () => ({
      key: Symbol("page"),
      leads: false,
      answer: () => answer.current,
      refresh,
    }),
    [refresh],
  );
  const visible = shown?.owner === owner ? shown : null;
  return {
    shown: visible,
    loading: visible === null || loading,
    refreshFailed: visible !== null && refreshFailed,
    load,
    move,
    view,
    setRefreshFailed,
  };
};

/** What a list's footer needs to know and to do. */
export type PageMoves = Readonly<{
  /** Counted from the first page the way the person came, not a place in the whole list. */
  number: number;
  loading: boolean;
  listChanged: boolean;
  restarted: boolean;
  previous: (() => void) | null;
  next: (() => void) | null;
  first: () => void;
}>;
const pageMoves = (
  { place, page }: Readonly<{ place: Place; page: Page<unknown> | null }>,
  loading: boolean,
  move: (place: Place) => Promise<void>,
): Pick<PageMoves, "number" | "loading" | "previous" | "next" | "first"> => {
  const cursor = page?.nextCursor ?? null;
  const to = (target: Place) => () => {
    void move(target);
  };
  return {
    number: place.length,
    loading,
    previous: place.length === 1 ? null : to(placeBefore(place)),
    next: cursor === null ? null : to(placeAfter(place, cursor)),
    first: to(firstPlace),
  };
};
const listChangedId = "notice.listChanged";
const tellsListChanged = ({ content }: Screen["regions"][number]) =>
  content.kind === "NOTICE" && content.notices.some(({ messageId }) => messageId === listChangedId);
/** The page without the server's notice that the list changed, which the list's footer shows. */
const presentScreen = ({ screen, basis }: Page<unknown>): PresentedPage => ({
  view: { ...screen, regions: screen.regions.filter((region) => !tellsListChanged(region)) },
  basis,
});
const nothingShown = { page: null, message: null, restarted: false, restarts: 0 } as const;
const presentShown = <P extends Page<unknown>>(shown: Shown<P> | null) => {
  const { page, message, restarted, restarts } = shown ?? nothingShown;
  const place = shown?.place ?? firstPlace;
  const items: P["items"] = page?.items ?? [];
  return {
    place,
    /** Reads this page alone, for a view that needs a row of it after the person has moved on. */
    cursor: placeCursor(place),
    page,
    items,
    view: page === null ? null : presentScreen(page),
    listChanged: page?.screen.regions.some(tellsListChanged) === true,
    /** Nothing is in the whole list, not only on this page. */
    empty: page !== null && items.length === 0 && place.length === 1 && page.nextCursor === null,
    message,
    restarted,
    restarts,
  };
};

type PageSource<K extends EndpointId> = {
  subscribe: EndpointCache["subscribe"];
  fetch: EndpointCache["fetch"];
  credential: string;
  owner: string;
  generation: number;
  endpoint: K;
  input: RequestByEndpoint[K];
  approval: ReadApproval | undefined;
  onResult: ((result: ApiResult<ServiceResponse<K>>) => void) | undefined;
};
const endpointPage = async <K extends EndpointId>(
  source: PageSource<K>,
  signal: AbortSignal,
  refresh: boolean,
) => {
  const key = endpointCacheKey(
    `${source.owner}\u001f${source.generation}`,
    source.endpoint,
    source.input,
    "HUMAN",
  );
  const release = source.subscribe(key, () => undefined);
  signal.addEventListener("abort", release, { once: true });
  try {
    const { result: raw, sent } = await source.fetch(
      key,
      (owned) =>
        requestEndpoint(
          source.endpoint,
          source.credential,
          source.input,
          owned,
          undefined,
          "HUMAN",
          source.approval?.present(),
        ),
      refresh,
      endpointCacheKey(source.owner, source.endpoint, source.input, "HUMAN"),
    );
    const result = typedResult(source.endpoint, raw);
    if (result === null) {
      throw new Error("A completed endpoint request requires a result.");
    }
    if (!signal.aborted) {
      source.onResult?.(result);
    }
    return { result, sent };
  } finally {
    signal.removeEventListener("abort", release);
    release();
  }
};
const readOwner = (generation: number, scope: string) => `${generation}\u001f${scope}`;
export const useEndpointPage = <K extends ReaderEndpoint, T, P extends Page<T>>(
  endpoint: K,
  input: (cursor: string | null) => RequestByEndpoint[K],
  select: (response: ServiceResponse<K>, sent: ClockReading) => P | null,
  onDisclosureChanged?: DisclosureChanged,
  onResult?: (result: ApiResult<ServiceResponse<K>>) => void,
  continuationKey?: (page: P) => string,
  /** Tells one unfolding of a list from the next, which starts at the first page. */
  opening = 0,
  /** Of the person for this read, where one is needed. */
  approval?: ReadApproval,
) => {
  const cache = useEndpointCache();
  const credential = useCredential();
  const { state: session } = useSessionContext();
  const owner = `${location.origin}\u001f${session.epoch}:${credential}`;
  if (cache === null) {
    throw new Error("An endpoint provider is required.");
  }
  const generation = useSyncExternalStore(
    cache.subscribeInvalidation,
    cache.invalidation,
    cache.invalidation,
  );
  const { subscribe, fetch: fetchEndpoint } = cache;
  const scope = `${endpointCacheKey(owner, endpoint, input(null), "HUMAN")}\u001f${opening}`;
  const identity = readOwner(generation, scope);
  const currentOwner = useCallback(
    (list: string) => readOwner(cache.invalidation(), list),
    [cache],
  );
  const activeIdentity = useRef(identity);
  useLayoutEffect(() => {
    activeIdentity.current = identity;
  }, [identity]);
  const observed = useCallback(
    (result: ApiResult<ServiceResponse<K>>) => {
      if (activeIdentity.current === identity) {
        onResult?.(result);
      }
    },
    [identity, onResult],
  );

  const request = useCallback(
    (cursor: string | null, signal: AbortSignal, refresh: boolean) =>
      endpointPage(
        {
          subscribe,
          fetch: fetchEndpoint,
          credential,
          owner,
          endpoint,
          input: input(cursor),
          approval,
          onResult: observed,
          generation,
        },
        signal,
        refresh,
      ),
    [subscribe, fetchEndpoint, credential, owner, endpoint, input, approval, observed, generation],
  );
  const { shown, loading, refreshFailed, load, move, view, setRefreshFailed } = usePage<
    ServiceResponse<K>,
    T,
    P
  >({
    endpoint,
    scope,
    owner: identity,
    request,
    select,
    currentOwner,
    places: cache.places,
    repeatsRefusal: cache.repeatsRefusal,
    onDisclosureChanged,
    continuationKey,
    approval,
  });
  useLayoutEffect(() => cache.views.register(view), [cache, view]);
  useLayoutEffect(() => {
    cache.views.changed();
    // oxlint-disable-next-line react/exhaustive-effect-dependencies -- Tells of each other answer that the view shows.
  }, [cache, shown]);
  const presented = useMemo(() => presentShown(shown), [shown]);
  return {
    ...presented,
    message: loading ? null : presented.message,
    loading,
    refreshFailed,
    moves: {
      ...pageMoves(presented, loading, move),
      restarted: presented.restarted,
      listChanged: presented.listChanged,
    } satisfies PageMoves,
    /** Asks for the page on screen again, after a failure that the person wants to try again. */
    retry: () => {
      void load(presented.place);
    },
    refresh: () => {
      const sent = view.answer()?.sent;
      void cache.refreshes.revalidate().then((result) => {
        // Another view may have failed while this list was renewed.
        setRefreshFailed(result.kind === "FAILED" && view.answer()?.sent === sent);
      });
    },
  };
};
