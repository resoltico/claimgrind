import { DirectoryPersonPicker } from "../../components/DirectoryPersonPicker";
import { isCanonicalUuid } from "../../protocol/uuid";
import { useDocumentTitle } from "../../hooks/useDocumentTitle";
import { Page } from "../../ui/Page";
import { TextInput } from "../../ui/TextField";
import { useCallback, useEffect, useEffectEvent, useRef, useState } from "react";
import { recommendedActions, type RegionRow, type RequestByEndpoint } from "@contracts/client";
import { termKeys } from "@contracts/messages";
import { apiEndpoints, type ServiceResponse } from "../../api/service";
import { useEndpointPage } from "../../hooks/useEndpointPage";
import { ReadApproval } from "../../hooks/readApproval";
import { obtainApproval } from "../../operation/approval";
import { operationId } from "../../operation/operationId";
import type { OpenNotice } from "../../protocol/notices";
import { useCredential } from "../../session/SessionContext";
import { Button } from "../../ui/Button";
import { ApprovalWait } from "../operation/ApprovalWait";
import { usePresentation } from "../../presentation/context";
import { NoticeView } from "../../presentation/Message";
import { isTerm } from "../../presentation/terms";
import { ListFooter } from "../../ui/ListFooter";
import { Toolbar } from "../../ui/Toolbar";
import { ResultPage } from "../../ui/ResultPage";
import { Select } from "../../ui/Select";

const endpoint = apiEndpoints.disclosureTrail;
const limit = 50;
type TrailSelection = Omit<RequestByEndpoint[typeof endpoint], "cursor" | "limit">;

const select = (reply: ServiceResponse<typeof endpoint>) => {
  if (reply.outcome.kind !== "SUCCEEDED") {
    return null;
  }
  const { document } = reply.outcome;
  if (document.basis.kind !== "SNAPSHOT") {
    return null;
  }
  return {
    items: document.screen.regions.flatMap((region) =>
      region.content.kind === "TABLE" ? region.content.rows : [],
    ),
    nextCursor: document.nextCursor,
    basis: document.basis.observation,
    screen: document.screen,
    disclosure: document.disclosure,
  };
};

const textField = (data: FormData, name: string) => {
  const value = data.get(name);
  return typeof value === "string" && value.trim() !== "" ? value.trim() : undefined;
};

const trailSelection = (form: HTMLFormElement, kind: string, actorId: string): TrailSelection => {
  const fields = new FormData(form);
  const caseTarget = textField(fields, "caseTarget");
  const fromDate = textField(fields, "fromDate");
  const throughDate = textField(fields, "throughDate");
  let target: Pick<TrailSelection, "caseId" | "caseReference"> = {};
  if (caseTarget !== undefined) {
    target = isCanonicalUuid(caseTarget) ? { caseId: caseTarget } : { caseReference: caseTarget };
  }
  return {
    ...(actorId === "" ? {} : { actorId }),
    ...target,
    ...(fromDate === undefined ? {} : { fromDate }),
    ...(throughDate === undefined ? {} : { throughDate }),
    ...(isTerm("disclosureKind", kind) ? { kind } : {}),
  };
};

const trailKinds = Object.keys(termKeys.disclosureKind).filter((kind) =>
  isTerm("disclosureKind", kind),
);

const TrailFilters = ({ apply }: { apply: (selection: TrailSelection) => void }) => {
  const p = usePresentation();
  const [kind, setKind] = useState("");
  const [actor, setActor] = useState("");
  const [rangeError, setRangeError] = useState(false);
  return (
    <form
      aria-label={p.text("endpoint.disclosure.trail.label")}
      onSubmit={(event) => {
        event.preventDefault();
        const selection = trailSelection(event.currentTarget, kind, actor);
        if (
          selection.fromDate !== undefined &&
          selection.throughDate !== undefined &&
          selection.fromDate > selection.throughDate
        ) {
          setRangeError(true);
        } else {
          setRangeError(false);
          apply(selection);
        }
      }}
    >
      <Toolbar>
        <DirectoryPersonPicker selected={actor} change={setActor} />
        <div className="text-field">
          <label htmlFor="trail-case">{p.text("ui.disclosureCaseSelector")}</label>
          <TextInput id="trail-case" name="caseTarget" type="text" autoComplete="off" dir="ltr" />
        </div>
        <Select
          id="trail-kind"
          label={p.text("input.disclosureKind.label")}
          value={kind}
          options={[
            { value: "", label: p.text("label.disclosureAnyKind") },
            ...trailKinds.map((eventKind) => ({
              value: eventKind,
              label: p.term("disclosureKind", eventKind),
            })),
          ]}
          onChange={setKind}
        />
        <div className="text-field">
          <label htmlFor="trail-from">{p.text("input.disclosureFromDate.label")}</label>
          <TextInput
            id="trail-from"
            name="fromDate"
            type="date"
            onChange={() => {
              setRangeError(false);
            }}
          />
        </div>
        <div className="text-field">
          <label htmlFor="trail-through">{p.text("input.disclosureThroughDate.label")}</label>
          <TextInput
            id="trail-through"
            name="throughDate"
            type="date"
            aria-invalid={rangeError || undefined}
            aria-describedby={rangeError ? "trail-date-range" : undefined}
            onChange={() => {
              setRangeError(false);
            }}
          />
        </div>
        {rangeError ? (
          <p id="trail-date-range" role="alert">
            {p.text("diagnostic.DISCLOSURE_DATE_RANGE")}
          </p>
        ) : null}
        <button type="submit">{p.text("ui.applyFilters")}</button>
      </Toolbar>
    </form>
  );
};

