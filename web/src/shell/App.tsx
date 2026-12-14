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
import { useSessionContext } from "../session/SessionContext";
import { SessionProvider } from "../session/SessionProvider";
import { Message, NoticeView } from "../presentation/Message";
const EndedSession = () => {
  const p = usePresentation();
  const draft = [...new Set(useContext(SessionDraftContext)?.text() ?? [])];
  return (
    <main className="login-shell">
      <section className="login-card" aria-labelledby="ended-session-title">
        <h1 id="ended-session-title">{p.text("ui.sessionEnded")}</h1>
        <a className="login-link" href={loginPath(p.language)} target="_blank" rel="noopener">
          {p.text("ui.signIn")}
        </a>
        {draft.length === 0 ? null : (
          <section aria-label={p.text("ui.retainedDraft")}>
            <h2>{p.text("ui.retainedDraft")}</h2>
            {draft.map((text) => (
              <p className="retained-draft-text" key={text}>
                <bdi>{text}</bdi>
              </p>
            ))}
          </section>
        )}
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

const OfflineWorkspace = ({
  authenticated,
  settingsOutlet,
}: {
  authenticated: boolean;
  settingsOutlet: Ref<HTMLDivElement>;
}) => {
  const route = useRoute();
  return (
    <>
      <p className="network-status" role="status">
        <Message id="ui.browserOffline" />
      </p>
      {authenticated && (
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
      )}
    </>
  );
};
const SessionContent = () => {
  const { state } = useSessionContext();
  const [established, setEstablished] = useState(false);
  const [offlineSettings, setOfflineSettings] = useState<HTMLDivElement | null>(null);
  const authenticated = state.kind === "authenticated";
  const online = useSyncExternalStore(observeConnectivity, browserOnline);
  const active = authenticated && online;
  if (authenticated && !established) {
    setEstablished(true);
  }
  return (
    <>
      {!online && (
        <OfflineWorkspace authenticated={authenticated} settingsOutlet={setOfflineSettings} />
      )}
      <div hidden={!active} inert={!active}>
        <DocumentTitleScope active={active}>
          {established &&
          state.kind !== "anonymous" &&
          state.kind !== "signingOut" &&
          state.kind !== "ended" ? (
            <Dashboard offlineSettings={online ? null : offlineSettings} />
          ) : null}
        </DocumentTitleScope>
      </div>
      {online && !authenticated ? <SessionEntry /> : null}
    </>
  );
};
export const App = () => (
  <SessionProvider>
    <SessionContent />
  </SessionProvider>
);
