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
import {
  isReadBusy,
  endpointCacheKey,
  refreshResult,
  typedResult,
  type EndpointCache,
} from "./endpointCache";
import { useCredential, useSessionContext } from "../session/SessionContext";
import type { OpenNotice } from "../protocol/notices";
import { readClocks, type ClockReading, type RefreshResult } from "./displayLease";
import {
  useCallback,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  useSyncExternalStore,
  type Dispatch,
  type SetStateAction,
} from "react";

import { isDisclosureRefused } from "../api/outcomes";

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
type PageSinks<P> = {
  endpoint: ReaderEndpoint;
  onDisclosureChanged: DisclosureChanged | undefined;
  repeatsRefusal: EndpointCache["repeatsRefusal"];
  setCursor: Dispatch<SetStateAction<string | null>>;
  setMessage: Dispatch<SetStateAction<OpenNotice | null>>;
  setLoading: Dispatch<SetStateAction<boolean>>;
  setPages: Dispatch<SetStateAction<P[]>>;
  setRefreshFailed: (failed: boolean) => void;
};
/** How many pages are shown and when the oldest was requested. A shown failure has no pages. */
type PageAnswer = { current: Readonly<{ sent: ClockReading; pages: number }> | null };

const acceptPage = <T, P extends Page<T>>(
  page: P,
  sinks: PageSinks<P>,
  cursor: string | null,
  previousPage: { current: P | null },
  continuationKey?: (page: P) => string,
) => {
  const changed =
    cursor !== null &&
    previousPage.current !== null &&
    (previousPage.current.disclosure !== page.disclosure ||
      (continuationKey !== undefined &&
        continuationKey(previousPage.current) !== continuationKey(page)));
  const replace = cursor === null || changed;
  previousPage.current = page;
  sinks.setCursor(page.nextCursor);
  sinks.setPages((previous) => (replace ? [page] : [...previous, page]));
  if (changed) {
    sinks.onDisclosureChanged?.();
  }
  return replace;
};

const fetchPage = async <R extends EndpointOutcome, T, P extends Page<T>>(
  request: (cursor: string | null, signal: AbortSignal) => Promise<ApiResult<R>>,
  select: (response: R, sent: ClockReading) => P | null,
  sinks: PageSinks<P>,
  cursor: string | null,
  signal: AbortSignal,
  previousPage: { current: P | null },
  continuationKey: ((page: P) => string) | undefined,
  current: () => boolean,
  publish: () => void,
  answer: PageAnswer,
): Promise<void> => {
  const sent = readClocks();
  const result = await request(cursor, signal);
  if (signal.aborted || !current()) {
    return;
  }
  publish();
  sinks.setRefreshFailed(false);
  const page = result.kind === "outcome" ? select(result.value, sent) : null;
  if (page === null) {
    if (isDisclosureRefused(result)) {
      sinks.onDisclosureChanged?.(
        readerNotice(sinks.endpoint, result),
        sinks.repeatsRefusal(result),
      );
    }
    previousPage.current = null;
    answer.current = { sent, pages: 0 };
    sinks.setCursor(null);
    sinks.setPages([]);
    sinks.setMessage(readerNotice(sinks.endpoint, result));
  } else {
    sinks.setMessage(null);
    const replaced = acceptPage(page, sinks, cursor, previousPage, continuationKey);
    const earlier = replaced ? null : answer.current;
    answer.current = { sent: earlier?.sent ?? sent, pages: (earlier?.pages ?? 0) + 1 };
  }
  sinks.setLoading(false);
};

/** A refresh decides itself when the server may be asked, so it always sends its request. */
type PageRequest<R> = (
  cursor: string | null,
  signal: AbortSignal,
  refresh?: boolean,
) => Promise<ApiResult<R>>;

