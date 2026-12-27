import type { SessionLimit } from "@contracts/client";
import type { MessageKey } from "../presentation/types";
import { usePresentation } from "../presentation/context";
import type { SessionNotice, SessionPhase } from "../session/useSessionEnd";
import { Button } from "../ui/Button";
import "./session-end-notice.css";

const firstCalls = {
  IDLE: "ui.sessionEnd.idle",
  SIGN_IN: "ui.sessionEnd.signIn",
} as const satisfies Record<SessionLimit, MessageKey>;
const lastCalls = {
  IDLE: "ui.sessionEnd.idleSoon",
  SIGN_IN: "ui.sessionEnd.signInSoon",
} as const satisfies Record<SessionLimit, MessageKey>;
const announcement = (
  p: ReturnType<typeof usePresentation>,
  { limit, lastCall, endsAt }: SessionNotice,
) => {
  if (lastCall) {
    return p.text(lastCalls[limit]);
  }
  return p.text(firstCalls[limit], { time: p.clockTime(endsAt) });
};

/**
 * Says before the end that the session will end. It takes no focus, so nobody's typing stops, and it
 * stays reachable over an open dialog. Its place is always there, or a change would go unheard.
 */
export const SessionEndNotice = ({
  phase,
  stay,
}: {
  phase: SessionPhase;
  stay: () => Promise<unknown>;
}) => {
  const p = usePresentation();
  const notice = phase.kind === "NOTICE" ? phase.notice : null;
  return (
    <div className="session-end-notice" data-react-aria-top-layer="true">
      <p role="status">{notice === null ? null : announcement(p, notice)}</p>
      {notice?.limit === "IDLE" ? (
        <Button
          onPress={() => {
            void stay();
          }}
        >
          {p.text("ui.sessionEnd.stay")}
        </Button>
      ) : null}
    </div>
  );
};
