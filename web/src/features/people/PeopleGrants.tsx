import { limits } from "@contracts/client";
import { apiEndpoints, type ServiceResponse } from "../../api/service";
import { hasDocumentSubject, type PersonDocument } from "../../protocol/types";
import { isOperationAffordance, type OperationAffordance } from "../../operation/affordances";
import type { RegionRow, Screen, Region, PresentedValue as Value } from "@contracts/client";

import { ScreenView } from "../../ui/ScreenView";

import { useCallback, useEffect, useId, type ReactNode } from "react";

import type { OpenNotice } from "../../protocol/notices";

import { useEndpointPage } from "../../hooks/useEndpointPage";
import { PrivateAnswer } from "../../hooks/usePrivateAnswer";
import { useEndpointCache } from "../../hooks/EndpointProvider";
import type { ClockReading } from "../../hooks/displayLease";
import { NoticeView } from "../../presentation/Message";
import { usePresentation } from "../../presentation/context";
import { PresentedValue } from "../../components/PresentedValue";
import { IconButton } from "../../ui/IconButton";
import { WorkDialog } from "../../ui/WorkDialog";
import { Button } from "../../ui/Button";
import { PageMoves } from "../../ui/PageMoves";
import { useSettingsDetour } from "../../hooks/SettingsDetourContext";
import { followLink } from "../../routing/followLink";
import { navigate } from "../../routing/navigation";
import { RegionView } from "../../ui/regions/RegionView";
import { coreLinkPath } from "../../routing/coreLinks";

export type RevocationControl = OperationAffordance;
const grantPage = (
  response: ServiceResponse<typeof apiEndpoints.peopleGrants>,
  actorId: string,
  sent: ClockReading,
  display: number,
) => {
  if (response.outcome.kind !== "SUCCEEDED") {
    return null;
  }
  const { document } = response.outcome;
  if (
    !hasDocumentSubject(document, "PERSON") ||
    document.basis.kind !== "SNAPSHOT" ||
    document.subject.actorId !== actorId
  ) {
    return null;
  }
  return {
    items: document.screen.regions.flatMap((region) =>
      region.content.kind === "TABLE" ? region.content.rows : [],
    ),
    nextCursor: document.nextCursor,
    screen: document.screen,
    disclosure: document.disclosure,
    basis: document.basis.observation,
    document,
    answer: new PrivateAnswer(document, sent, display),
  };
};
type GrantPage = NonNullable<ReturnType<typeof grantPage>>;
type Props = {
  actorId: string;
  /** The facts may be shown. Without that the dialog stays open and empty. */
  available?: boolean;
  onBack: () => void;
  onDisclosureRefused: (notice?: OpenNotice) => void;
  onActor?: ((answer: PrivateAnswer<PersonDocument>) => void) | undefined;
  open?: boolean;
  actions?: ReactNode;
  onRevoke?: ((grant: RevocationControl) => void) | undefined;
};
const continuationKey = (page: GrantPage) =>
  JSON.stringify([page.document.disclosure, page.document.actions]);
