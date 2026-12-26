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
import type { ClockReading } from "./displayLease";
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
      cache.places.enter(routeRevisionSnapshot());
    };
    enter();
    return subscribeRoute(enter);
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
      const expired = cache.expiredAnswers();
      if (expired.length > 0) {
        flushSync(() => {
          for (const expire of expired) {
            expire();
          }
        });
      }
      if (cache.admitsDisplay(cache.display())) {
        cache.refreshWhenDue();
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
        void cache.refreshOnReturn();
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
    window.addEventListener("focus", returned);
    window.addEventListener("pageshow", resume);
    window.addEventListener("pagehide", suspend);
    window.addEventListener("offline", reportOffline);
    window.addEventListener("online", observe);
    document.addEventListener("visibilitychange", observe);
    return () => {
      stopWatching();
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

export const useDisplayGeneration = () => {
  const cache = useEndpointCache();
  if (cache === null) {
    throw new Error("An endpoint provider is required.");
  }
  return useSyncExternalStore(cache.subscribeInvalidation, cache.display, cache.display);
};

/** Private facts that no refresh renews leave at their deadline: alone, or with the whole page. */
export const useUnrenewedFacts = (sent: ClockReading | null, expire?: () => void) => {
  const cache = useEndpointCache();
  const expireLatest = useEffectEvent(() => {
    expire?.();
  });
  const alone = expire !== undefined;
  useLayoutEffect(() => {
    if (cache === null || sent === null) {
      return;
    }
    return cache.registerView({
      key: Symbol("unrenewed facts"),
      leads: false,
      answer: () => ({ sent, facts: true }),
      refresh: null,
      ...(alone
        ? {
            expire: () => {
              expireLatest();
            },
          }
        : {}),
    });
  }, [cache, sent, alone]);
};
