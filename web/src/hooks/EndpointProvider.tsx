import {
  createContext,
  useContext,
  useEffect,
  useEffectEvent,
  useLayoutEffect,
  useMemo,
  useRef,
  useSyncExternalStore,
  type ReactNode,
} from "react";
import { flushSync } from "react-dom";
import { EndpointCache } from "./endpointCache";
import type { ClockReading, RefreshResult } from "./displayLease";
import type { OwnerScope } from "../protocol/ownerScope";
import { routeRevisionSnapshot, subscribeRoute } from "../routing/navigation";
/** Animation frames stop in a covered window that still counts as visible. */
const coveredWindowCheckMs = 1_000;
const browserAvailable = () => document.visibilityState === "visible" && window.navigator.onLine;

const Context = createContext<EndpointCache | null>(null);
export const EndpointProvider = ({
  children,
  scope = "test",
}: {
  children: ReactNode;
  scope?: string;
}) => {
  const { cache } = useMemo(() => ({ scope, cache: new EndpointCache(browserAvailable) }), [scope]);
  useEffect(() => {
    const enter = () => {
      const visit = routeRevisionSnapshot();
      cache.places.enter(visit);
      cache.transfers.enter(visit);
    };
    enter();
    const unsubscribe = subscribeRoute(enter);
    return () => {
      unsubscribe();
      cache.transfers.end();
    };
  }, [cache]);
  // The page was left, whichever session it shows when it returns.
  const left = useRef(false);
  useEffect(() => {
    let timer: ReturnType<typeof setTimeout> | undefined;
    let frame: number | undefined;
    const stopWatching = () => {
      clearTimeout(timer);
      if (frame !== undefined) {
        cancelAnimationFrame(frame);
      }
    };
    const update = (active: boolean) => {
      stopWatching();
      flushSync(() => {
        cache.changeDisplay(active);
      });
    };
    function observe() {
      const active = !left.current && browserAvailable();
      update(active);
      if (active) {
        watchLease();
      }
    }
    // Runs before each paint, so also before the first one after the computer slept.
    function checkLease() {
      stopWatching();
      const expired = cache.views.expired();
      if (expired.length > 0) {
        flushSync(() => {
          for (const expire of expired) {
            expire();
          }
        });
      }
      if (cache.admitsDisplay(cache.display())) {
        cache.refreshes.startWhenDue();
        watchLease();
      } else {
        observe();
      }
    }
    function watchLease() {
      timer = setTimeout(checkLease, coveredWindowCheckMs);
      frame = requestAnimationFrame(checkLease);
    }
    /** A window that stayed visible keeps its lease and asks for fresh access. */
    const returned = () => {
      if (!left.current && cache.admitsDisplay(cache.display())) {
        void cache.refreshes.startOnReturn();
      } else {
        observe();
      }
    };
    const suspend = () => {
      left.current = true;
      update(false);
    };
    // Every page load ends with this event too. Only a page that was left starts again.
    const resume = () => {
      if (left.current) {
        left.current = false;
        observe();
      }
    };
    const reportOffline = () => {
      update(false);
    };
    // Reconcile changes between render and listener installation.
    const active = !left.current && browserAvailable();
    if (active !== cache.admitsDisplay(cache.display())) {
      cache.changeDisplay(active);
    }
    if (active) {
      watchLease();
    }
    const pressed = ({ button, pointerId }: PointerEvent) => {
      // Only the main button clicks.
      if (button === 0) {
        cache.press.begin(pointerId);
      }
    };
    const released = ({ pointerId }: PointerEvent) => {
      cache.press.end(pointerId);
    };
    // Listens before the page does, which may stop these events.
    const listening = { capture: true, passive: true };
    window.addEventListener("pointerdown", pressed, listening);
    window.addEventListener("pointerup", released, listening);
    window.addEventListener("pointercancel", released, listening);
    window.addEventListener("blur", cache.press.forget);
    window.addEventListener("focus", returned);
    window.addEventListener("pageshow", resume);
    window.addEventListener("pagehide", suspend);
    window.addEventListener("offline", reportOffline);
    window.addEventListener("online", observe);
    document.addEventListener("visibilitychange", observe);
    return () => {
      stopWatching();
      cache.press.forget();
      window.removeEventListener("pointerdown", pressed, listening);
      window.removeEventListener("pointerup", released, listening);
      window.removeEventListener("pointercancel", released, listening);
      window.removeEventListener("blur", cache.press.forget);
      window.removeEventListener("focus", returned);
      window.removeEventListener("pageshow", resume);
      window.removeEventListener("pagehide", suspend);
      window.removeEventListener("offline", reportOffline);
      window.removeEventListener("online", observe);
      document.removeEventListener("visibilitychange", observe);
    };
  }, [cache]);
  return <Context value={cache}>{children}</Context>;
};
export const useEndpointCache = () => useContext(Context);

export const useOpenings = () => {
  const cache = useEndpointCache();
  if (cache === null) {
    throw new Error("An endpoint provider is required.");
  }
  const { openings, subscribeRefusal } = cache;
  // A release renders its readers at once. Otherwise an editor that renders by itself in between
  // would go on with the control and the facts that it was given before.
  useSyncExternalStore(subscribeRefusal, openings.releases);
  return openings;
};

/** What became of a transfer that this owner started. Without an owner, access is being checked. */
export const useTransfer = (name: string, owner: OwnerScope | null) => {
  const cache = useEndpointCache();
  if (cache === null) {
    throw new Error("An endpoint provider is required.");
  }
  const { transfers } = cache;
  const view = useSyncExternalStore(transfers.subscribe, () => transfers.view(name, owner));
  useLayoutEffect(() => {
    if (owner !== null) {
      transfers.admitOwner(name, owner);
    }
  });
  return { transfers, view };
};

export const useDisplayGeneration = () => {
  const cache = useEndpointCache();
  if (cache === null) {
    throw new Error("An endpoint provider is required.");
  }
  return useSyncExternalStore(cache.subscribeInvalidation, cache.display, cache.display);
};

/**
 * Private facts that a component holds outside the cache. They take part in each refresh if they can
 * be asked for again. Without a fresh answer they leave alone at their deadline.
 */
export const useHeldFacts = (
  sent: ClockReading | null,
  { refresh, expire }: { refresh: (() => Promise<RefreshResult>) | null; expire: () => void },
) => {
  const cache = useEndpointCache();
  const refreshLatest = useEffectEvent(
    (): Promise<RefreshResult> => refresh?.() ?? Promise.resolve({ kind: "SUPERSEDED" }),
  );
  const expireLatest = useEffectEvent(expire);
  const renewable = refresh !== null;
  useLayoutEffect(() => {
    if (cache === null || sent === null) {
      return;
    }
    return cache.views.register({
      key: Symbol("held facts"),
      leads: false,
      answer: () => ({ sent, facts: true }),
      refresh: renewable ? () => refreshLatest() : null,
      expire: () => {
        expireLatest();
      },
    });
  }, [cache, sent, renewable]);
};
