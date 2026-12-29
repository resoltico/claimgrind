import { operationTask, taskInput, taskScalar } from "../../protocol/taskCatalog";
import { isTerm, isVocabulary } from "../../presentation/terms";
import { renderCatalogKey } from "../../presentation/messages";
import { exactAmount, moneyMinorUnits } from "../../presentation/format";
import { apiEndpoints } from "../../api/service";
import { timelinePage, type TimelinePage } from "../../api/timelinePage";
import {
  useCallback,
  useEffect,
  useEffectEvent,
  useId,
  useLayoutEffect,
  useRef,
  useState,
} from "react";
import { useEndpointPage, useNewRefusal } from "../../hooks/useEndpointPage";
import type {
  HistoryDisclosure,
  RegionTimelineEntry,
  HumanDocument,
  CaseSelector,
  TaskInputId,
  OperationTaskDefinition,
} from "@contracts/client";

import { permitsHistory } from "../../api/historyDisclosure";
import { PresentedValue } from "../../components/PresentedValue";
import { isAmountText } from "../../protocol/scalars";
import { ScreenView } from "../../ui/ScreenView";
import { usePresentation } from "../../presentation/context";
import { NoticeView } from "../../presentation/Message";
import { Button } from "../../ui/Button";
import { PageMoves } from "../../ui/PageMoves";
import { ResultPage } from "../../ui/ResultPage";
import type { RevisionConflictSnapshot } from "../../operation/operationTypes";
import type { OperationModel } from "../../operation/useOperation";
import {} from "./conflict.css";
const historyDisclosure = (document: HumanDocument): HistoryDisclosure | null => {
  switch (document.disclosure) {
    case "FULL":
    case "SUMMARY":
    case "ERASED":
      return document.disclosure;
    default:
      return null;
  }
};
type Scope = {
  target: CaseSelector;
  onRefused: () => void;
  onDisclosureChanged: (disclosure: HistoryDisclosure) => void;
};
type Shown = Readonly<{
  ceiling: HistoryDisclosure;
  timeZone: string;
  /** The heading above the changes, to which each move between the pages returns. */
  top: string;
}>;
const pageLimit = 50;
/** The pages after the one that came with the refusal. They begin where that one ended. */
const FurtherChanges = ({
  start,
  back,
  scope: { target, onRefused, onDisclosureChanged },
  shown: { ceiling, top },
}: {
  start: string;
  back: () => void;
  scope: Scope;
  shown: Shown;
}) => {
  const p = usePresentation();
  const input = useCallback(
    (cursor: string | null) => ({ target, cursor: cursor ?? start, limit: pageLimit }),
    [target, start],
  );
  // The list is read again whenever this callback changes, so it stays the same.
  const refused = useRef(onRefused);
  useLayoutEffect(() => {
    refused.current = onRefused;
  }, [onRefused]);
  const reportRefusal = useCallback(() => {
    refused.current();
  }, []);
  const result = useEndpointPage<
    typeof apiEndpoints.caseTimeline,
    RegionTimelineEntry,
    TimelinePage
  >(apiEndpoints.caseTimeline, input, timelinePage, useNewRefusal(reportRefusal));
  const { page, view, message, loading, moves } = result;
  const level = page?.disclosure ?? null;
  const reported = useRef<HistoryDisclosure>(ceiling);
  const report = useEffectEvent(onDisclosureChanged);
  useEffect(() => {
    // Another level than the case's own shows that access changed since the case was read.
    if (level !== null && level !== ceiling && level !== reported.current) {
      reported.current = level;
      report(level);
    }
  }, [level, ceiling]);
  return (
    <div aria-busy={loading}>
      {message === null ? null : (
        <p role="alert">
          <NoticeView value={message} />
        </p>
      )}
      {loading ? <p role="status">{p.text("ui.loading")}</p> : null}
      <ResultPage page={level !== null && permitsHistory(ceiling, level) ? view : null} />
      {message === null ? null : (
        <Button variant="secondary" onPress={result.retry}>
          {p.text("ui.tryAgain")}
        </Button>
      )}
      <PageMoves
        top={top}
        moves={{
          ...moves,
          number: moves.number + 1,
          previous: moves.previous ?? back,
          first: back,
        }}
      />
    </div>
  );
};
/** The changes since the person's version: first those that came with the refusal, then the rest. */
const ConflictHistory = ({
  initial,
  scope,
  shown,
  further: { opened, open },
}: {
  initial: HumanDocument;
  scope: Scope;
  shown: Shown;
  further: Readonly<{ opened: boolean; open: (opened: boolean) => void }>;
}) => {
  const p = usePresentation();
  const back = () => {
    open(false);
  };
  if (opened && initial.nextCursor !== null) {
    return <FurtherChanges start={initial.nextCursor} back={back} scope={scope} shown={shown} />;
  }
  const disclosure = historyDisclosure(initial);
  return (
    <div>
      {disclosure !== null && permitsHistory(shown.ceiling, disclosure) ? (
        <ScreenView view={initial.screen} timeZone={shown.timeZone} />
      ) : (
        <p>{p.text("label.changesWithheld")}</p>
      )}
      <PageMoves
        top={shown.top}
        moves={{
          number: 1,
          loading: false,
          listChanged: false,
          restarted: false,
          previous: null,
          next:
            initial.nextCursor === null
              ? null
              : () => {
                  open(true);
                },
          first: back,
        }}
      />
    </div>
  );
};
const comparisonValue = (
  p: ReturnType<typeof usePresentation>,
  input: TaskInputId,
  value: unknown,
): string => {
  if (value === null || value === "") {
    return p.text("label.notRecorded");
  }
  if (typeof value !== "string") {
    return typeof value === "number" ? p.integer(value) : p.text("label.changesWithheld");
  }
  const { vocabulary } = taskInput(input);
  if (vocabulary !== null && isVocabulary(vocabulary) && isTerm(vocabulary, value)) {
    return p.term(vocabulary, value);
  }
  switch (taskScalar(input)?.scalar.kind) {
    case "AMOUNT":
      return exactAmount(value, p.displayLocale);
    case "CALENDAR_DATE":
    case "PLANNED_DATE":
      return p.date(value);
    default:
      return value;
  }
};