/** Reads as many pages as are shown, then replaces them together. */
const refreshPages = async <R extends EndpointOutcome, T, P extends Page<T>>(
  request: PageRequest<R>,
  select: (response: R, sent: ClockReading) => P | null,
  shown: number,
  signal: AbortSignal,
  continuationKey: ((page: P) => string) | undefined,
): Promise<RefreshResult | Readonly<{ kind: "PAGES"; pages: P[] }>> => {
  const pages: P[] = [];
  let cursor: string | null = null;
  do {
    const sent = readClocks();
    // oxlint-disable-next-line no-await-in-loop -- Each page's cursor comes from the page before it.
    const result = await request(cursor, signal, true);
    const judged = refreshResult(result);
    if (judged.kind !== "RENEWED") {
      return judged;
    }
    const page = result.kind === "outcome" ? select(result.value, sent) : null;
    if (page === null) {
      return { kind: "WITHDRAWN" };
    }
    const [first] = pages;
    if (
      first !== undefined &&
      (first.disclosure !== page.disclosure ||
        (continuationKey !== undefined && continuationKey(first) !== continuationKey(page)))
    ) {
      // The list changed between two pages. The first page stands alone; the rest can be loaded.
      break;
    }
    pages.push(page);
    cursor = page.nextCursor;
  } while (cursor !== null && pages.length < shown);
  return { kind: "PAGES", pages };
};

const replacePages = <T, P extends Page<T>>(pages: P[], sinks: PageSinks<P>): P | null => {
  const last = pages.at(-1) ?? null;
  sinks.setCursor(last?.nextCursor ?? null);
  sinks.setPages(pages);
  sinks.setMessage(null);
  sinks.setRefreshFailed(false);
  return last;
};

const usePageLoader = <R extends EndpointOutcome, T, P extends Page<T>>(
  request: PageRequest<R>,
  select: (response: R, sent: ClockReading) => P | null,
  sinks: PageSinks<P>,
  continuationKey: ((page: P) => string) | undefined,
  current: () => boolean,
  publish: () => void,
) => {
  const previousPage = useRef<P | null>(null);
  const controller = useRef<AbortController | null>(null);
  const pending = useRef<{ cursor: string | null; task: Promise<void> } | null>(null);
  const answer: PageAnswer = useRef(null);
  const load = useCallback(
    (next: string | null): Promise<void> => {
      if (next === null) {
        previousPage.current = null;
        answer.current = null;
        sinks.setCursor(null);
        sinks.setPages([]);
      }
      sinks.setRefreshFailed(false);
      sinks.setLoading(true);
      sinks.setMessage(null);
      if (pending.current?.cursor === next) {
        return pending.current.task;
      }
      controller.current?.abort();
      const attempt = new AbortController();
      controller.current = attempt;
      const task = fetchPage(
        request,
        select,
        sinks,
        next,
        attempt.signal,
        previousPage,
        continuationKey,
        current,
        publish,
        answer,
      ).finally(() => {
        if (controller.current === attempt) {
          pending.current = null;
        }
      });
      pending.current = { cursor: next, task };
      return task;
    },
    [request, select, sinks, continuationKey, current, publish],
  );
  const refresh = useCallback(async (): Promise<RefreshResult> => {
    // A page the person is loading comes first.
    await pending.current?.task;
    const shown = answer.current?.pages ?? 0;
    const attempt = new AbortController();
    controller.current = attempt;
    const sent = readClocks();
    const refreshed = await refreshPages(request, select, shown, attempt.signal, continuationKey);
    if (attempt.signal.aborted || !current()) {
      return { kind: "SUPERSEDED" };
    }
    if (refreshed.kind === "PAGES") {
      publish();
      previousPage.current = replacePages(refreshed.pages, sinks);
      answer.current = { sent, pages: refreshed.pages.length };
      return { kind: "RENEWED" };
    }
    if (shown > 0) {
      return refreshed;
    }
    // No facts wait for this answer. Only a busy server concerns the other views.
    answer.current = { sent, pages: 0 };
    return refreshed.kind === "FAILED" && isReadBusy(refreshed.reply)
      ? refreshed
      : { kind: "RENEWED" };
  }, [request, select, sinks, continuationKey, current, publish]);
  const abort = useCallback(() => {
    controller.current?.abort();
    pending.current = null;
  }, []);
  const view = useMemo(
    () => ({
      key: Symbol("pages"),
      leads: false,
      answer: () =>
        answer.current === null
          ? null
          : { sent: answer.current.sent, facts: answer.current.pages > 0 },
      refresh,
    }),
    [answer, refresh],
  );
  return { load, abort, view };
};

