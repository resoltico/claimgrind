import { useCallback, useLayoutEffect, useMemo, useState } from "react";
import type { EndpointId, RequestByEndpoint } from "@contracts/client";
import { requestEndpoint, type ApiResult, type ServiceResponse } from "../api/service";
import type { Notice, OpenNotice } from "../protocol/notices";
import { sealed, type WithoutPrivateFacts } from "./privateFacts";
import { useCredential, useSessionContext } from "../session/SessionContext";
import { oldestReading, readClocks, type ClockReading } from "./displayLease";
import { useDisplayGeneration, useEndpointCache } from "./EndpointProvider";

let reveal: <T>(answer: PrivateAnswer<T>) => T;

/**
 * The reply to a request that a component made itself. Its private facts come out only through
 * `useKeptAnswer`, which removes them at their deadline.
 */
export class PrivateAnswer<T> {
  readonly [sealed] = true;
  readonly #reply: T;
  readonly sent: ClockReading;
  readonly display: number;

  constructor(reply: T, sent: ClockReading, display: number) {
    this.#reply = reply;
    this.sent = sent;
    this.display = display;
  }

  /** For decisions: the result must not contain a document, screen, row or control. */
  read<V>(select: (reply: T) => WithoutPrivateFacts<V>): V {
    return select(this.#reply);
  }

  /** The same disclosure in another form. Joined with an earlier one, it ends with that. */
  derive<U>(select: (reply: T) => U, earlier: PrivateAnswer<unknown> | null = null) {
    const sent = earlier === null ? this.sent : oldestReading([earlier.sent, this.sent])!;
    const display = Math.min(this.display, earlier?.display ?? this.display);
    return new PrivateAnswer(select(this.#reply), sent, display);
  }

  // Only this module can open an answer, so that nothing shows one without its deadline.
  static {
    reveal = (answer) => answer.#reply;
  }
}
export type EndpointAnswer<K extends EndpointId> = PrivateAnswer<ApiResult<ServiceResponse<K>>>;

const useCache = () => {
  const cache = useEndpointCache();
  if (cache === null) {
    throw new Error("An endpoint provider is required.");
  }
  return cache;
};

export type AskPrivately = <K extends EndpointId>(
  endpoint: K,
  input: RequestByEndpoint[K],
  signal: AbortSignal,
  installationId?: string,
) => Promise<EndpointAnswer<K>>;

const useSeal = () => {
  const cache = useCache();
  return useCallback(
    async <T>(request: () => Promise<T>): Promise<PrivateAnswer<T>> => {
      const sent = readClocks();
      const display = cache.display();
      return new PrivateAnswer(await request(), sent, display);
    },
    [cache],
  );
};
export const useAskPrivately = (): AskPrivately => {
  const seal = useSeal();
  const credential = useCredential();
  return useCallback(
    (endpoint, input, signal, installationId) =>
      seal(() => requestEndpoint(endpoint, credential, input, signal, installationId)),
    [seal, credential],
  );
};
/** For values that no Core screen presents. */
export const useAskForData = () => {
  const seal = useSeal();
  const credential = useCredential();
  return useCallback(
    <K extends EndpointId>(endpoint: K, input: RequestByEndpoint[K], signal: AbortSignal) =>
      seal(() => requestEndpoint(endpoint, credential, input, signal, undefined, "DATA")),
    [seal, credential],
  );
};

/** Keeps one answer on screen until its deadline, a mask or `drop`, whichever comes first. */
export const useKeptAnswer = <T>() => {
  const cache = useCache();
  // Renders again after each mask. The cache then no longer admits the answer.
  useDisplayGeneration();
  const [kept, setKept] = useState<PrivateAnswer<T> | null>(null);
  const shown = kept !== null && cache.admitsAnswer(kept) ? kept : null;
  useLayoutEffect(() => {
    if (shown === null) {
      return;
    }
    return cache.views.register({
      key: Symbol("kept answer"),
      leads: false,
      answer: () => ({ sent: shown.sent, facts: true }),
      refresh: null,
      expire: () => {
        setKept((current) => (current === shown ? null : current));
      },
    });
  }, [cache, shown]);
  // Callers list these among their dependencies, so they stay the same when the answer changes.
  const keep = useCallback((answer: PrivateAnswer<T>) => {
    setKept(answer);
  }, []);
  const drop = useCallback(() => {
    setKept(null);
  }, []);
  return useMemo(
    () => ({
      answer: shown,
      value: shown === null ? null : reveal(shown),
      keep,
      drop,
    }),
    [shown, keep, drop],
  );
};

/**
 * Keeps the reason of a refused command beside the view it is about, for as long as access to that
 * view is renewed. A mask hides it until the view is granted again, and a refusal removes it.
 */
export const useViewNotice = (granted: boolean) => {
  const cache = useCache();
  const { epoch } = useSessionContext().state;
  const display = useDisplayGeneration();
  const [kept, setKept] = useState<{
    epoch: number;
    notice: PrivateAnswer<Notice> | OpenNotice;
  } | null>(null);
  const drop = useCallback(() => {
    setKept(null);
  }, []);
  const keep = useCallback(
    (notice: PrivateAnswer<Notice> | OpenNotice) => {
      setKept({ epoch, notice });
    },
    [epoch],
  );
  useLayoutEffect(() => cache.subscribeRefusal(drop), [cache, drop]);
  const shown =
    granted && kept?.epoch === epoch && cache.admitsDisplay(display) ? kept.notice : null;
  return { value: shown instanceof PrivateAnswer ? reveal(shown) : shown, keep, drop };
};
