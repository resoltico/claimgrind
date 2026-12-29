import { useContext, useEffect, useState, useSyncExternalStore } from "react";
import { usePresentation } from "../presentation/context";
import type { PrincipalScope } from "../protocol/ownerScope";
import {
  keptText,
  SessionDraftContext,
  type AuthoredDraft,
  type SessionDraft,
} from "../session/SessionDraft";
import { Button } from "../ui/Button";

/** The form that a draft belongs to opens with the page and takes it back, usually before this. */
const formOpensMs = 2_000;

const KeptText = ({
  store,
  drafts,
  owner,
}: {
  store: SessionDraft;
  drafts: ReadonlyArray<AuthoredDraft>;
  owner: PrincipalScope;
}) => {
  const p = usePresentation();
  const [waited, setWaited] = useState(false);
  useEffect(() => {
    const timer = window.setTimeout(() => {
      setWaited(true);
    }, formOpensMs);
    return () => {
      window.clearTimeout(timer);
    };
  }, []);
  const texts = keptText(drafts, owner);
  if (!waited || texts.length === 0) {
    return null;
  }
  return (
    <section aria-labelledby="kept-draft-title">
      <h2 id="kept-draft-title">{p.text("ui.retainedDraft")}</h2>
      {texts.map((text) => (
        <p className="retained-draft-text" key={text}>
          <bdi>{text}</bdi>
        </p>
      ))}
      <Button variant="secondary" onPress={store.discardKept}>
        {p.text("ui.discardRetainedDraft")}
      </Button>
    </section>
  );
};

const nothingKept: ReadonlyArray<AuthoredDraft> = [];
const readNothing = () => nothingKept;
const subscribeNothing = () => () => undefined;

/** Text from before the session ended that no form has taken back, once its writer is verified. */
export const KeptDraft = ({ owner }: { owner: PrincipalScope | null }) => {
  const store = useContext(SessionDraftContext);
  const drafts = useSyncExternalStore(
    store?.subscribe ?? subscribeNothing,
    store?.keptDrafts ?? readNothing,
  );
  return store === null || owner === null || drafts.length === 0 ? null : (
    <KeptText store={store} drafts={drafts} owner={owner} />
  );
};
