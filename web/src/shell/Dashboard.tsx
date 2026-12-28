import { SessionDraftContext } from "../session/SessionDraft";
import { KeptDraft } from "./KeptDraft";
import { useAcceptedOperation } from "../hooks/useAcceptedOperation";
import { Page } from "../ui/Page";
import { DocumentTitleScope, PhoneTitleTarget, useDocumentTitle } from "../hooks/useDocumentTitle";
import { PhoneActionTarget } from "../ui/PhoneAction";
import { hasStaticMessage } from "../presentation/messages";
import { apiEndpoints, type CaseLinkedReceipt, type ServiceResponse } from "../api/service";
import { hasDocumentSubject, type RequesterDocument } from "../protocol/types";
import { InlineNoteDraftProvider, InlineNoteRecovery } from "../features/case/InlineNoteDraft";
import { LinkNavigationContext } from "../routing/LinkNavigationContext";
import type { Link, TaskId, Region, Screen } from "@contracts/client";

import type { OwnerScope } from "../protocol/ownerScope";
import { isDisclosureRefused } from "../api/outcomes";
import { OperationFeedback, receiptOutcomeMessage } from "../features/operation/ReceiptFeedback";
import { useWorkspaceMutationLock } from "../hooks/useWorkspaceMutationLock";
import { DetailsProvider } from "../ui/Details";
import { useKeptScroll } from "./useKeptScroll";
import { ScreenView } from "../ui/ScreenView";
import { SettingsWorkspace } from "../features/settings/SettingsWorkspace";

import {
  isActiveRequester,
  useRequesterContext,
  type ActiveRequester,
  RequesterContext,
} from "../hooks/useRequesterContext";
import type { SessionState } from "../session/useSession";
import { AccessState } from "./AccessState";
import { useCaseNavigation } from "../routing/useCaseNavigation";
import { FindCase } from "../features/work/FindCase";
import { useWorkspaceFind } from "./useWorkspaceFind";
import { WorkspaceViewsProvider } from "../features/work/WorkspaceViews";
import { RecoveryProvider } from "../recovery/RecoveryContext";
import {} from "./workspace.css";
import { useSessionContext } from "../session/SessionContext";
import { useBusinessDate } from "../hooks/useBusinessDate";
import { RecoveryBanner } from "../features/recovery/RecoveryBanner";
import { isWorkspaceLinkId, Shell } from "./Shell";
import { CaseCreationRefusal, RoutedContent } from "./RoutedContent";
import {
  useContext,
  useCallback,
  useEffect,
  useLayoutEffect,
  useRef,
  useState,
  type ReactNode,
} from "react";

import type { OpenNotice } from "../protocol/notices";
import { useEndpoint } from "../hooks/useEndpoint";
import { useEndpointCache } from "../hooks/EndpointProvider";
import { usePresentation } from "../presentation/context";
import { NoticeView, Message } from "../presentation/Message";
import { useFocusActivation, useRoute } from "../routing/useRoute";
import { type Route, casePath } from "../routing/routes";

import { navigate, takeRouteFocus, setRouteFocusOwner } from "../routing/navigation";
const feedbackDenied = (
  owner: unknown,
  requester: RequesterDocument | null,
  refused: boolean,
  routeAvailable: boolean,
) => owner === null || refused || (requester !== null && !routeAvailable);

