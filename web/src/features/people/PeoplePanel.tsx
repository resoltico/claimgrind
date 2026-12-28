import { useDocumentTitle } from "../../hooks/useDocumentTitle";
import { Page } from "../../ui/Page";
import { PhoneAction } from "../../ui/PhoneAction";
import { Icon } from "../../ui/icons";
import { ActionMenu } from "../../ui/ActionMenu";
import { SuppliedMessage } from "../../ui/SuppliedMessage";
import { principalCreationTask } from "../../operation/metadata";
import { renderCatalogKey } from "../../presentation/messages";
import {
  isOperationAffordance,
  initialAffordanceValues,
  type OperationAffordance,
} from "../../operation/affordances";
import {
  apiEndpoints,
  readerNotice,
  type ServiceResponse,
  type OperationReceipt,
} from "../../api/service";
import type { PersonDocument } from "../../protocol/types";
import type { MutationLockChange } from "../../hooks/useWorkspaceMutationLock";

import { clientCompositions, taskDefinitions, type Principal } from "@contracts/client";
import { isActiveRequester } from "../../hooks/useRequesterContext";
import {
  boundActor,
  useActorDisclosure,
  usePeopleTarget,
  type PeopleTarget,
} from "./usePeopleTarget";
import { AccessRequests, type AccessRequestControl } from "./AccessRequests";
import { ActorOperation, ActorActions } from "./ActorOperation";
import { useOperationNavigation } from "../../hooks/useOperationNavigation";
import { useEndpointCache } from "../../hooks/EndpointProvider";
import { useContentRoute } from "../../hooks/SettingsDetourContext";
import { navigate, replaceDisclosureRoute } from "../../routing/navigation";
import { useCredential, useSessionContext } from "../../session/SessionContext";
import {
  useCallback,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type ReactNode,
} from "react";
import { isDisclosureRefused } from "../../api/outcomes";

import { PeopleGrants, type RevocationControl } from "./PeopleGrants";
import { PeopleListing, useDirectorySearch } from "./PeopleListing";
import { localNotice, type OpenNotice } from "../../protocol/notices";
import { NoticeView } from "../../presentation/Message";
import { usePresentation } from "../../presentation/context";
import type { PrivateAnswer } from "../../hooks/usePrivateAnswer";
import { useEndpoint } from "../../hooks/useEndpoint";
import { usePeopleDisclosure } from "./usePeopleDisclosure";
import { useOperation, type OperationModel } from "../../operation/useOperation";
import { OperationPanel, OperationDiscard } from "../operation/OperationPanel";
const contextData = (response: ServiceResponse<typeof apiEndpoints.context>) =>
  response.outcome.kind === "SUCCEEDED" && isActiveRequester(response.outcome.document)
    ? response.outcome.document
    : null;
type Disclosure = ReturnType<typeof usePeopleDisclosure>;
const usePeopleContext = (disclosure: Disclosure) => {
  const query = useEndpoint(apiEndpoints.context, {});
  const { refused, restored } = disclosure;
  useEffect(() => {
    let active = true;
    void Promise.resolve().then(() => {
      if (!active || query.result === null) {
        return;
      }
      if (isDisclosureRefused(query.result)) {
        refused(readerNotice(apiEndpoints.context, query.result));
      } else if (
        query.result.kind === "outcome" &&
        query.result.value.outcome.kind === "SUCCEEDED"
      ) {
        restored(apiEndpoints.context);
      }
    });
    return () => {
      active = false;
    };
  }, [query.result, refused, restored]);
  return { ...query, value: query.value === null ? null : contextData(query.value) };
};
type DirectorySearch = ReturnType<typeof useDirectorySearch>;
const ContextStatus = ({
  loading,
  notice,
  reload,
}: {
  loading: boolean;
  notice: OpenNotice | null;
  reload: () => void;
}) => {
  const p = usePresentation();
  return (
    <>
      {loading ? <p role="status">{p.text("ui.loading")}</p> : null}
      {notice === null ? null : (
        <>
          <p role="alert">
            <NoticeView value={notice} />
          </p>
          <button type="button" onClick={reload}>
            {p.text("ui.tryAgain")}
          </button>
        </>
      )}
    </>
  );
};
const SelectedActorGrants = ({
  actorId,
  available,
  refused,
  onActor,
  open,
  actions,
  onRevoke,
}: {
  onRevoke: ((grant: RevocationControl) => void) | undefined;
  open: boolean;
  actions: ReactNode;
  actorId: string | null;
  available: boolean;
  refused: (notice?: OpenNotice) => void;
  onActor: (actor: PrivateAnswer<PersonDocument>) => void;
}) =>
  actorId === null ? null : (
    <PeopleGrants
      key={actorId}
      actorId={actorId}
      available={available}
      open={open}
      actions={actions}
      onRevoke={onRevoke}
      onBack={() => {
        const target =
          document.getElementById(`actor-grants-${actorId}`) ??
          document.getElementById("people-title");
        navigate("/people", false, target?.id);
      }}
      onDisclosureRefused={refused}
      onActor={onActor}
    />
  );
