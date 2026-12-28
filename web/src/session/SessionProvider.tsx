import { SessionDraft, SessionDraftContext } from "./SessionDraft";
import { EndpointProvider } from "../hooks/EndpointProvider";
import { useEffect, useMemo, type ReactNode } from "react";
import { useSession } from "./useSession";
import { observeChange } from "./sessionLoss";
import { SessionContext, SessionEndContext } from "./SessionContext";
import { restoreLoginReturn } from "../routing/loginReturn";
export const SessionProvider = ({ children }: { children: ReactNode }) => {
  const draft = useMemo(() => new SessionDraft(), []);
  const { end, ...session } = useSession(draft.clear, draft.suspend);
  useEffect(() => observeChange(draft.learn), [draft]);
  const authenticated = session.state.kind === "authenticated";
  useEffect(() => {
    if (authenticated) {
      restoreLoginReturn();
    }
  }, [authenticated]);
  return (
    <SessionContext value={session}>
      <SessionEndContext value={end}>
        <SessionDraftContext value={draft}>
          <EndpointProvider scope={String(session.state.epoch)}>{children}</EndpointProvider>
        </SessionDraftContext>
      </SessionEndContext>
    </SessionContext>
  );
};