const category = (
  route: Route,
): "cases" | "people" | "recovery" | "peopleHistory" | "disclosureTrail" | "settings" => {
  switch (route.screen) {
    case "people":
    case "recovery":
    case "peopleHistory":
    case "disclosureTrail":
    case "settings":
      return route.screen;
    default:
      return "cases";
  }
};
const availableRoute = (
  route: Route,
  views: ReadonlyArray<Link["endpoint"]>,
  tasks: ReadonlyArray<TaskId>,
) => {
  switch (category(route)) {
    case "settings":
    case "recovery":
      return true;
    case "people":
      return views.includes(apiEndpoints.peopleList);
    case "peopleHistory":
      return tasks.includes(apiEndpoints.peopleHistory);
    case "disclosureTrail":
      return views.includes(apiEndpoints.disclosureTrail);
    case "cases":
      return views.includes(apiEndpoints.caseList);
  }
};
/** Only default entry chooses an area. Explicit deep links retain their URL and refusal state. */
const useInitialAllowedRoute = (
  route: Route,
  views: ReadonlyArray<Link["endpoint"]>,
  known: boolean,
) => {
  useEffect(() => {
    if (route.screen !== "home" || !known) {
      return;
    }
    let initial = "/settings";
    if (views.includes(apiEndpoints.peopleList)) {
      initial = "/people";
    }
    if (views.includes(apiEndpoints.caseList)) {
      initial = "/cases";
    }
    navigate(initial, true);
  }, [route, views, known]);
};
const routeFocusTarget = (root: HTMLElement, id: string | null) => {
  const elementAtId = id === null ? null : document.getElementById(id);
  const requested =
    elementAtId?.closest('[hidden],[inert],[aria-hidden="true"]') === null ? elementAtId : null;
  const heading =
    [...root.querySelectorAll<HTMLElement>("h1")].find(
      (candidate) => candidate.closest('[hidden],[inert],[aria-hidden="true"]') === null,
    ) ?? null;
  const dialog = document.querySelector<HTMLElement>('[role="dialog"]');
  // An open dialog has settled its focus already; only one without any gets it here.
  const active = document.activeElement;
  const settled =
    active instanceof HTMLElement && dialog?.contains(active) === true ? active : dialog;
  return { element: requested ?? settled ?? heading, restored: requested !== null };
};
const moveRouteFocus = (
  element: HTMLElement,
  { scrollY, scroll }: { scrollY: number | null; scroll: boolean },
) => {
  const closed = element.closest<HTMLDetailsElement>("details:not([open])");
  if (closed !== null) {
    closed.open = true;
  }
  if (element.matches("h1,h2,h3")) {
    element.tabIndex = -1;
  }
  element.focus({ preventScroll: scrollY !== null || !scroll });
  if (scrollY !== null) {
    window.scrollTo(0, scrollY);
  }
  const complete = document.activeElement === element;
  return { complete, heading: complete && element.matches("h1") ? element : null };
};
const headingWasReplaced = (heading: HTMLElement | null) =>
  heading !== null && !heading.isConnected && document.activeElement === document.body;