/** One approval covers every page read with the same filters. */
type ApprovedSelection = Readonly<{ selection: TrailSelection; approval: ReadApproval }>;
const newSelection = (selection: TrailSelection): ApprovedSelection => ({
  selection,
  approval: new ReadApproval(),
});
const sameSelection = (left: TrailSelection, right: TrailSelection) =>
  JSON.stringify(left) === JSON.stringify(right);

/** Has the person approve the read in a second window, and then reads the same place again. */
const useTrailApproval = ({ selection, approval }: ApprovedSelection, read: () => void) => {
  const credential = useCredential();
  const attempt = useRef<AbortController | null>(null);
  const [location, setLocation] = useState<string | null>(null);
  const [missed, setMissed] = useState<OpenNotice | null>(null);
  const [given, setGiven] = useState<string | null>(null);
  // The page may have been hidden meanwhile, so the read is the one of the latest render.
  const readLatest = useEffectEvent(read);
  useEffect(() => {
    if (given !== null) {
      readLatest();
    }
  }, [given]);
  useEffect(
    () => () => {
      attempt.current?.abort();
    },
    [],
  );
  const ask = async () => {
    const asking = new AbortController();
    attempt.current?.abort();
    attempt.current = asking;
    setMissed(null);
    const approvalId = operationId();
    const failure = await obtainApproval(
      { kind: "DISCLOSURE_TRAIL", approvalId, request: { ...selection, limit } },
      credential,
      asking.signal,
      setLocation,
    );
    if (attempt.current !== asking) {
      return;
    }
    attempt.current = null;
    setLocation(null);
    setMissed(failure);
    if (failure === null) {
      approval.returned(approvalId);
      setGiven(approvalId);
    }
  };
  return {
    location,
    missed,
    ask: () => {
      void ask();
    },
    cancel: () => attempt.current?.abort(),
    /** Other filters need an approval of their own. */
    leave: () => {
      attempt.current?.abort();
      attempt.current = null;
      setLocation(null);
      setMissed(null);
    },
  };
};

const TrailApproval = ({
  location,
  missed,
  ask,
  cancel,
}: Pick<ReturnType<typeof useTrailApproval>, "location" | "missed" | "ask" | "cancel">) => {
  const p = usePresentation();
  const button = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    if (missed !== null) {
      button.current?.focus();
    }
  }, [missed]);
  if (location !== null) {
    return <ApprovalWait message="ui.approval.waitingToRead" location={location} cancel={cancel} />;
  }
  return (
    <>
      {missed === null ? null : (
        <div role="alert">
          <NoticeView value={missed} />
        </div>
      )}
      <p role="status">{p.text("notice.readApprovalNeeded")}</p>
      <Button ref={button} onPress={ask}>
        {p.text("ui.approval.show")}
      </Button>
    </>
  );
};

type TrailPage = NonNullable<ReturnType<typeof select>>;
const headingId = "disclosure-trail-title";
export const DisclosureTrail = () => {
  const p = usePresentation();
  useDocumentTitle(p.text("endpoint.disclosure.trail.label"));
  const [approved, setApproved] = useState(() => newSelection({}));
  const { selection } = approved;
  const input = useCallback(
    (cursor: string | null) => ({
      ...selection,
      limit,
      ...(cursor === null ? {} : { cursor }),
    }),
    [selection],
  );
  const page = useEndpointPage<typeof endpoint, RegionRow, TrailPage>(
    endpoint,
    input,
    select,
    undefined,
    undefined,
    undefined,
    0,
    approved.approval,
  );
  const approving = useTrailApproval(approved, () => {
    document.getElementById(headingId)?.focus();
    page.retry();
  });
  const { message } = page;
  const needsApproval =
    message?.kind === "human" && recommendedActions[message.advice.action].requestsApproval;
  return (
    <Page
      id={headingId}
      title={p.text("endpoint.disclosure.trail.label")}
      className="disclosure-trail"
    >
      <TrailFilters
        apply={(next) => {
          approving.leave();
          setApproved((current) =>
            sameSelection(current.selection, next)
              ? { ...current, selection: next }
              : newSelection(next),
          );
        }}
      />
      {page.loading ? <p role="status">{p.text("ui.loading")}</p> : null}
      {message === null || needsApproval ? null : (
        <div role="alert">
          <NoticeView value={message} />
        </div>
      )}
      {needsApproval || approving.location !== null ? <TrailApproval {...approving} /> : null}
      <ResultPage page={page.view} />
      <ListFooter
        basis={page.page?.basis ?? null}
        moves={page.moves}
        top={headingId}
        refreshFailed={page.refreshFailed}
        refresh={page.page === null ? page.retry : page.refresh}
      />
    </Page>
  );
};