const usePages = <R extends EndpointOutcome, T, P extends Page<T> = Page<T>>(
  endpoint: ReaderEndpoint,
  owner: string,
  request: PageRequest<R>,
  select: (response: R, sent: ClockReading) => P | null,
  repeatsRefusal: EndpointCache["repeatsRefusal"],
  onDisclosureChanged?: DisclosureChanged,
  continuationKey?: (page: P) => string,
) => {
  const activeOwner = useRef(owner);
  useLayoutEffect(() => {
    activeOwner.current = owner;
  }, [owner]);
  const [publishedOwner, setPublishedOwner] = useState(owner);
  const current = useCallback(() => activeOwner.current === owner, [owner]);
  const [cursor, setCursor] = useState<string | null>(null);
  const [message, setMessage] = useState<OpenNotice | null>(null);
  const [loading, setLoading] = useState(true);
  const [refreshFailed, setRefreshFailed] = useState(false);
  const [pages, setPages] = useState<P[]>([]);
  const items = useMemo(() => pages.flatMap((page) => page.items), [pages]);
  const views = useMemo<PresentedPage[]>(
    () => pages.map((page) => ({ view: page.screen, basis: page.basis })),
    [pages],
  );
  const sinks = useMemo(
    () => ({
      endpoint,
      setCursor,
      setMessage,
      setLoading,
      setPages,
      setRefreshFailed,
      onDisclosureChanged,
      repeatsRefusal,
    }),
    [endpoint, setCursor, setMessage, setLoading, setPages, onDisclosureChanged, repeatsRefusal],
  );
  const publish = useCallback(() => {
    if (current()) {
      setPublishedOwner(owner);
    }
  }, [current, owner]);
  const { load, abort, view } = usePageLoader(
    request,
    select,
    sinks,
    continuationKey,
    current,
    publish,
  );

  useEffect(() => {
    let active = true;
    void Promise.resolve().then(() => {
      if (active) {
        void load(null);
      }
    });
    return () => {
      active = false;
      abort();
    };
  }, [abort, load]);

  const visible = publishedOwner === owner;
  return {
    items: visible ? items : [],
    cursor: visible ? cursor : null,
    message: visible ? message : null,
    refreshFailed: visible && refreshFailed,
    loading: !visible || loading,
    page: visible ? (pages.at(-1) ?? null) : null,
    pages: visible ? pages : [],
    views: visible ? views : [],
    load,
    view,
    setRefreshFailed,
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
    const raw = await source.fetch(
      key,
      (owned) => requestEndpoint(source.endpoint, source.credential, source.input, owned),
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
    return result;
  } finally {
    signal.removeEventListener("abort", release);
    release();
  }
};
export const useEndpointPage = <K extends ReaderEndpoint, T, P extends Page<T>>(
  endpoint: K,
  input: (cursor: string | null) => RequestByEndpoint[K],
  select: (response: ServiceResponse<K>, sent: ClockReading) => P | null,
  onDisclosureChanged?: DisclosureChanged,
  onResult?: (result: ApiResult<ServiceResponse<K>>) => void,
  continuationKey?: (page: P) => string,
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
  const identity = endpointCacheKey(`${owner}\u001f${generation}`, endpoint, input(null), "HUMAN");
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
    (cursor: string | null, signal: AbortSignal, refresh = false) =>
      endpointPage(
        {
          subscribe,
          fetch: fetchEndpoint,
          credential,
          owner,
          endpoint,
          input: input(cursor),
          onResult: observed,
          generation,
        },
        signal,
        refresh,
      ),
    [subscribe, fetchEndpoint, credential, owner, endpoint, input, observed, generation],
  );
  const { view, setRefreshFailed, ...pages } = usePages<ServiceResponse<K>, T, P>(
    endpoint,
    identity,
    request,
    select,
    cache.repeatsRefusal,
    onDisclosureChanged,
    continuationKey,
  );
  useLayoutEffect(() => cache.registerView(view), [cache, view]);
  return {
    ...pages,
    refresh: () => {
      const shown = view.answer()?.sent;
      void cache.revalidate().then((result) => {
        // Another view may have failed while this list was renewed.
        setRefreshFailed(result.kind === "FAILED" && view.answer()?.sent === shown);
      });
    },
  };
};