const useRouteHeading = (
  route: Route,
  owner: string | null,
  { loading, admitted }: { loading: boolean; admitted: boolean },
) => {
  const identity = `${owner}:${route.screen === "cases" ? "cases" : JSON.stringify(route)}`;
  const activation = useFocusActivation();
  const content = useRef<HTMLDivElement>(null);
  const focused = useRef<{
    identity: string;
    activation: number;
    id: string | null;
    scrollY: number | null;
    complete: boolean;
    heading: HTMLElement | null;
  } | null>(null);
  useEffect(() => {
    const target = content.current;
    if (target === null) {
      return;
    }
    const intent =
      focused.current?.identity === identity && focused.current.activation === activation.revision
        ? focused.current
        : {
            identity,
            activation: activation.revision,
            ...(takeRouteFocus() ?? { id: null, scrollY: null }),
            complete: false,
            heading: null,
          };
    focused.current = intent;
    const replacedHeading = headingWasReplaced(intent.heading);
    if (intent.complete && intent.heading === null) {
      return;
    }
    const { id, scrollY } = intent;
    const focus = () => {
      // A departing dialog, sheet or guard can still own focus during the route render.
      if (
        loading ||
        document.querySelector(
          ".ui-dialog-overlay[data-exiting], [data-navigation-guard], .shell-more, .find-dialog",
        ) !== null
      ) {
        return false;
      }
      const { element, restored } = routeFocusTarget(target, id);
      const busy = '[aria-busy="true"]';
      // The shell renders all offered links as soon as the requester is admitted.
      const waitingForContent = id !== null && !restored && !(admitted && isWorkspaceLinkId(id));
      if (
        element === null ||
        (restored && element.closest(busy) !== null) ||
        (waitingForContent && target.querySelector(busy) !== null)
      ) {
        return false;
      }
      intent.complete = false;
      // Only a new page starts at its title. After a mask, the reader stays where they were.
      const moved = moveRouteFocus(element, {
        scrollY: restored ? scrollY : null,
        scroll: !replacedHeading,
      });
      intent.complete = moved.complete;
      intent.heading = moved.heading;
      return moved.complete;
    };
    const cancellation = new window.AbortController();
    const observer = new MutationObserver(() => {
      if (focus()) {
        observer.disconnect();
      }
    });
    const interrupt = () => {
      intent.complete = true;
      intent.heading = null;
      observer.disconnect();
      cancellation.abort();
    };
    const options = { capture: true, signal: cancellation.signal };
    document.addEventListener("pointerdown", interrupt, options);
    document.addEventListener("keydown", interrupt, options);
    document.addEventListener(
      "focusin",
      (event) => {
        if (intent.complete && intent.heading !== null && event.target !== intent.heading) {
          interrupt();
        }
      },
      options,
    );
    // Re-admission can replace the heading. The route only keeps its own focus until the user moves it.
    if ((!intent.complete || replacedHeading) && !focus()) {
      observer.observe(document.body, {
        childList: true,
        subtree: true,
        attributes: true,
        attributeFilter: ["aria-busy", "aria-hidden", "hidden", "inert"],
      });
    }
    return () => {
      observer.disconnect();
      cancellation.abort();
    };
  }, [identity, loading, admitted, activation.revision]);
  return content;
};
const WorkspaceStatus = ({
  context,
}: {
  context: ReturnType<typeof useEndpoint<typeof apiEndpoints.context>>;
}) => {
  const p = usePresentation();
  return (
    <>
      {context.loading ? <p role="status">{p.text("ui.loading")}</p> : null}
      {context.message === null ? null : (
        <div role="alert">
          <NoticeView value={context.message} />
          <button type="button" onClick={context.reload}>
            {p.text("ui.tryAgain")}
          </button>
        </div>
      )}
    </>
  );
};
const succeededRequester = (response: ServiceResponse<typeof apiEndpoints.context> | null) =>
  response?.outcome.kind === "SUCCEEDED" &&
  hasDocumentSubject(response.outcome.document, "REQUESTER")
    ? response.outcome.document
    : null;
/** An unreachable refresh retains static Core guidance while removing caller facts and controls. */
const requesterGuidance = (requester: RequesterDocument): Screen => ({
  regions: requester.screen.regions.flatMap<Region>((region) => {
    if (
      region.role === "IDENTITY" &&
      region.titleId !== undefined &&
      hasStaticMessage(region.titleId)
    ) {
      return [
        { role: "IDENTITY", titleId: region.titleId, content: { kind: "ENTRIES", entries: [] } },
      ];
    }
    if (region.role === "NOTICE" && region.content.kind === "NOTICE") {
      const notices = region.content.notices
        .filter((item) => hasStaticMessage(item.messageId))
        .map(({ messageId, tone }) => ({ messageId, tone }));
      return notices.length === 0 ? [] : [{ role: "NOTICE", content: { kind: "NOTICE", notices } }];
    }
    return [];
  }),
});
const workspaceRequester = (
  context: ReturnType<typeof useEndpoint<typeof apiEndpoints.context>>,
) => {
  const observed = succeededRequester(context.value);
  const previous = succeededRequester(context.previous);
  const unreachable =
    context.result?.kind === "deliveryFailure" &&
    context.result.notice.kind === "local" &&
    context.result.notice.reason === "unreachable";
  const requester =
    observed ??
    ((context.loading || unreachable) && previous !== null && !isActiveRequester(previous)
      ? { ...previous, screen: requesterGuidance(previous), actions: [], links: [] }
      : null);
  return requester;
};
type RequesterState = RequesterDocument["subject"]["state"];
const unknownRequester = (state: RequesterState): RequesterDocument => ({
  subject: {
    kind: "REQUESTER",
    state,
    installationId: null,
    actorId: null,
    authorityVersion: null,
  },
  screen: { regions: [] },
  actions: [],
  links: [],
  history: null,
  nextCursor: null,
  basis: { kind: "UNAVAILABLE" },
  disclosure: "CURRENT",
});
/**
 * Someone without access keeps a page of their own while no answer says whether that still holds. It
 * claims nothing about them; what they opened on it stays.
 */
