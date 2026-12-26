import { useCallback, useLayoutEffect, useRef } from "react";
import { sameRequest } from "../../operation/operationDelivery";
import type { EffectIdentity } from "../../operation/operationTypes";

const scrollOwner = (body: HTMLDivElement): HTMLElement =>
  body.closest<HTMLElement>(".work-dialog") ?? body;

/**
 * Without its facts a form is shorter, and the browser would move what the person is looking at.
 * The dialog that scrolls as a whole keeps its height while access is checked.
 */
const keepHeight = (body: HTMLDivElement | null, height: number | null) => {
  if (body === null || scrollOwner(body) === body) {
    return;
  }
  const owner = scrollOwner(body);
  body.style.minBlockSize = "";
  const missing = height === null ? 0 : height - owner.scrollHeight;
  if (missing > 0) {
    body.style.minBlockSize = `${body.offsetHeight + missing}px`;
  }
};

type Reading = {
  identity: EffectIdentity;
  entered: boolean;
  position: number;
  node: HTMLDivElement | null;
};
/** Ephemeral presentation state, retained while Settings removes the portal, never a new review. */
export const useReviewEntry = (
  identity: EffectIdentity | null,
  visible: boolean,
  editing: boolean,
  masked: boolean,
) => {
  const current = useRef({ identity, visible, editing, masked });
  const reading = useRef<Reading | null>(null);
  const attached = useRef<Reading | null>(null);
  const body = useRef<HTMLDivElement | null>(null);
  const heading = useRef<HTMLElement | null>(null);
  const resizeObserver = useRef<ResizeObserver | null>(null);
  const authoring = useRef(0);
  /** The height of everything in the dialog while its facts are shown. */
  const fullHeight = useRef(0);
  const frame = useRef<number | null>(null);
  const detachIntent = useRef<(() => void) | null>(null);
  const cancel = useCallback(() => {
    detachIntent.current?.();
    detachIntent.current = null;
    if (frame.current !== null) {
      cancelAnimationFrame(frame.current);
      frame.current = null;
    }
  }, []);
  const enter = useCallback(() => {
    cancel();
    const latest = current.current;
    const node = body.current;
    if (node === null || !latest.visible || latest.identity === null) {
      return;
    }
    if (reading.current === null || !sameRequest(reading.current.identity, latest.identity)) {
      reading.current = { identity: latest.identity, entered: false, position: 0, node: null };
    }
    const record = reading.current;
    if (record.entered && record.node === node) {
      return;
    }
    // Move the owned body during commit. Deferred heading focus must yield to real input.
    scrollOwner(node).scrollTop = record.entered ? record.position : 0;
    const surface = node.closest('[role="dialog"]') ?? node;
    const authoredEntry = () => {
      record.entered = true;
      record.node = node;
      attached.current = record;
      cancel();
    };
    surface.addEventListener("pointerdown", authoredEntry, true);
    surface.addEventListener("keydown", authoredEntry, true);
    detachIntent.current = () => {
      surface.removeEventListener("pointerdown", authoredEntry, true);
      surface.removeEventListener("keydown", authoredEntry, true);
    };
    frame.current = requestAnimationFrame(() => {
      frame.current = null;
      detachIntent.current?.();
      detachIntent.current = null;
      const now = current.current;
      if (
        !now.visible ||
        now.identity === null ||
        !sameRequest(record.identity, now.identity) ||
        body.current !== node ||
        !node.isConnected ||
        node.closest("[hidden],[inert]") !== null
      ) {
        return;
      }
      scrollOwner(node).scrollTop = record.entered ? record.position : 0;
      if (!record.entered && heading.current?.isConnected === true) {
        heading.current.focus({ preventScroll: true });
      }
      record.entered = true;
      record.node = node;
      attached.current = record;
    });
  }, [cancel]);
  const scroll = useCallback(() => {
    const node = body.current;
    // Leaving facts shorten the page, which moves it without the person.
    if (node === null || current.current.masked) {
      return;
    }
    if (node.querySelector("form.operation-form") !== null) {
      authoring.current = scrollOwner(node).scrollTop;
    } else if (attached.current?.node === node) {
      attached.current.position = scrollOwner(node).scrollTop;
    }
  }, []);
  const bodyRef = useCallback(
    (node: HTMLDivElement | null) => {
      cancel();
      resizeObserver.current?.disconnect();
      resizeObserver.current = null;
      if (body.current !== null) {
        scroll();
        (body.current.closest(".work-dialog") ?? body.current).removeEventListener(
          "scroll",
          scroll,
          true,
        );
      }
      if (attached.current !== null) {
        attached.current.node = null;
      }
      body.current = node;
      if (node !== null) {
        const owner = scrollOwner(node);
        owner.addEventListener("scroll", scroll, true);
        if (owner !== node && typeof ResizeObserver !== "undefined") {
          const preserveFocus = () => {
            const active = document.activeElement;
            if (active instanceof HTMLElement && owner.contains(active)) {
              active.scrollIntoView({ block: "nearest", inline: "nearest" });
            }
          };
          resizeObserver.current = new ResizeObserver((changes) => {
            if (!current.current.masked) {
              fullHeight.current = owner.scrollHeight;
            }
            if (changes.some(({ target }) => target === owner)) {
              preserveFocus();
            }
          });
          resizeObserver.current.observe(owner);
          resizeObserver.current.observe(node);
        }
        enter();
      }
    },
    [cancel, enter, scroll],
  );
  const headingRef = useCallback((node: HTMLElement | null) => {
    heading.current = node;
  }, []);
  useLayoutEffect(() => {
    const changed = current.current.masked !== masked;
    current.current = { identity, visible, editing, masked };
    keepHeight(body.current, masked ? fullHeight.current : null);
    if (changed && body.current !== null) {
      // The browser cut the position off when the facts left.
      scrollOwner(body.current).scrollTop = editing
        ? authoring.current
        : (attached.current?.position ?? 0);
    }
    if (masked) {
      return cancel;
    }
    if (editing && body.current !== null && attached.current !== null) {
      cancel();
      scrollOwner(body.current).scrollTop = authoring.current;
      attached.current = null;
    } else {
      enter();
    }
    return cancel;
  }, [identity, visible, editing, masked, enter, cancel]);
  return { bodyRef, headingRef };
};