const PeopleDirectory = ({
  selectedActorId,
  disclosure,
  available,
  unanswered,
  onSelect,
  onActor,
  open,
  actions,
  onRevoke,
  search,
}: {
  search: DirectorySearch;
  onRevoke: ((grant: RevocationControl) => void) | undefined;
  open: boolean;
  actions: ReactNode;
  selectedActorId: string | null;
  disclosure: Disclosure;
  available: boolean;
  unanswered: boolean;
  onSelect: (id: string) => void;
  onActor: (actor: PrivateAnswer<PersonDocument>) => void;
}) => {
  if (!available && !unanswered) {
    return null;
  }
  return (
    <>
      <SelectedActorGrants
        actorId={selectedActorId}
        available={available}
        refused={disclosure.refused}
        onActor={onActor}
        open={open}
        actions={actions}
        onRevoke={onRevoke}
      />
      {available ? (
        <PeopleListing
          titleId="people-title"
          onSelect={onSelect}
          onDisclosureRefused={disclosure.refused}
          onDisclosureRestored={disclosure.restored}
          search={search}
        />
      ) : null}
    </>
  );
};
/**
 * A refusal of another view took the control that the form of a new account was opened with. The
 * requester's own answer offers it again, or the form stays closed for input until the person
 * discards it. A control that came from an access request is not in that answer.
 */
const useReleasedCreation = (
  { isReleased, busy, priorUncertain, entry, bindingSource, grantAccess, discard }: OperationModel,
  editor: PeopleEditor,
  context: ReturnType<typeof contextData> | null,
) => {
  const waiting =
    editor.active && isReleased && !busy && !priorUncertain && !("actorId" in bindingSource);
  const { requested, withdraw } = editor;
  useEffect(() => {
    if (!waiting || context === null) {
      return;
    }
    const action = context.actions.find(
      (candidate): candidate is OperationAffordance =>
        isOperationAffordance(candidate) &&
        candidate.task === entry.kind &&
        candidate.blocked === null,
    );
    if (requested) {
      discard(false, entry.kind, {});
      withdraw();
    } else {
      grantAccess(action);
    }
  }, [waiting, requested, context, entry.kind, grantAccess, discard, withdraw]);
};
const WithdrawnForm = ({ withdrawn }: { withdrawn: boolean }) =>
  withdrawn ? (
    <p role="alert">
      <NoticeView value={localNotice("resourceUnavailable")} />
    </p>
  ) : null;
