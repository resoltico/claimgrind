import { SessionDraft, SessionDraftContext } from "./SessionDraft";
import { EndpointProvider } from "../hooks/EndpointProvider";
import { useEffect, useMemo, type ReactNode } from "react";
import { useSession } from "./useSession";
import { SessionContext } from "./SessionContext";
import { restoreLoginReturn } from "../routing/loginReturn";
export const SessionProvider = ({ children }: { children: ReactNode }) => {
  const draft = useMemo(() => new SessionDraft(), []);
  const session = useSession(draft.clear, draft.suspend);
  const authenticated = session.state.kind === "authenticated";
  useEffect(() => {
    if (authenticated) {
      restoreLoginReturn();
    }
  }, [authenticated]);
  return (
    <SessionContext value={session}>
      <SessionDraftContext value={draft}>
        <EndpointProvider scope={String(session.state.epoch)}>{children}</EndpointProvider>
      </SessionDraftContext>
    </SessionContext>
  );
};
