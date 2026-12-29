import type { apiEndpoints } from "../../api/service";
import { useCallback, useRef, useState } from "react";
import type { OpenNotice } from "../../protocol/notices";

// A refusal invalidates the whole disclosure snapshot, independently of the authored draft.
// A further refusal clears that snapshot too, and waits for explicit reload instead of looping.
export const usePeopleDisclosure = () => {
  const [snapshot, setSnapshot] = useState<{
    ready: boolean;
    revision: number;
    active: boolean;
    notice: OpenNotice | null;
  }>({ revision: 0, active: true, ready: true, notice: null });
  const { revision } = snapshot;
  const control = useRef({ revision: 0, revalidating: false, context: false, listing: false });
  const invalidate = useCallback((force = false, notice: OpenNotice | null = null) => {
    const { current } = control;
    control.current = {
      revision: current.revision + 1,
      revalidating: true,
      context: false,
      listing: false,
    };
    setSnapshot({
      revision: control.current.revision,
      active: force || !current.revalidating,
      ready: false,
      notice,
    });
  }, []);
  const refused = useCallback(
    (notice?: OpenNotice) => {
      if (control.current.revision === revision) {
        invalidate(false, notice);
      }
    },
    [invalidate, revision],
  );
  const restored = useCallback(
    (source: typeof apiEndpoints.context | "listing") => {
      if (control.current.revision === revision) {
        control.current[source] = true;
        if (control.current.context && control.current.listing) {
          control.current.revalidating = false;
          setSnapshot((prior) => ({ ...prior, ready: true, notice: null }));
        }
      }
    },
    [revision],
  );
  return { ...snapshot, invalidate, refused, restored };
};
