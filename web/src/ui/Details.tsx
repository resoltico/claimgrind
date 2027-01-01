import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useId,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  useSyncExternalStore,
  type ReactNode,
  type RefObject,
} from "react";
import { createPortal } from "react-dom";
import { useEndpointCache } from "../hooks/EndpointProvider";
import { usePresentation } from "../presentation/context";
import { routeSnapshot, subscribeRoute } from "../routing/navigation";
import { Dialog, InsideDialog } from "./Dialog";
import { restoreLostFocus } from "./dialog-focus";

type Opened = Readonly<{ list: string; item: string; title: string; path: string }>;
type Outlet = Readonly<{ element: HTMLElement; inside: RefObject<Set<string>> | null }>;
type DetailsDialog = Readonly<{
  opened: Opened | null;
  outlet: Outlet | null;
  /** The one source on the page whose details the dialog shows. */
  source: string | null;
  open: (list: string, item: string, title: string, source?: string) => void;
  /** Shows the details of this source unless another one has the dialog. Returns how to leave it. */
  fill: (source: string) => () => void;
}>;
const DetailsContext = createContext<DetailsDialog | null>(null);

/** Marks the control, or what is around the menu, that opens the details. */
export const detailsOrigin = (list: string, item: string) => ({
  "data-details": `${list} ${item}`,
});
const returnFocus = ({ list, item }: Opened) => {
  restoreLostFocus(() => {
    const origin = document.querySelector<HTMLElement>(
      `[data-details="${CSS.escape(`${list} ${item}`)}"]`,
    );
    return origin?.matches("button") === true
      ? origin
      : origin?.querySelector<HTMLElement>("button[aria-haspopup]");
  });
};

const nothingToHear = () => () => undefined;
/**
 * Stands in the dialog while no source fills it. A mask takes the facts from the page and returns
 * them with the next answers. Once the page has all its answers and still nothing fills the dialog,
 * what it was about is gone.
 */
const Awaited = ({ isFilled, onGone }: { isFilled: () => boolean; onGone: () => void }) => {
  const p = usePresentation();
  const cache = useEndpointCache();
  const answered = () => cache?.isAnswered() ?? true;
  const seen = useSyncExternalStore(cache?.views.subscribe ?? nothingToHear, answered);
  // Sources fill the dialog, and views register, before this runs.
  useEffect(() => {
    if (seen && !isFilled() && (cache?.isAnswered() ?? true)) {
      onGone();
    }
  }, [cache, seen, isFilled, onGone]);
  return <p role="status">{p.text("ui.loading")}</p>;
};

/** Where the source on the page puts its details, with the memory of the dialog around them. */
const DetailsOutlet = ({ onReady }: { onReady: (outlet: Outlet | null) => void }) => {
  const inside = useContext(InsideDialog);
  const attach = useCallback(
    (element: HTMLElement | null) => {
      onReady(element === null ? null : { element, inside });
    },
    [onReady, inside],
  );
  return <div ref={attach} />;
};

/**
 * Owns the dialog with the details of something on the page. A mask takes the facts from the page
 * and with them the row that was opened, but the dialog stays and shows them again once they return.
 */
export const DetailsProvider = ({ children }: { children: ReactNode }) => {
  const p = usePresentation();
  const cache = useEndpointCache();
  const path = useSyncExternalStore(subscribeRoute, routeSnapshot);
  const [chosen, setChosen] = useState<Opened | null>(null);
  const [outlet, setOutlet] = useState<Outlet | null>(null);
  const [source, setSource] = useState<string | null>(null);
  /** The source that has the dialog, and the one whose control opened it, while that is there. */
  const filling = useRef<{ by: string | null; openedFrom: string | null }>({
    by: null,
    openedFrom: null,
  });
  const opened = chosen?.path === path ? chosen : null;
  const open = useCallback((list: string, item: string, title: string, openedFrom?: string) => {
    filling.current.openedFrom = openedFrom ?? null;
    setChosen({ list, item, title, path: routeSnapshot() });
  }, []);
  const close = useCallback(() => {
    setChosen(null);
  }, []);
  const fill = useCallback((candidate: string) => {
    const { by, openedFrom } = filling.current;
    if (by !== null || (openedFrom !== null && openedFrom !== candidate)) {
      return () => undefined;
    }
    filling.current.by = candidate;
    setSource(candidate);
    return () => {
      filling.current = { by: null, openedFrom: null };
      setSource(null);
    };
  }, []);
  const isFilled = useCallback(() => filling.current.by !== null, []);
  useLayoutEffect(() => cache?.subscribeRefusal(close), [cache, close]);
  const value = useMemo(
    () => ({ opened, outlet, source, open, fill }),
    [opened, outlet, source, open, fill],
  );
  return (
    <DetailsContext value={value}>
      {children}
      <Dialog
        title={opened?.title}
        closeLabel={p.text("ui.close")}
        isOpen={opened !== null}
        isDismissable
        onOpenChange={(next) => {
          if (!next && opened !== null) {
            close();
            returnFocus(opened);
          }
        }}
      >
        <DetailsOutlet onReady={setOutlet} />
        {source === null ? <Awaited isFilled={isFilled} onGone={close} /> : null}
      </Dialog>
    </DetailsContext>
  );
};

export const useDetails = () => {
  const details = useContext(DetailsContext);
  if (details === null) {
    throw new Error("A details provider is required.");
  }
  return details;
};

/** The details of the opened item of a list. The caller renders this only while it shows the list. */
export const ListDetails = <T extends { readonly key: string }>({
  list,
  items,
  source,
  children,
}: {
  list: string;
  items: ReadonlyArray<T>;
  /** Given to `open` too where one page may hold several sources of the same details. */
  source?: string;
  children: (item: T) => ReactNode;
}) => {
  const ownId = useId();
  const id = source ?? ownId;
  const { opened, outlet, source: shown, fill } = useDetails();
  const key = opened?.list === list ? opened.item : null;
  const item = key === null ? undefined : items.find((candidate) => candidate.key === key);
  const found = item !== undefined;
  useLayoutEffect(() => (found ? fill(id) : undefined), [found, fill, id]);
  return item === undefined || shown !== id || outlet === null
    ? null
    : createPortal(
        <InsideDialog value={outlet.inside}>{children(item)}</InsideDialog>,
        outlet.element,
      );
};