const useWorkspaceRequester = (
  context: ReturnType<typeof useEndpoint<typeof apiEndpoints.context>>,
  refused: boolean,
) => {
  const { epoch } = useSessionContext().state;
  const observed = workspaceRequester(context);
  const [inactive, setInactive] = useState<{ epoch: number; state: RequesterState } | null>(null);
  let next = refused || inactive?.epoch !== epoch ? null : inactive;
  if (observed !== null) {
    next = isActiveRequester(observed) ? null : { epoch, state: observed.subject.state };
  }
  if (JSON.stringify(next) !== JSON.stringify(inactive)) {
    setInactive(next);
  }
  if (observed !== null || next === null) {
    return observed;
  }
  return unknownRequester(next.state);
};
const useWorkspaceAccess = (route: Route) => {
  const context = useEndpoint(apiEndpoints.context, {});
  const refused = context.result !== null && isDisclosureRefused(context.result);
  const requester = useWorkspaceRequester(context, refused);
  const presentation = requester?.screen ?? null;
  const actorContext = requester !== null && isActiveRequester(requester) ? requester : null;
  const views =
    actorContext?.links
      .filter((named) => named.rel === "VIEW")
      .map((named) => named.link.endpoint) ?? [];
  const active = category(route);
  const noViews = !context.loading && actorContext !== null && views.length === 0;
  useInitialAllowedRoute(route, views, actorContext !== null);
  return {
    context,
    requester,
    refused,
    unanswered: requester === null && !refused,
    actorContext,
    presentation,
    views,
    active,
    noViews,
  };
};
const refusalEndpoint: Partial<Record<Route["screen"], Link["endpoint"]>> = {
  disclosureTrail: apiEndpoints.disclosureTrail,
  people: apiEndpoints.peopleList,
  cases: apiEndpoints.caseList,
  caseReport: apiEndpoints.caseSummary,
  reminders: apiEndpoints.reminderList,
};

const RouteRefusal = ({ route }: { route: Route }) => {
  const requester = useRequesterContext();
  const endpoint = refusalEndpoint[route.screen];
  const refusal = requester?.subject.viewRefusals?.find((view) => view.endpoint === endpoint);
  if (route.screen === "newCase") {
    return <CaseCreationRefusal />;
  }
  const advice = refusal?.advice;
  return (
    <div role="alert">
      {advice === undefined ? (
        <Message id="diagnostic.RESOURCE_UNAVAILABLE" />
      ) : (
        <NoticeView value={{ kind: "human", advice }} />
      )}
    </div>
  );
};

const WorkspaceUnavailable = ({ route }: { route: Route }) => {
  const p = usePresentation();
  let title = p.text("label.cases");
  if (route.screen === "recovery") {
    title = p.text("ui.operationLookup");
  }
  if (route.screen === "case") {
    title = p.text("label.caseDetail");
  } else if (route.screen === "peopleHistory") {
    title = p.text("endpoint.people.history.label");
  } else if (route.screen === "disclosureTrail") {
    title = p.text("endpoint.disclosure.trail.label");
  } else if (route.screen === "people") {
    title = p.text("view.PEOPLE.label");
  }
  useDocumentTitle(title);
  return (
    <Page id="workspace-unavailable-title" title={title}>
      <RouteRefusal route={route} />
    </Page>
  );
};
/** Visibility can change without destroying a scoped draft; verified identity changes replace its owner. */
const WorkspaceContents = ({
  advertised,
  retainOperation,
  noViews,
  known,
  fallback,
  children,
}: {
  advertised: boolean;
  retainOperation: boolean;
  noViews: boolean;
  known: boolean;
  fallback: ReactNode;
  children: ReactNode;
}) => {
  const p = usePresentation();
  const [opened, setOpened] = useState(advertised);
  useDocumentTitle(!advertised && !opened && noViews ? p.text("empty.workViews") : null);
  if (advertised && !opened) {
    setOpened(true);
  }
  if (advertised || (retainOperation && opened)) {
    return children;
  }
  if (opened) {
    return fallback;
  }
  if (noViews) {
    return (
      <Page id="workspace-no-views-title" title={p.text("empty.workViews")}>
        {null}
      </Page>
    );
  }
  return known ? fallback : null;
};
type WorkspaceRouteProps = Omit<
  Parameters<typeof RoutedContent>[0],
  "peopleAvailable" | "unanswered"