/** Says why the question whether to start an action on the account shown is gone. */
const LapsedChoice = ({ lapsed }: { lapsed: boolean }) => {
  const p = usePresentation();
  return lapsed ? <p role="alert">{p.text("label.actionNotCurrentlyOffered")}</p> : null;
};
const usePeopleWorkspace = (disclosure: Disclosure, target: PeopleTarget) => {
  const route = useContentRoute();
  const selectedActorId = route.screen === "people" && route.actorId !== "" ? route.actorId : null;
  const setSelectedActorId = (actorId: string | null): void => {
    navigate(actorId === null ? "/people" : `/people/${encodeURIComponent(actorId)}`);
  };
  const context = usePeopleContext(disclosure);
  const offered = useMemo(
    () =>
      taskDefinitions.flatMap((task) =>
        task.kind === "OPERATION" &&
        task.subject === "PEOPLE" &&
        context.value?.actions.some(
          (action) => action.task === task.id && action.blocked === null,
        ) === true
          ? [task.id]
          : [],
      ),
    [context.value],
  );
  const { observe } = target;
  const onActor = useCallback(
    (actor: PrivateAnswer<PersonDocument>) => {
      observe(actor);
    },
    [observe],
  );
  return { selectedActorId, setSelectedActorId, context, offered, onActor };
};
const PendingPeopleRequests = ({
  model,
  context,
  selected,
  available,
  editor,
  refused,
}: {
  model: OperationModel;
  context: ReturnType<typeof contextData>;
  selected: boolean;
  available: boolean;
  editor: PeopleEditor;
  refused: Disclosure["refused"];
}) => (
  <AccessRequests
    available={
      !selected &&
      available &&
      context?.links.some((named) => named.link.endpoint === apiEndpoints.peopleRequests) === true
    }
    busy={model.busy || model.protectsIntent}
    mayAdmit={
      context?.actions.some(
        (action) =>
          isOperationAffordance(action) &&
          action.task === clientCompositions.admission &&
          action.blocked === null,
      ) === true
    }
    onDisclosureRefused={refused}
    onAdmit={(request) => {
      editor.admit(request);
      editor.open();
    }}
  />
);
const PeopleWorkspace = ({
  model,
  disclosure,
  disclosureAvailable,
  unanswered,
  target,
  editor,
  before,
  search,
}: {
  search: DirectorySearch;
  editor: PeopleEditor;
  before: ReactNode;
  model: OperationModel;
  disclosure: Disclosure;
  disclosureAvailable: boolean;
  unanswered: boolean;
  target: PeopleTarget;
}) => {
  const p = usePresentation();
  const { selectedActorId, setSelectedActorId, context, offered, onActor } = usePeopleWorkspace(
    disclosure,
    target,
  );
  useReleasedCreation(model, editor, disclosure.ready ? context.value : null);
  const additions =
    selectedActorId === null
      ? (context.value?.actions.filter(
          (action): action is AccessRequestControl =>
            isOperationAffordance(action) &&
            (action.task === clientCompositions.accountRegistration ||
              action.task === clientCompositions.admission),
        ) ?? [])
      : [];
  const blocked = model.busy || model.protectsIntent;
  const items = additions.map((action) => ({
    id: action.task,
    label: renderCatalogKey(p, action.labelId),
    disabled: blocked || action.blocked !== null,
    description:
      action.blocked === null ? null : (
        <SuppliedMessage
          message={action.blocked.message}
          timeZone={context.value?.basis.observation.timeZone ?? "UTC"}
        />
      ),
    select: () => {
      editor.admit(action);
      editor.open();
    },
  }));
  const addPerson = p.text("label.addPerson");
  return (
    <Page
      id="people-title"
      as="section"
      labelledBy="people-title"
      className="people-panel"
      title={p.text("view.PEOPLE.label")}
      primaryAction={
        items.length === 0 ? null : (
          <PhoneAction
            renderCompact={() => (
              <ActionMenu
                label={addPerson}
                variant="primary"
                disabled={blocked}
                items={items}
                trigger={<Icon name="add" />}
              />
            )}
          >
            <ActionMenu
              label={addPerson}
              variant="primary"
              compact={false}
              disabled={blocked}
              items={items}
            />
          </PhoneAction>
        )
      }
    >
      {before}
      <WithdrawnForm withdrawn={editor.withdrawn && selectedActorId === null} />
      <ContextStatus loading={context.loading} notice={context.message} reload={context.reload} />
      <PendingPeopleRequests
        model={model}
        context={context.value}
        selected={selectedActorId !== null}
        available={disclosureAvailable}
        editor={editor}
        refused={disclosure.refused}
      />
      <div className="people-workspace">
        <div>
          <PeopleDirectory
            selectedActorId={selectedActorId}
            open={!editor.active && model.pendingDiscard === null}
            actions={
              <>
                <WithdrawnForm withdrawn={editor.withdrawn} />
                <LapsedChoice lapsed={target.lapsed} />
                <ActorActions
                  target={target}
                  busy={model.busy}
                  onOpen={editor.open}
                  onDisclosureRefused={disclosure.refused}
                />
              </>
            }
            onRevoke={(action) => {
              target.begin(action);
              editor.open();
            }}
            disclosure={disclosure}
            available={disclosureAvailable}
            unanswered={unanswered}
            search={search}
            onSelect={setSelectedActorId}
            onActor={onActor}
          />
        </div>
        <ActorOperation
          model={model}
          target={target}
          offered={offered}
          available={disclosureAvailable}
          open={editor.active}
          onOpen={editor.resume}
          onClose={editor.close}
        />
      </div>
    </Page>
  );
};
type PeopleActions = {
  invalidate: () => void;
  restore: () => void;
  reset: () => void;
} | null;
type PeopleEditor = {
  active: boolean;
  /** Goes on with an unfinished form: an account's form on the page of that account. */
  resume: () => void;
  /** The account's form closed, because the account no longer offers that action. */
  withdrawn: boolean;
  /** The form of a new account was opened from an access request. */
  requested: boolean;
  withdraw: () => void;
  open: () => void;
  close: () => void;
  admit: (action: AccessRequestControl) => void;
};
type PeopleLayoutProps = {
  search: DirectorySearch;
  editor: PeopleEditor;
  model: OperationModel;
  target: PeopleTarget;
  disclosure: Disclosure;
  disclosureAvailable: boolean;
  unanswered: boolean;
  onClose: () => void;
};
const PeopleUnavailable = ({
  model,
  invalidate,
  available,
  editor,
}: {
  editor: PeopleEditor;
  model: OperationModel;
  invalidate: Disclosure["invalidate"];
  available: boolean;
}) => {
  const p = usePresentation();
  return (
    <>
      <OperationPanel
        model={model}
        current={null}
        offered={[]}
        disclosureAvailable={available}
        open={editor.active}
        onClose={editor.close}
      />
      {model.priorUncertain ? (
        <button type="button" onClick={editor.open}>
          {p.text("ui.continuePeopleRequest")}
        </button>
      ) : null}
      <button
        type="button"
        onClick={() => {
          invalidate(true);
        }}
      >
        {p.text("ui.tryAgain")}
      </button>
    </>
  );
};
const PeopleLayout = ({
  model,
  disclosure,
  onClose,
  disclosureAvailable,
  unanswered,
  target,
  editor,
  search,
}: PeopleLayoutProps) => {
  const p = usePresentation();
  const credential = useCredential();
  const { invalidate } = disclosure;
  const before = (
    <>
      {disclosure.notice === null ? null : (
        <p role="alert">
          <NoticeView value={disclosure.notice} />
        </p>
      )}
      <OperationDiscard model={model} canStart={target.canStartNext} onClose={onClose} />
    </>
  );
  return disclosure.active ? (
    <PeopleWorkspace
      key={`${credential}:${disclosure.revision}`}
      model={model}
      disclosure={disclosure}
      disclosureAvailable={disclosureAvailable}
      unanswered={unanswered}
      target={target}
      editor={editor}
      before={before}
      search={search}
    />
  ) : (
    <Page
      id="people-title"
      as="section"
      labelledBy="people-title"
      className="people-panel"
      title={p.text("view.PEOPLE.label")}
    >
      {before}
      <PeopleUnavailable
        model={model}
        invalidate={invalidate}
        available={disclosureAvailable}
        editor={editor}
      />
    </Page>
  );
};

