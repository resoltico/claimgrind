import { useEffect, useLayoutEffect, useRef } from "react";
import { useEndpointCache } from "../hooks/EndpointProvider";
import { routeRevisionSnapshot } from "../routing/navigation";

type Place = Readonly<{ top: number; route: number; owner: string; focus: Element | null }>;
const modifiers = new Set(["Alt", "AltGraph", "CapsLock", "Control", "Fn", "Meta", "Shift"]);
const pageHeight = () => document.documentElement.scrollHeight;

/** The page itself puts the focus back where it was, or on the title in place of a replaced one. */
const keepsFocus = (before: Element | null) => {
  const now = document.activeElement;
  return (
    now === null ||
    now === document.body ||
    now === before ||
    (now.id !== "" && now.id === before?.id) ||
    now.matches("h1") ||
    now.closest('[role="dialog"]') !== null
  );
};

/**
 * A masked page is short, so the browser moves it to its top. Once every view has its answer, the
 * page returns to where the person had scrolled, unless they moved on meanwhile.
 */
export const useKeptScroll = (owner: string | null) => {
  const cache = useEndpointCache();
  const kept = useRef<Place | null>(null);
  const verified = useRef(owner);
  useLayoutEffect(() => {
    verified.current = owner;
  }, [owner]);
  useEffect(() => {
    if (cache === null) {
      return;
    }
    // The page can be short already when a mask is reported. Its place is then the one seen last.
    let seen = { top: window.scrollY, height: pageHeight() };
    let height = 0;
    const look = () => {
      seen = { top: window.scrollY, height: pageHeight() };
    };
    // A browser that holds on to what is in view moves the page by itself while its parts return.
    const hold = (keeps: boolean) => {
      document.documentElement.toggleAttribute("data-cc-keeps-place", keeps);
    };
    const forget = () => {
      if (kept.current !== null) {
        kept.current = null;
        look();
        hold(false);
      }
    };
    const keep = () => {
      const top = pageHeight() < seen.height ? seen.top : window.scrollY;
      if (kept.current === null && verified.current !== null && top > 0) {
        height = 0;
        kept.current = {
          top,
          route: routeRevisionSnapshot(),
          owner: verified.current,
          focus: document.activeElement,
        };
        hold(true);
      }
    };
    const restore = () => {
      const place = kept.current;
      if (place === null || !cache.isAnswered()) {
        return;
      }
      forget();
      if (
        place.route === routeRevisionSnapshot() &&
        place.owner === verified.current &&
        place.top <= pageHeight() - window.innerHeight &&
        keepsFocus(place.focus)
      ) {
        window.scrollTo({ top: place.top, behavior: "instant" });
      }
    };
    // The answers are reported while React still commits what they show.
    const answered = () => {
      if (kept.current !== null) {
        queueMicrotask(restore);
      }
    };
    // The page moves by itself only when its height changes. Any other move is the person's.
    const scrolled = () => {
      if (kept.current === null) {
        look();
        return;
      }
      const before = height;
      height = pageHeight();
      if (height === before) {
        forget();
      }
    };
    const typed = ({ key }: KeyboardEvent) => {
      if (!modifiers.has(key)) {
        forget();
      }
    };
    const listeners = new window.AbortController();
    const options = { capture: true, passive: true, signal: listeners.signal };
    document.addEventListener("scroll", scrolled, { passive: true, signal: listeners.signal });
    document.addEventListener("wheel", forget, options);
    document.addEventListener("touchmove", forget, options);
    document.addEventListener("keydown", typed, options);
    const subscriptions = [
      cache.subscribeMask(keep),
      cache.subscribeRefusal(forget),
      cache.views.subscribe(answered),
    ];
    return () => {
      forget();
      listeners.abort();
      subscriptions.forEach((end) => {
        end();
      });
    };
  }, [cache]);
};
