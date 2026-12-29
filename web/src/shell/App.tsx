import { Button } from "../ui/Button";
import { navigate } from "../routing/navigation";
import { SessionDraftContext } from "../session/SessionDraft";
import { loginPath } from "../routing/loginPath";
import { usePresentation } from "../presentation/context";
import { DocumentTitleScope } from "../hooks/useDocumentTitle";
import { useContext, useState, useSyncExternalStore, type Ref } from "react";
import { useRoute } from "../routing/useRoute";
import { MissingPage } from "./MissingPage";
import { LoginScreen } from "./LoginScreen";
import { Dashboard } from "./Dashboard";
import { useSessionContext, useSessionEndContext } from "../session/SessionContext";
import { SessionProvider } from "../session/SessionProvider";
import { SessionEndNotice } from "./SessionEndNotice";
import { Message, NoticeView } from "../presentation/Message";
const EndedSession = () => {
  const p = usePresentation();
  // Whoever sees this page may be someone else, so it names no text.
  const kept = useContext(SessionDraftContext)?.keptDrafts() ?? [];
  return (
    <main className="login-shell">
      <section className="login-card" aria-labelledby="ended-session-title">
        <h1 id="ended-session-title">{p.text("ui.sessionEnded")}</h1>
        <a className="login-link" href={loginPath(p.language)} target="_blank" rel="noopener">
          {p.text("ui.signIn")}
        </a>
        {kept.length === 0 ? null : <p>{p.text("ui.retainedDraftHidden")}</p>}
      </section>
    </main>
  );
};

const SessionFeedback = () => {
  const { state, refresh, logout } = useSessionContext();
  if (state.kind === "ended") {
    return <EndedSession />;
  }
  if (state.kind === "loading") {
    return (
      <main className="loading" role="status">
        <Message id="ui.loadingSession" />
      </main>
    );
  }
  if (state.kind === "signingOut" && state.message === null) {
    return (
      <main className="loading" role="status">
        <Message id="ui.loadingSession" />
      </main>
    );
  }
  if (state.kind === "failure" || state.kind === "signingOut") {
    return (
      <main className="loading">
        <p role="alert">{state.message === null ? null : <NoticeView value={state.message} />}</p>
        <button
          type="button"
          onClick={() => void (state.kind === "signingOut" ? logout() : refresh())}
        >
          <Message id="ui.tryAgain" />
        </button>
      </main>
    );
  }
  return state.kind === "anonymous" ? <LoginScreen message={state.message} /> : null;
};
const browserOnline = () => navigator.onLine;
const observeConnectivity = (notify: () => void) => {
  window.addEventListener("online", notify);
  window.addEventListener("offline", notify);
  return () => {
    window.removeEventListener("online", notify);
    window.removeEventListener("offline", notify);
  };
};

const SessionEntry = () => {
  const route = useRoute();
  return route.screen === "missing" ? <MissingPage /> : <SessionFeedback />;
};

/** Its place is always there, also over an open dialog, or a change would go unheard. */
const NetworkStatus = ({ online }: { online: boolean }) => (
  <p className="network-status" role="status" data-react-aria-top-layer="true">
    {online ? null : <Message id="ui.browserOffline" />}
  </p>
);
const OfflineSettings = ({ settingsOutlet }: { settingsOutlet: Ref<HTMLDivElement> }) => {
  const route = useRoute();
  return (
    <div className="offline-settings">
      {route.screen !== "settings" && (
        <Button
          variant="secondary"
          onPress={() => {
            navigate("/settings");
          }}
        >
          <Message id="ui.settings" />
        </Button>
      )}
      <div ref={settingsOutlet} />
    </div>
  );
};
const hasWorkspace = ({ kind }: ReturnType<typeof useSessionContext>["state"]) =>
  kind !== "anonymous" && kind !== "signingOut" && kind !== "ended";
const SessionContent = () => {
  const { state } = useSessionContext();
  const { phase, confirm } = useSessionEndContext();
  const [established, setEstablished] = useState(false);
  const [offlineSettings, setOfflineSettings] = useState<HTMLDivElement | null>(null);
  const authenticated = state.kind === "authenticated";
  const online = useSyncExternalStore(observeConnectivity, browserOnline);
  // Past the last known end, the page waits hidden until the server says that the session lives.
  const active = authenticated && online && phase.kind !== "OVER";
  if (authenticated && !established) {
    setEstablished(true);
  }
  return (
    <>
      <NetworkStatus online={online} />
      {!online && authenticated ? <OfflineSettings settingsOutlet={setOfflineSettings} /> : null}
      <div hidden={!active} inert={!active}>
        <DocumentTitleScope active={active}>
          {established && hasWorkspace(state) ? (
            <Dashboard offlineSettings={online ? null : offlineSettings} />
          ) : null}
        </DocumentTitleScope>
      </div>
      {online && !authenticated ? <SessionEntry /> : null}
      <SessionEndNotice phase={phase} stay={confirm} />
    </>
  );
};
export const App = () => (
  <SessionProvider>
    <SessionContent />
  </SessionProvider>
);