type PeoplePanelProps = {
  onLockChange: MutationLockChange;
  disclosureAvailable?: boolean;
  /** Access is not known for the moment. The account that is open stays open without its facts. */
  unanswered?: boolean;
};
const usePeopleActions = (
  model: OperationModel,
  actionsRef: React.RefObject<PeopleActions>,
  ready: boolean,
) => {
  useLayoutEffect(() => {
    actionsRef.current = {
      invalidate: model.refuseAccess,
      restore: model.grantAccess,
      reset: model.discard,
    };
  });
  useEffect(() => {
    if (ready) {
      actionsRef.current?.restore();
    }
  }, [ready, actionsRef]);
};
const usePeopleOperation = ({ onLockChange, disclosureAvailable = true }: PeoplePanelProps) => {
  const credential = useCredential();
  const disclosure = usePeopleDisclosure();
  const cache = useEndpointCache();
  const { refused: refuseDisclosure, invalidate, ready } = disclosure;
  const available = disclosureAvailable && disclosure.active;
  const actor = useActorDisclosure(disclosure.revision, available);
  const actions = useRef<PeopleActions>(null);
  const refused = useCallback(
    (notice?: OpenNotice) => {
      actions.current?.invalidate();
      replaceDisclosureRoute("/people");
      cache?.invalidate();
      refuseDisclosure(notice);
    },
    [cache, refuseDisclosure],
  );
  const onRecorded = (_receipt: OperationReceipt) => {
    replaceDisclosureRoute("/people");
    cache?.invalidate();
    invalidate(true);
  };
  const model = useOperation({
    subject: "PEOPLE",
    kind: principalCreationTask().id,
    current: null,
    observedCase: null,
    selectedPerson:
      actor.actorId === null ? null : { actorId: actor.actorId, observed: actor.source !== null },
    credential,
    onLockChange,
    onRecorded,
  });
  usePeopleActions(model, actions, ready);
  return {
    model,
    actor,
    available,
    disclosure: {
      ...disclosure,
      refused,
      invalidate: (force = false) => {
        cache?.invalidate();
        invalidate(force);
      },
    },
  };
};
const PeopleEditorPanel = (props: PeoplePanelProps) => {
  const search = useDirectorySearch();
  const state = usePeopleOperation(props);
  /** The form opened from an access request, with whom it names until a refusal removes that. */
  const [admission, setAdmission] = useState<{ principal: Principal | null } | null>(null);
  const cache = useEndpointCache();
  useLayoutEffect(
    () =>
      cache?.subscribeRefusal(() => {
        setAdmission((current) => (current === null ? null : { principal: null }));
      }),
    [cache],
  );
  /** Where a form closed because its action was no longer offered. Other places say nothing. */
  const [withdrawnFrom, setWithdrawnFrom] = useState<{ actorId: string | null } | null>(null);
  const { actorId } = state.actor;
  const withdrawn = withdrawnFrom !== null && withdrawnFrom.actorId === actorId;
  const withdraw = useCallback(() => {
    setWithdrawnFrom({ actorId });
    setAdmission(null);
  }, [actorId]);
  const target = usePeopleTarget(
    state.model,
    state.actor,
    state.available,
    admission?.principal ?? null,
    withdraw,
  );
  const route = useContentRoute();
  const actorSelection = route.screen === "people" ? route.actorId : "";
  // Keep authoring through requester refresh; current disclosure separately masks the panel.
  const selection = `${actorSelection}:${state.disclosure.revision}`;
  const [editor, setEditor] = useState<{
    selection: string;
    active: boolean;
    /** The account whose page opens this form. */
    resumes: string | null;
  }>({ selection, active: false, resumes: null });
  if (editor.selection !== selection) {
    setEditor({ selection, active: editor.resumes === actorSelection, resumes: null });
  }
  const editorOpen = editor.selection === selection && editor.active;
  const closeEditor = useCallback(() => {
    setEditor((prior) => ({ ...prior, active: false }));
  }, []);
  if (withdrawn && editorOpen) {
    closeEditor();
  }
  const open = () => {
    setWithdrawnFrom(null);
    setEditor({ selection, active: true, resumes: null });
  };
  const navigation = useOperationNavigation(target.model, closeEditor, "/people");
  return (
    <PeopleLayout
      search={search}
      disclosure={state.disclosure}
      model={target.model}
      target={target}
      editor={{
        active: editorOpen,
        withdrawn,
        requested: admission !== null,
        withdraw,
        open,
        resume: () => {
          const account = target.model.priorUncertain ? undefined : boundActor(target.model);
          if (account === undefined || account === actorSelection) {
            open();
          } else {
            setEditor((prior) => ({ ...prior, resumes: account }));
            navigate(`/people/${account}`);
          }
        },
        close: navigation.close,
        admit: (action) => {
          const kind = action.seeds["input:principal.kind"];
          const issuer = action.seeds["input:principal.issuer"];
          const subject = action.seeds["input:principal.subject"];
          const fixed =
            !action.editable.some((input) => input === "input:principal.subject") &&
            (kind === "HUMAN" || kind === "SERVICE") &&
            typeof issuer === "string" &&
            typeof subject === "string";
          setAdmission(fixed ? { principal: { kind, issuer, subject } } : null);
          state.model.discard(
            false,
            action.task,
            initialAffordanceValues(action),
            action.binding,
            action,
          );
        },
      }}
      onClose={navigation.close}
      disclosureAvailable={props.disclosureAvailable ?? true}
      unanswered={props.unanswered ?? false}
    />
  );
};

export const PeoplePanel = (props: PeoplePanelProps) => {
  const p = usePresentation();
  useDocumentTitle(p.text("view.PEOPLE.label"));
  const { state } = useSessionContext();
  return state.kind === "authenticated" ? (
    <PeopleEditorPanel key={`${state.epoch}:${state.token}`} {...props} />
  ) : null;
};