const comparisonCell = (
  p: ReturnType<typeof usePresentation>,
  { id, pairedWith }: OperationTaskDefinition["inputs"][number],
  values: Readonly<Record<string, unknown>> | null,
  timeZone: string,
) => {
  const value = values === null ? undefined : (values[id] ?? null);
  const currency = pairedWith === null ? undefined : values?.[pairedWith];
  const displayScale = typeof currency === "string" ? moneyMinorUnits(currency) : undefined;
  if (
    taskScalar(id)?.scalar.kind === "AMOUNT" &&
    typeof value === "string" &&
    isAmountText(value) &&
    typeof currency === "string" &&
    displayScale !== undefined
  ) {
    return (
      <PresentedValue
        value={{ kind: "MONEY", amount: value, currency, displayScale }}
        timeZone={timeZone}
      />
    );
  }
  return <bdi>{comparisonValue(p, id, value)}</bdi>;
};

const ConflictComparison = ({
  snapshot,
  draft,
}: {
  snapshot: RevisionConflictSnapshot;
  draft: Readonly<Record<string, unknown>> | null;
}) => {
  const p = usePresentation();
  const { source, latest } = snapshot;
  if (latest === null || draft === null || snapshot.erased) {
    return null;
  }
  const { task } = source.prepared.input;
  const fields = operationTask(task).inputs.filter(
    ({ id, source: inputSource, fixedSeed }) =>
      inputSource === "AUTHORED" && !fixedSeed && Object.hasOwn(draft, id),
  );
  if (fields.length === 0) {
    return null;
  }
  const timeZone =
    latest.current.basis.kind === "SNAPSHOT" ? latest.current.basis.observation.timeZone : "UTC";
  const reviewed = latest.current.history === "FULL" ? (source.reviewedSeeds ?? null) : null;
  return (
    <table className="conflict-comparison">
      <thead>
        <tr>
          {(
            [
              "label.conflictField",
              "label.conflictLatest",
              "label.conflictReviewed",
              "label.conflictDraft",
            ] as const
          ).map((label) => (
            <th key={label} scope="col">
              {p.text(label)}
            </th>
          ))}
        </tr>
      </thead>
      <tbody>
        {fields.map((field) => (
          <tr key={field.id}>
            <th scope="row">{renderCatalogKey(p, taskInput(field.id).labelId)}</th>
            <td>{comparisonCell(p, field, latest.latestSeeds, timeZone)}</td>
            <td>{comparisonCell(p, field, reviewed, timeZone)}</td>
            <td>{comparisonCell(p, field, draft, timeZone)}</td>
          </tr>
        ))}
      </tbody>
    </table>
  );
};

