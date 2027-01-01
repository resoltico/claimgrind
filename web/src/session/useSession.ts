import { forgetSessionEnd } from "./sessionEnd";
import { observeSessionDoubt, observeSessionLoss } from "./sessionLoss";
import { useSessionEnd, type SessionCheck } from "./useSessionEnd";
import {
  apiEndpoints,
  type ApiResult,
  readerNotice,
  type SessionSnapshot,
  service,
  type ServiceResponse,
} from "../api/service";
import { consumerContractIdentity } from "@contracts/client";
import {
  elapsedSince,
  privateDisplayLifetimeMs,
  readClocks,
  type ClockReading,
} from "../hooks/displayLease";
import { localNotice, type OpenNotice } from "../protocol/notices";
import { markSignedOut, resetSignIn } from "../routing/signInAttempt";

import { useCallback, useEffect, useEffectEvent, useRef, useState } from "react";

export type SessionState =
  | { kind: "loading"; epoch: number }
  | { kind: "anonymous"; token: string | null; message: OpenNotice | null; epoch: number }
  | { kind: "authenticated"; token: string; epoch: number }
  | { kind: "failure"; message: OpenNotice; epoch: number }
  | { kind: "ended"; epoch: number }
  | { kind: "signingOut"; message: OpenNotice | null; epoch: number };

type SessionResponse = ServiceResponse<typeof apiEndpoints.session>;

type LogoutResponse = ServiceResponse<typeof apiEndpoints.sessionLogout>;

const completedLogout = (result: ApiResult<LogoutResponse>) =>
  result.kind === "outcome" && result.value.outcome.kind === "SUCCEEDED"
    ? result.value.outcome.data
    : null;

const logoutNotice = (data: NonNullable<ReturnType<typeof completedLogout>>): OpenNotice | null =>
  data.kind === "LOCAL_ONLY" && data.reason !== "NO_PROVIDER_SESSION"
    ? { kind: "diagnostic", diagnostic: { code: data.reason, phase: "NOT_STARTED" } }
    : null;

const needsLogoutRefresh = (result: ApiResult<LogoutResponse>): boolean =>
  result.kind === "hostFailure" &&
  (result.failure.code === "SESSION_REJECTED" || result.failure.code === "ANTIFORGERY_REJECTED");

const snapshot = (result: ApiResult<SessionResponse>): SessionSnapshot | null =>
  result.kind === "outcome" && result.value.outcome.kind === "SUCCEEDED"
    ? result.value.outcome.data
    : null;

const stateFor = (
  value: SessionSnapshot | null,
  failed: OpenNotice | null,
  epoch: number,
): SessionState => {
  if (failed !== null || value === null) {
    return { kind: "failure", message: failed ?? localNotice("invalidSession"), epoch };
  }
  if (value.contractIdentity !== consumerContractIdentity) {
    return { kind: "failure", message: localNotice("definitionMismatch"), epoch };
  }
  if (!value.authenticated) {
    return { kind: "anonymous", token: value.antiforgeryToken, message: null, epoch };
  }
  return value.antiforgeryToken === null || value.sessionName === null
    ? {
        kind: "failure",
        message: localNotice("missingCsrf"),
        epoch,
      }
    : { kind: "authenticated", token: value.antiforgeryToken, epoch };
};

const nextEpoch = (epoch: { current: number }): number => {
  epoch.current += 1;
  return epoch.current;
};

const pendingLogoutKey = "claimgrind.logoutPending";

const storedLogoutPending = (): boolean => {
  try {
    return window.sessionStorage.getItem(pendingLogoutKey) === "true";
  } catch {
    return false;
  }
};

const storeLogoutPending = (pending: boolean): void => {
  try {
    if (pending) {
      window.sessionStorage.setItem(pendingLogoutKey, "true");
    } else {
      window.sessionStorage.removeItem(pendingLogoutKey);
    }
  } catch {
    // The active tab still withholds protected views.
  }
};

/**
 * Views ask again with a new credential. If the server refuses that one as well, the cause lies
 * elsewhere, and replacing it at once would let the page ask without end.
 */
