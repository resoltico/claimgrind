import { useCallback, useLayoutEffect, useRef, useState } from "react";
import { useSessionContext } from "../session/SessionContext";
import type { SessionState } from "../session/useSession";
import type { RequesterDocument } from "../protocol/types";
import { sameOwnerScope, type OwnerScope } from "../protocol/ownerScope";
import { isActiveRequester, useRequesterDocument } from "./useRequesterContext";

type VerifiedOwner = OwnerScope & { credential: string };

const retainOwner = (
  previous: VerifiedOwner | null,
  session: SessionState,
  requester: RequesterDocument | null,
) => {
  if (session.kind !== "authenticated") {
    return null;
  }
  const retained =
    previous?.sessionEpoch === session.epoch && previous.credential === session.token
      ? previous
      : null;
  if (requester === null) {
    return retained;
  }
  if (!isActiveRequester(requester)) {
    return null;
  }
  const scope = {
    serviceOrigin: location.origin,
    installationId: requester.subject.installationId,
    actorId: requester.subject.actorId,
    sessionEpoch: session.epoch,
  };
  return retained !== null && sameOwnerScope(retained, scope)
    ? retained
    : { ...scope, credential: session.token };
};

type AcceptedOperation = {
  owner: VerifiedOwner;
  operationId: string;
  messageId: string | undefined;
  path: string;
};

const displayedReceipt = (
  receipt: AcceptedOperation | null,
  owner: VerifiedOwner | null,
  path: string,
) => (receipt !== null && receipt.owner === owner && receipt.path === path ? receipt : null);

/**
 * That a change was recorded, and its operation ID, are no private facts, so they stay while access
 * is confirmed again. A verified change of owner ends them.
 */
export const useAcceptedOperation = (current?: RequesterDocument | null, denied = false) => {
  const { state } = useSessionContext();
  const context = useRequesterDocument();
  const requester = current === undefined ? context : current;
  const [previous, setPrevious] = useState<VerifiedOwner | null>(null);
  const owner = denied ? null : retainOwner(previous, state, requester);
  if (owner !== previous) {
    setPrevious(owner);
  }
  const latestOwner = useRef(owner);
  useLayoutEffect(() => {
    latestOwner.current = owner;
    return () => {
      latestOwner.current = null;
    };
  }, [owner]);
  const [accepted, setAccepted] = useState<AcceptedOperation | null>(null);
  const path = location.pathname + location.search;
  const [observedPath, setObservedPath] = useState(path);
  if (observedPath !== path) {
    setObservedPath(path);
    // Settings parks the same workspace. Returning to its path reobserves the receipt.
    if (location.pathname !== "/settings") {
      setAccepted((receipt) => (receipt?.path === path ? receipt : null));
    }
  }
  const visible = displayedReceipt(accepted, owner, path);
  const focused = useRef<string | null>(null);
  // The page behind a mask is still to be built again, which would lose the focus.
  const confirmed = requester !== null;
  const shouldFocus = useCallback(() => {
    if (
      !confirmed ||
      visible === null ||
      latestOwner.current !== visible.owner ||
      focused.current === visible.operationId
    ) {
      return false;
    }
    focused.current = visible.operationId;
    return true;
  }, [visible, confirmed]);
  return {
    owner,
    shouldFocus,
    operationId: visible?.operationId ?? null,
    messageId: visible?.messageId,
    clear: () => {
      setAccepted(null);
    },
    accept: (
      operationId: string,
      messageId?: string,
      target = location.pathname + location.search,
    ) => {
      if (owner !== null && latestOwner.current === owner) {
        setAccepted({ owner, operationId, messageId, path: target });
        return true;
      }
      return false;
    },
  };
};