/** The most that the case's own answer lets the changes show. */
const historyCeiling = (snapshot: RevisionConflictSnapshot): HistoryDisclosure => {
  if (snapshot.erased) {
    return "ERASED";
  }
  return snapshot.latest === null || snapshot.latest.current.history === "FULL"
    ? "FULL"
    : "SUMMARY";
};
const ConflictActions = ({
  model,
  latest,
  erased,
  onClose,
}: {
  model: Pick<OperationModel, "busy" | "revalidating" | "revalidateDisclosure" | "reviewLatest">;
  latest: RevisionConflictSnapshot["latest"];
  erased: boolean;
  onClose: () => void;
}) => {
  const p = usePresentation();
  if (latest === null) {
    return (
      <button type="button" disabled={model.revalidating} onClick={model.revalidateDisclosure}>
        {p.text("ui.reloadCurrentCase")}
      </button>
    );
  }
  if (erased || latest.revision === null) {
    return (
      <button type="button" onClick={onClose}>
        {p.text("ui.returnToCase")}
      </button>
    );
  }
  return (
    <button
      type="button"
      className="primary"
      disabled={model.busy}
      onClick={() => void model.reviewLatest()}
    >
      {p.text("ui.conflict.reviewLatest")}
    </button>
  );
};
const conflictDocument = (snapshot: RevisionConflictSnapshot) =>
  snapshot.diagnostic?.document ?? null;
const ConflictHistoryFallback = ({ snapshot }: { snapshot: RevisionConflictSnapshot }) => {
  const p = usePresentation();
  // Without any answer nothing is known about access, for example while it is checked again.
  const unknown = snapshot.latest === null && !snapshot.refused;
  if (
    conflictDocument(snapshot) === null &&
    !snapshot.erased &&
    (unknown || snapshot.latest?.current.history === "FULL")
  ) {
    return null;
  }
  return <p>{p.text("label.changesWithheld")}</p>;
};

export const ConflictChanges = ({
  model,
  snapshot,
  onClose,
}: {
  model: Pick<
    OperationModel,
    | "busy"
    | "revalidating"
    | "refuseAccess"
    | "revalidateDisclosure"
    | "revalidateErasedConflict"
    | "reviewLatest"
    | "comparisonInputs"
  >;
  snapshot: RevisionConflictSnapshot;
  onClose: () => void;
}) => {
  const p = usePresentation();
  const heading = useRef<HTMLHeadingElement>(null);
  const title = useId();
  useEffect(() => {
    heading.current?.focus();
  }, []);
  const changes = conflictDocument(snapshot);
  const metadataAllowed = snapshot.latest === null || snapshot.latest.current.history !== "NONE";
  // Kept here, because a mask takes the changes themselves away.
  const [furtherOpened, setFurtherOpened] = useState(false);
  const onDisclosureChanged = () => {
    model.refuseAccess();
    model.revalidateDisclosure();
  };
  return (
    <section className="revision-conflict" aria-labelledby={title}>
      <h2 ref={heading} id={title} tabIndex={-1}>
        {p.text("label.recordChanged")}
      </h2>
      <p>{p.text("ui.conflict.kept")}</p>
      {snapshot.latest === null ? null : (
        <ScreenView view={snapshot.latest.current.screen} roles={["NOTICE"]} />
      )}
      <ConflictComparison snapshot={snapshot} draft={model.comparisonInputs} />
      {changes === null || historyDisclosure(changes) === null || !metadataAllowed ? (
        <ConflictHistoryFallback snapshot={snapshot} />
      ) : (
        <ConflictHistory
          initial={changes}
          further={{ opened: furtherOpened, open: setFurtherOpened }}
          scope={{
            target: snapshot.target,
            onRefused: onDisclosureChanged,
            onDisclosureChanged: (disclosure) => {
              if (disclosure === "ERASED") {
                model.revalidateErasedConflict();
              } else {
                model.revalidateDisclosure();
              }
            },
          }}
          shown={{
            ceiling: historyCeiling(snapshot),
            top: title,
            timeZone:
              snapshot.latest?.current.basis.kind === "SNAPSHOT"
                ? snapshot.latest.current.basis.observation.timeZone
                : "UTC",
          }}
        />
      )}
      {model.revalidating ? <p role="status">{p.text("ui.conflict.loading")}</p> : null}
      <ConflictActions
        model={model}
        latest={snapshot.latest}
        erased={snapshot.erased}
        onClose={onClose}
      />
    </section>
  );
};