const replacementPauseMs = privateDisplayLifetimeMs;

const unconfirmedLogout: OpenNotice = {
  kind: "diagnostic",
  diagnostic: { code: "LOGOUT_UNCONFIRMED", phase: null },
};

export const useSession = (clearDraft?: () => void, suspendDraft?: (epoch: number) => void) => {
  const [state, setState] = useState<SessionState>({ kind: "loading", epoch: 0 });
  const epoch = useRef(0);
  const requestSerial = useRef(0);
  const read = useRef<AbortController | null>(null);
  const signingOut = useRef(false);
  const logoutPending = useRef(storedLogoutPending());
  const logoutToken = useRef<string | null>(null);
  const ended = useRef(false);
  const checking = useRef<Promise<SessionCheck> | null>(null);
  /** The session this page works in. The browser may meanwhile hold another. */
  const named = useRef<string | null>(null);
  /** The credential that was refused in its epoch, until a question to the server covers it. */
  const doubted = useRef<{ epoch: number; credential: string } | null>(null);
  const replaced = useRef<ClockReading | null>(null);

  /** Text belongs to the session it was typed in, so another one first puts it away. */
  const adopt = useCallback(
    (value: SessionSnapshot | null) => {
      const name = value?.sessionName ?? null;
      if (name === null) {
        return;
      }
      if (named.current !== null && named.current !== name && !ended.current) {
        suspendDraft?.(epoch.current);
      }
      named.current = name;
    },
    [suspendDraft],
  );

  const refresh = useCallback(async (): Promise<void> => {
    if (signingOut.current) {
      return;
    }
    const requestId = ++requestSerial.current;
    read.current?.abort();
    const controller = new AbortController();
    read.current = controller;
    const result = await service.session(controller.signal);
    if (requestSerial.current !== requestId) {
      return;
    }
    const value = snapshot(result);
    adopt(value);
    const next = stateFor(
      value,
      value === null ? readerNotice(apiEndpoints.session, result) : null,
      nextEpoch(epoch),
    );
    if (logoutPending.current && next.kind === "authenticated") {
      logoutToken.current = next.token;
      setState({ kind: "signingOut", message: unconfirmedLogout, epoch: next.epoch });
    } else if (logoutPending.current && next.kind === "anonymous") {
      logoutPending.current = false;
      logoutToken.current = null;
      storeLogoutPending(false);
      markSignedOut();
      setState({ ...next, message: unconfirmedLogout });
    } else {
      setState(
        ended.current && next.kind !== "authenticated"
          ? { kind: "ended", epoch: next.epoch }
          : next,
      );
      if (next.kind === "authenticated") {
        ended.current = false;
        resetSignIn();
      }
    }
  }, [adopt]);

  useEffect(() => {
    void refresh();
    return () => {
      requestSerial.current += 1;
      read.current?.abort();
    };
  }, [refresh]);

  const endSession = useCallback(
    (endedEpoch: number) => {
      if (signingOut.current || ended.current) {
        return;
      }
      ended.current = true;
      forgetSessionEnd();
      suspendDraft?.(endedEpoch);
      requestSerial.current += 1;
      read.current?.abort();
      setState({ kind: "ended", epoch: nextEpoch(epoch) });
    },
    [suspendDraft],
  );

  useEffect(() => {
    if (state.kind !== "authenticated") {
      return;
    }
    return observeSessionLoss((credential) => {
      if (credential === state.token) {
        endSession(state.epoch);
      }
    });
  }, [state, endSession]);

  const lapse = () => {
    if (state.kind === "authenticated") {
      endSession(state.epoch);
    }
  };
  /**
   * The session lives, but its credential was refused, so the page goes on with the one that the
   * answer brought. Every answer brings another, so a credential that nobody refused stays.
   */
  const replaceCredential = (refused: string, answer: SessionSnapshot) => {
    const { antiforgeryToken: token, contractIdentity } = answer;
    const now = readClocks();
    if (
      token === null ||
      contractIdentity !== consumerContractIdentity ||
      (replaced.current !== null && elapsedSince(replaced.current, now) < replacementPauseMs)
    ) {
      return;
    }
    replaced.current = now;
    // Refusals of the same credential that came meanwhile are settled with it.
    if (doubted.current?.credential === refused) {
      doubted.current = null;
    }
    setState((current) =>
      current.kind === "authenticated" && current.token === refused
        ? { ...current, token }
        : current,
    );
  };
  /**
   * Asks whether this page's session still lives, and leaves the page as it is if so. A session
   * that another tab replaced has ended here like any other. The page then goes on in the new one.
   */
  const confirm = (): Promise<SessionCheck> => {
    if (checking.current !== null) {
      return checking.current;
    }
    const askedAt = epoch.current;
    const refused = doubted.current;
    doubted.current = null;
    checking.current = service
      .session()
      .then((result): SessionCheck => {
        const value = snapshot(result);
        if (value === null) {
          return "UNKNOWN";
        }
        if (value.authenticated && value.sessionName === named.current) {
          if (refused?.epoch === epoch.current) {
            replaceCredential(refused.credential, value);
          }
          return "OPEN";
        }
        if (epoch.current === askedAt) {
          endSession(askedAt);
          if (value.authenticated) {
            void refresh();
          }
        }
        return "ENDED";
      })
      .finally(() => {
        checking.current = null;
        // The answer may be older than a refusal that came meanwhile, so that one is asked about too.
        if (doubted.current?.epoch === epoch.current) {
          void confirm();
        }
        doubted.current = null;
      });
    return checking.current;
  };
  const doubt = useEffectEvent((credential: string) => {
    if (state.kind === "authenticated" && credential === state.token) {
      doubted.current = { epoch: state.epoch, credential };
      void confirm();
    }
  });
  useEffect(
    () =>
      observeSessionDoubt((credential) => {
        doubt(credential);
      }),
    [],
  );
  const phase = useSessionEnd(state.kind === "authenticated", confirm, lapse);

  useEffect(() => {
    if (state.kind !== "ended") {
      return;
    }
    const check = () => {
      if (document.visibilityState === "visible") {
        void refresh();
      }
    };
    window.addEventListener("focus", check);
    window.addEventListener("online", check);
    document.addEventListener("visibilitychange", check);
    return () => {
      window.removeEventListener("focus", check);
      window.removeEventListener("online", check);
      document.removeEventListener("visibilitychange", check);
    };
  }, [state.kind, refresh]);

  const logout = async (): Promise<void> => {
    const token = state.kind === "authenticated" ? state.token : logoutToken.current;
    if (token === null || signingOut.current) {
      return;
    }
    signingOut.current = true;
    ended.current = false;
    clearDraft?.();
    logoutPending.current = true;
    logoutToken.current = token;
    storeLogoutPending(true);
    const requestId = ++requestSerial.current;
    read.current?.abort();
    setState({ kind: "signingOut", message: null, epoch: nextEpoch(epoch) });
    const result = await service.logout(token).finally(() => {
      signingOut.current = false;
    });
    if (requestSerial.current !== requestId) {
      return;
    }
    const data = completedLogout(result);
    const logoutEpoch = nextEpoch(epoch);
    if (data === null) {
      if (needsLogoutRefresh(result)) {
        await refresh();
        return;
      }
      setState({
        kind: "signingOut",
        message:
          result.kind === "deliveryFailure"
            ? unconfirmedLogout
            : readerNotice(apiEndpoints.sessionLogout, result),
        epoch: logoutEpoch,
      });
      return;
    }
    logoutPending.current = false;
    logoutToken.current = null;
    storeLogoutPending(false);
    const message = logoutNotice(data);
    setState({ kind: "anonymous", token: null, message, epoch: logoutEpoch });
    markSignedOut();
    if (data.kind === "PROVIDER") {
      window.location.replace(data.location);
    }
  };

  const refreshAfterTermination = (expectedEpoch: number): void => {
    if (epoch.current === expectedEpoch) {
      ended.current = true;
      clearDraft?.();
      markSignedOut();
      setState({ kind: "ended", epoch: expectedEpoch });
      void refresh();
    }
  };
  return { state, logout, refresh, refreshAfterTermination, end: { phase, confirm } };
};