> & {
  views: ReadonlyArray<Link["endpoint"]>;
  noViews: boolean;
  tasks: ReadonlyArray<TaskId>;
  known: boolean;
  checking: boolean;
  /** No answer says what the person may do now: access is checked, or the server is not reached. */
  unanswered: boolean;
};
const WorkspaceArea = ({
  views,
  noViews,
  tasks,
  known,
  checking,
  unanswered,
  ...routing
}: WorkspaceRouteProps) => {
  const active = category(routing.route);
  const recovery = routing.route.screen === "recovery";
  const advertised =
    routing.route.screen === "missing" ||
    ((!recovery || known) && availableRoute(routing.route, views, tasks));
  return (
    <WorkspaceContents
      key={active}
      advertised={advertised}
      retainOperation={
        ["people", "caseAct", "newCase"].includes(routing.route.screen) ||
        // While access is checked, no answer says that this screen is no longer offered.
        checking
      }
      noViews={routing.route.screen === "home" && noViews}
      known={known}
      fallback={<WorkspaceUnavailable route={routing.route} />}
    >
      <RoutedContent
        {...routing}
        peopleAvailable={views.includes(apiEndpoints.peopleList)}
        unanswered={unanswered}
        caseAvailable={views.includes(apiEndpoints.caseList)}
        caseAuthoringAvailable={views.includes(apiEndpoints.caseList) || checking}
      />
    </WorkspaceContents>
  );
};
const WorkspaceRoute = ({
  offlineSettings,
  ...props
}: WorkspaceRouteProps & { offlineSettings: HTMLElement | null }) => (
  <SettingsWorkspace route={props.route} offlineOutlet={offlineSettings}>
    {(route) => <WorkspaceArea {...props} route={route} />}
  </SettingsWorkspace>
);
type WorkspaceOwner = OwnerScope & {
  credential: string;
  /** Counts the people this window has worked for. Each starts with an empty workspace. */
  workspace: number;
};
const BusinessDateNotice = ({ date, refresh }: { date: string; refresh: () => void }) => {
  const p = usePresentation();
  return (
    <aside className="shell-warning" role="status">
      <p>{p.text("ui.shell.businessDateChanged", { date: p.date(date) })}</p>
      <button type="button" onClick={refresh}>
        {p.text("ui.refreshWork")}
      </button>
    </aside>
  );
};

const worksForAnother = (owner: WorkspaceOwner | null, requester: ActiveRequester | null) =>
  owner !== null &&
  requester !== null &&
  (owner.actorId !== requester.subject.actorId ||
    owner.installationId !== requester.subject.installationId);