const useActorGrants = (actorId: string, onDisclosureRefused: Props["onDisclosureRefused"]) => {
  const cache = useEndpointCache();
  const input = useCallback(
    (cursor: string | null) => ({
      actorId,
      ...(cursor === null ? {} : { cursor }),
      limit: limits.maximumPageSize,
    }),
    [actorId],
  );
  const select = useCallback(
    (response: ServiceResponse<typeof apiEndpoints.peopleGrants>, sent: ClockReading) =>
      grantPage(response, actorId, sent, cache?.display() ?? 0),
    [actorId, cache],
  );
  return useEndpointPage<typeof apiEndpoints.peopleGrants, RegionRow, GrantPage>(
    apiEndpoints.peopleGrants,
    input,
    select,
    onDisclosureRefused,
    undefined,
    continuationKey,
  );
};
const useShownGrants = (
  actorId: string,
  available: boolean,
  onDisclosureRefused: Props["onDisclosureRefused"],
) => {
  const page = useActorGrants(actorId, onDisclosureRefused);
  return available ? page : { ...page, page: null, view: null, loading: true };
};
const PersonContents = ({
  page,
  actions,
  onRevoke,
}: {
  page: ReturnType<typeof useActorGrants>;
  actions: ReactNode;
  onRevoke: Props["onRevoke"];
}) => {
  const p = usePresentation();
  const id = useId();
  const { view, moves } = page;
  const whole = moves.previous === null && moves.next === null;
  return (
    <>
      {actions}
      {view === null ? null : (
        <section id={id} tabIndex={-1} aria-label={p.text("field.grants.label")}>
          <ScreenView
            key={page.moves.number}
            view={view.view}
            timeZone={view.basis.timeZone}
            roles={["ACCESS"]}
            onAction={(action) => {
              if (isOperationAffordance(action)) {
                onRevoke?.(action);
              }
            }}
          />
        </section>
      )}
      {view?.view.regions
        .filter((region) => region.role === "DETAILS")
        .map((region) => (
          <RegionView key={region.role} region={region} timeZone={view.basis.timeZone} />
        ))}
      {page.message === null ? null : (
        <p role="alert">
          <NoticeView value={page.message} />
        </p>
      )}
      {page.loading ? <p role="status">{p.text("ui.loading")}</p> : null}
      {page.page === null ? null : (
        <a
          className="actor-detail-link"
          href={`/people-history?actorId=${encodeURIComponent(page.page.document.subject.actorId)}`}
          onClick={(event) => {
            followLink(event, () => {
              navigate(
                `/people-history?actorId=${encodeURIComponent(page.page!.document.subject.actorId)}`,
              );
            });
          }}
        >
          {p.text("ui.accountAccessHistory")}
        </a>
      )}
      {page.page === null ? null : (
        <p role="status">{p.text(whole ? "ui.rolesEnd" : "ui.rolesPartial")}</p>
      )}
      <button type="button" disabled={page.loading} onClick={page.retry}>
        {p.text("ui.reloadRoles")}
      </button>
      <PageMoves moves={page.moves} top={id} />
    </>
  );
};
const responsibilityLink = (document: PersonDocument | null) => {
  const offered = document?.links.find(
    (named) => named.rel === "VIEW" && named.link.endpoint === apiEndpoints.caseList,
  )?.link;
  const href = offered === undefined ? undefined : coreLinkPath(offered);
  return href === undefined
    ? undefined
    : {
        column: "responsibleCases",
        href,
        follow: () => {
          navigate(href);
        },
      };
};

const accountPresentation = (
  screen: Screen | undefined,
): { caption: Value | undefined; body: Region | undefined } => {
  const account = screen?.regions.find((region) => region.role === "ACCOUNT");
  if (account?.role !== "ACCOUNT" || account.content.kind !== "ENTRIES") {
    return { caption: undefined, body: undefined };
  }
  const { entries } = account.content;
  return {
    caption: entries.find((entry) => entry.key === "actor")?.value,
    body: {
      ...account,
      content: { kind: "ENTRIES", entries: entries.filter((entry) => entry.key !== "actor") },
    },
  };
};
const PersonAccountFacts = ({
  body,
  timeZone,
  countLink,
}: {
  body: Region | undefined;
  timeZone: string;
  countLink: ReturnType<typeof responsibilityLink>;
}) =>
  body === undefined ? null : (
    <RegionView
      region={body}
      timeZone={timeZone}
      {...(countLink === undefined ? {} : { countLink })}
    />
  );
const PersonTitle = ({ caption, timeZone }: { caption: Value | undefined; timeZone: string }) => {
  const p = usePresentation();
  return caption === undefined ? (
    p.text("label.account")
  ) : (
    <PresentedValue value={caption} timeZone={timeZone} avatar />
  );
};
const SettingsVisit = () => {
  const p = usePresentation();
  const settings = useSettingsDetour();
  return settings === null ? null : (
    <IconButton icon="settings" label={p.text("ui.settings")} onPress={settings.visit} />
  );
};
export const PeopleGrants = ({
  actorId,
  available = true,
  onBack,
  onDisclosureRefused,
  onActor,
  open = true,
  actions,
  onRevoke,
}: Props) => {
  const p = usePresentation();
  const settings = useSettingsDetour();
  const page = useShownGrants(actorId, available, onDisclosureRefused);
  const document = page.page?.document ?? null;
  const answer = page.page?.answer ?? null;
  useEffect(() => {
    if (answer !== null) {
      onActor?.(answer);
    }
  }, [answer, onActor]);
  const { caption, body } = accountPresentation(page.view?.view);
  const zone = page.page?.basis.timeZone ?? "UTC";
  const countLink = responsibilityLink(document);
  return (
    <WorkDialog
      title={<PersonTitle caption={caption} timeZone={zone} />}
      identity={<PersonAccountFacts body={body} timeZone={zone} countLink={countLink} />}
      closeLabel={p.text("ui.close")}
      headerEnd={
        <div className="actions">
          <SettingsVisit />
          <IconButton icon="close" label={p.text("ui.close")} onPress={onBack} />
        </div>
      }
      isOpen={open && settings?.paused !== true}
      isDismissable
      onOpenChange={(next) => {
        if (!next) {
          onBack();
        }
      }}
      footer={
        <Button variant="secondary" onPress={onBack}>
          {p.text("ui.close")}
        </Button>
      }
    >
      <PersonContents page={page} actions={actions} onRevoke={onRevoke} />
    </WorkDialog>
  );
};
