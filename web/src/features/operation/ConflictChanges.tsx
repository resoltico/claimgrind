import { operationTask, taskInput, taskScalar } from "../../protocol/taskCatalog";
import { isTerm, isVocabulary } from "../../presentation/terms";
import { renderCatalogKey } from "../../presentation/messages";
import { exactAmount, moneyMinorUnits } from "../../presentation/format";
import {
  apiEndpoints,
  readerNotice,
  type ApiResult,
  type ServiceResponse,
} from "../../api/service";
import { useEffect, useRef, useState, useId } from "react";
import { useAskPrivately, useKeptAnswer, type EndpointAnswer } from "../../hooks/usePrivateAnswer";
import type {
  HistoryDisclosure,
  Screen,
  HumanDocument,
  CaseSelector,
  TaskInputId,
  OperationTaskDefinition,
} from "@contracts/client";

import { permitsHistory } from "../../api/historyDisclosure";
import { isDisclosureRefused } from "../../api/outcomes";
import { PresentedValue } from "../../components/PresentedValue";
import { isAmountText } from "../../protocol/scalars";
import { ScreenView } from "../../ui/ScreenView";
import { usePresentation } from "../../presentation/context";
import { NoticeView } from "../../presentation/Message";
import type { OpenNotice } from "../../protocol/notices";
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
type TimelineResult = ApiResult<ServiceResponse<typeof apiEndpoints.caseTimeline>>;
type FurtherPages = {
  pages: ReadonlyArray<{ view: Screen; disclosure: HistoryDisclosure }>;
  cursor: string | null;
};
const succeededDocument = (result: TimelineResult): HumanDocument | null =>
  result.kind === "outcome" && result.value.outcome.kind === "SUCCEEDED"
    ? result.value.outcome.document
    : null;
type TimelineReply =
  | { kind: "page"; disclosure: HistoryDisclosure; cursor: string | null }
  | { kind: "withheld" }
  | { kind: "refused" | "rejected" | "failed"; notice: OpenNotice };
const timelineReply = (result: TimelineResult): TimelineReply => {
  const page = succeededDocument(result);
  if (page !== null) {
    const disclosure = historyDisclosure(page);
    return disclosure === null
      ? { kind: "withheld" }
      : { kind: "page", disclosure, cursor: page.nextCursor };
  }
  const notice = readerNotice(apiEndpoints.caseTimeline, result);
  if (isDisclosureRefused(result)) {
    return { kind: "refused", notice };
  }
  return result.kind === "outcome" && result.value.outcome.kind === "REJECTED"
    ? { kind: "rejected", notice }
    : { kind: "failed", notice };
};
type Scope = {
  target: CaseSelector;
  onRefused: () => void;
  onDisclosureChanged: (disclosure: HistoryDisclosure) => void;
};
const ConflictPage = ({
  initial,
  detail,
  scope,
  timeZone,
}: {
  initial: HumanDocument;
  detail: "CURRENT" | "SUMMARY" | "ERASED";
  scope: Scope;
  timeZone: string;
}) => {
  const p = usePresentation();
  const ceiling: HistoryDisclosure = detail === "CURRENT" ? "FULL" : detail;
  const initialDisclosure = historyDisclosure(initial);
  const initialAllowed = initialDisclosure !== null && permitsHistory(ceiling, initialDisclosure);
  const further = useKeptAnswer<FurtherPages>();
  const [withdrawn, setWithdrawn] = useState(false);
  const first = initialAllowed ? [{ view: initial.screen, disclosure: initialDisclosure }] : [];
  const reached = further.value ?? { pages: first, cursor: initial.nextCursor };
  const pages = withdrawn ? [] : reached.pages;
  const cursor = withdrawn ? null : reached.cursor;
  const [loading, setLoading] = useState(false);
  const [message, setMessage] = useState<OpenNotice | null>(null);
  const pending = useRef<AbortController | null>(null);
  const ask = useAskPrivately();
  useEffect(
    () => () => {
      pending.current?.abort();
    },
    [],
  );
  const withdraw = () => {
    further.drop();
    setWithdrawn(true);
  };
  const append = (
    answer: EndpointAnswer<typeof apiEndpoints.caseTimeline>,
    { disclosure, cursor: next }: Extract<TimelineReply, { kind: "page" }>,
  ) => {
    const previous = reached.pages.at(-1)?.disclosure ?? initialDisclosure;
    const changed = previous !== disclosure;
    further.keep(
      answer.derive(
        (result) => ({
          pages: [
            ...(changed ? [] : reached.pages),
            { view: succeededDocument(result)!.screen, disclosure },
          ],
          cursor: next,
        }),
        changed ? null : further.answer,
      ),
    );
    if (changed) {
      scope.onDisclosureChanged(disclosure);
    }
  };
  const load = async () => {
    if (cursor === null || pending.current !== null) {
      return;
    }
    const controller = new AbortController();
    pending.current = controller;
    setLoading(true);
    setMessage(null);
    try {
      const answer = await ask(
        apiEndpoints.caseTimeline,
        { target: scope.target, cursor, limit: 50 },
        controller.signal,
      );
      if (controller.signal.aborted) {
        return;
      }
      const reply = answer.read(timelineReply);
      if (reply.kind === "page") {
        append(answer, reply);
        return;
      }
      if (reply.kind !== "failed") {
        withdraw();
      }
      if (reply.kind !== "withheld") {
        setMessage(reply.notice);
      }
      if (reply.kind === "refused") {
        scope.onRefused();
      }
    } finally {
      if (pending.current === controller) {
        pending.current = null;
        if (!controller.signal.aborted) {
          setLoading(false);
        }
      }
    }
  };
  return (
    <div aria-busy={loading}>
      {initialAllowed ? null : <p>{p.text("label.changesWithheld")}</p>}
      {pages
        .filter((page) => permitsHistory(ceiling, page.disclosure))
        .map(({ view }, index) => (
          // oxlint-disable-next-line react/no-array-index-key -- Append-only pages clear on disclosure refusal.
          <ScreenView key={index} view={view} timeZone={timeZone} />
        ))}
      {message === null ? null : (
        <p role="alert">
          <NoticeView value={message} />
        </p>
      )}
      {cursor === null ? null : (
        <button type="button" disabled={loading} onClick={() => void load()}>
          {p.text("ui.loadMore")}
        </button>
      )}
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

const detailFor = (snapshot: RevisionConflictSnapshot) => {
  if (snapshot.erased) {
    return "ERASED";
  }
  if (snapshot.latest === null) {
    return "CURRENT";
  }
  return snapshot.latest.current.history === "FULL" ? "CURRENT" : "SUMMARY";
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
  if (
    conflictDocument(snapshot) === null &&
    snapshot.latest?.current.history === "FULL" &&
    !snapshot.erased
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
    | "invalidateDisclosure"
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
  const detail = detailFor(snapshot);
  const onDisclosureChanged = () => {
    model.invalidateDisclosure();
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
        <ConflictPage
          key={snapshot.identity.id}
          initial={changes}
          detail={detail}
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
          timeZone={
            snapshot.latest?.current.basis.kind === "SNAPSHOT"
              ? snapshot.latest.current.basis.observation.timeZone
              : "UTC"
          }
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