const useVerifiedWorkspaceOwner = (requester: ActiveRequester | null) => {
  const { state: session } = useSessionContext();
  const [owner, setOwner] = useState<WorkspaceOwner | null>(null);
  const anotherPerson = worksForAnother(owner, requester);
  if (
    requester !== null &&
    session.kind === "authenticated" &&
    (owner === null ||
      anotherPerson ||
      owner.sessionEpoch !== session.epoch ||
      owner.credential !== session.token)
  ) {
    setOwner({
      serviceOrigin: location.origin,
      actorId: requester.subject.actorId,
      installationId: requester.subject.installationId,
      sessionEpoch: session.epoch,
      credential: session.token,
      workspace: owner === null ? 0 : owner.workspace + Number(anotherPerson),
    });
  }
  return { owner, session, workspace: owner?.workspace ?? 0 };
};
const WorkspacePresence = ({
  inactive,
  retained,
  locked,
  onCheck,
  feedback,
  unanswered,
  children,
}: {
  inactive: RequesterDocument | null;
  retained: boolean;
  locked: boolean;
  onCheck: () => void;
  feedback: { message: OpenNotice | null; loading: boolean };
  unanswered: boolean;
  children: ReactNode;
}) => (
  <>
    {inactive === null ? null : (
      <AccessState
        requester={inactive}
        locked={locked}
        onCheck={onCheck}
        feedback={feedback}
        unanswered={unanswered}
      />
    )}
    {retained ? (
      <div hidden={inactive !== null} inert={inactive !== null}>
        <DocumentTitleScope active={inactive === null}>{children}</DocumentTitleScope>
      </div>
    ) : null}
  </>
);

const matchingLockOwner = (
  owner: WorkspaceOwner | null,
  session: SessionState,
  requester: RequesterDocument | null,
): WorkspaceOwner | null => {
  if (
    owner === null ||
    session.kind !== "authenticated" ||
    owner.sessionEpoch !== session.epoch ||
    owner.credential !== session.token
  ) {
    return null;
  }
  if (requester === null) {
    return owner;
  }
  if (requester.subject.state !== "ACTIVE") {
    return null;
  }
  return requester.subject.actorId === owner.actorId &&
    (requester.subject.installationId === null ||
      requester.subject.installationId === owner.installationId)
    ? owner
    : null;
};

const requesterTasks = (requester: ActiveRequester | null): ReadonlyArray<TaskId> =>
  requester === null
    ? []
    : [
        ...requester.actions.map((action) => action.task),
        ...requester.links.map((named) => named.link.endpoint),
      ];
const inactiveRequester = (requester: RequesterDocument | null) =>
  requester?.subject.state === "ACTIVE" ? null : requester;
export const Dashboard = ({ offlineSettings = null }: { offlineSettings?: HTMLElement | null }) => {
  const route = useRoute();
  const {
    context,
    requester,
    refused: requesterRefused,
    unanswered,
    actorContext,
    presentation,
    views,
    active,
    noViews,
  } = useWorkspaceAccess(route);
  const cache = useEndpointCache();
  const { owner, session, workspace } = useVerifiedWorkspaceOwner(actorContext);
  const retainedDraft = useContext(SessionDraftContext);
  useLayoutEffect(() => {
    if (retainedDraft === null || requester === null || session.kind !== "authenticated") {
      return;
    }
    const { actorId, installationId } = requester.subject;
    if (actorId === null || installationId === null) {
      retainedDraft.clear();
    } else {
      retainedDraft.admit({ serviceOrigin: location.origin, actorId, installationId });
    }
  }, [requester, retainedDraft, session.kind]);
  const ownerIdentity = owner === null ? null : `${owner.installationId}:${owner.actorId}`;
  const focusScope = ownerIdentity === null ? null : `${session.epoch}:${ownerIdentity}`;
  useLayoutEffect(() => {
    setRouteFocusOwner(focusScope);
    return () => {
      setRouteFocusOwner(null);
    };
  }, [focusScope]);
  useKeptScroll(focusScope);
  const lockOwner = matchingLockOwner(owner, session, requester);
  const feedback = useAcceptedOperation(
    requester,
    feedbackDenied(
      lockOwner,
      requester,
      requesterRefused,
      availableRoute(route, views, requesterTasks(actorContext)),
    ),
  );
  const caseNavigation = useCaseNavigation(feedback.owner);
  const { locked, change: setLocked } = useWorkspaceMutationLock(lockOwner);
  const find = useWorkspaceFind(focusScope, views.includes(apiEndpoints.caseList), locked);
  const [refresh, setRefresh] = useState(0);
  const [phoneTitle, setPhoneTitle] = useState<{ path: string; title: string } | null>(null);
  const publishPhoneTitle = useCallback((title: string) => {
    const path = location.pathname + location.search;
    setPhoneTitle((previous) =>
      previous?.path === path && previous.title === title ? previous : { path, title },
    );
  }, []);
  const [phoneAction, setPhoneAction] = useState<HTMLDivElement | null>(null);
  const content = useRouteHeading(route, focusScope, {
    loading: context.loading,
    admitted: actorContext !== null,
  });
  const businessDate = useBusinessDate(actorContext);
  const tasks = requesterTasks(actorContext);
  const committed = (receipt: CaseLinkedReceipt, operationId: string) => {
    if (
      !feedback.accept(
        operationId,
        receiptOutcomeMessage(receipt.document),
        casePath(receipt.caseId),
      )
    ) {
      return;
    }
    if (receipt.document.disclosure === "ERASED") {
      cache?.observeAttachmentErasure(receipt.caseId);
    } else {
      cache?.invalidate();
    }
    setRefresh((value) => value + 1);
    navigate(casePath(receipt.caseId));
  };
  const inactive = inactiveRequester(requester);
  return (
    <InlineNoteDraftProvider key={workspace} owner={lockOwner}>
      <RequesterContext value={requester}>
        <DetailsProvider>
          <WorkspacePresence
            inactive={inactive}
            retained={inactive === null}
            locked={locked}
            onCheck={context.reload}
            feedback={{ message: context.message, loading: context.loading }}
            unanswered={context.value === null}
          >
            <RecoveryProvider identity={requesterRefused ? null : lockOwner}>
              <InlineNoteRecovery />
              <WorkspaceViewsProvider>
                <div className="workspace-shell">
                  <Shell
                    route={route}
                    presentation={presentation}
                    active={route.screen === "reminders" ? "reminders" : active}
                    views={views}
                    tasks={tasks}
                    locked={locked}
                    onFind={find.onFind}
                    phoneActionRef={setPhoneAction}
                    phoneTitle={
                      phoneTitle?.path === location.pathname + location.search
                        ? phoneTitle.title
                        : undefined
                    }
                  />
                  <FindCase
                    open={find.open}
                    returnFocusId={find.returnFocusId}
                    setOpen={find.dismiss}
                  />
                  <PhoneTitleTarget value={publishPhoneTitle}>
                    <PhoneActionTarget value={phoneAction}>
                      <OperationFeedback feedback={feedback}>
                        <main className="workspace-main">
                          <div ref={content}>
                            <LinkNavigationContext value={caseNavigation.linkNavigation}>
                              <WorkspaceRoute
                                key={route.screen === "missing" ? "missing" : ownerIdentity}
                                route={route}
                                offlineSettings={offlineSettings}
                                caseNavigation={caseNavigation}
                                onFind={find.onFind}
                                views={views}
                                noViews={noViews}
                                tasks={tasks}
                                known={actorContext !== null}
                                checking={context.loading}
                                unanswered={unanswered}
                                setLocked={setLocked}
                                committed={committed}
                                refresh={refresh}
                              />
                            </LinkNavigationContext>
                          </div>
                          <KeptDraft owner={lockOwner} />
                          <RecoveryBanner />
                          {businessDate.changedDate === null ? null : (
                            <BusinessDateNotice
                              date={businessDate.changedDate}
                              refresh={businessDate.refresh}
                            />
                          )}
                          <WorkspaceStatus context={context} />
                          {presentation === null ? null : (
                            <ScreenView view={presentation} roles={["NOTICE"]} />
                          )}
                        </main>
                      </OperationFeedback>
                    </PhoneActionTarget>
                  </PhoneTitleTarget>
                </div>
              </WorkspaceViewsProvider>
            </RecoveryProvider>
          </WorkspacePresence>
        </DetailsProvider>
      </RequesterContext>
    </InlineNoteDraftProvider>
  );
};
