import type { Notice } from "../../protocol/notices";
import { OperationIdentity } from "./OperationIdentity";
import { withoutTechnicalRegions } from "./technicalRegions";
import type { Screen } from "@contracts/client";
import { recoveryTask, type RecoveryRecord } from "../../protocol/recoveryJournal";
import { casePath } from "../../routing/routes";
import { followLink } from "../../routing/followLink";
import { navigate } from "../../routing/navigation";
import { useRecovery } from "../../recovery/RecoveryContext";
import { isSettled, type RecoveryFinalAnswer } from "../../recovery/recoveryAnswers";
import { useAnswerRenewal } from "../../recovery/useAnswerRenewal";
import { useRequesterContext } from "../../hooks/useRequesterContext";
import { NoticeView } from "../../presentation/Message";
import { renderCatalogKey } from "../../presentation/messages";
import { usePresentation } from "../../presentation/context";
import { ScreenView } from "../../ui/ScreenView";
import "./unconfirmed.css";

const stateLabels = {
  CHECKING: "ui.checking",
  RECORDED: "label.recorded",
  NOT_RECORDED: "label.notRecorded",
} as const;

const RecoveryContent = ({
  view,
  timeZone,
  notRecorded,
}: {
  view: Screen | undefined | null;
  timeZone: string;
  notRecorded: boolean;
}) => {
  if (view !== undefined && view !== null && view.regions.length > 0) {
    return <ScreenView view={withoutTechnicalRegions(view)} timeZone={timeZone} />;
  }
  return notRecorded ? (
    <p>
      <NoticeView value={{ kind: "local", reason: "notAccepted" }} />
    </p>
  ) : null;
};
const RecoveryControls = ({
  answer,
  record,
  busy,
  check,
}: {
  answer: RecoveryFinalAnswer | undefined;
  record: RecoveryRecord;
  busy: boolean;
  check: (record: RecoveryRecord) => void;
}) => {
  const p = usePresentation();
  const caseId = answer?.outcome.kind === "RECORDED" ? answer.outcome.caseId : null;
  const cleanup = answer?.cleanup ?? null;
  return (
    <>
      {caseId === null ? null : (
        <a
          href={casePath(caseId)}
          onClick={(event) => {
            followLink(event, () => {
              navigate(casePath(caseId));
            });
          }}
        >
          {p.text("ui.openCase")}
        </a>
      )}
      {isSettled(answer) ? null : (
        <button
          type="button"
          disabled={busy}
          onClick={() => {
            check(record);
          }}
        >
          {p.text("ui.checkUnresolvedOperation")}
        </button>
      )}
      {cleanup === null ? null : (
        <p role="alert">
          <NoticeView value={cleanup} />
        </p>
      )}
    </>
  );
};
/** The time zone that an answer was recorded in, or else the one that the requester sees. */
const useAnswerZone = (answer: RecoveryFinalAnswer | undefined) => {
  const requester = useRequesterContext();
  return answer?.outcome.kind === "RECORDED"
    ? answer.outcome.timeZone
    : (requester?.basis.observation.timeZone ?? "UTC");
};
const RecoveryCard = ({
  record,
  answer,
  pending,
  failure,
  busy,
  check,
}: {
  record: RecoveryRecord;
  answer: RecoveryFinalAnswer | undefined;
  pending: Screen | undefined;
  /** Why the last question about this change brought no answer. */
  failure: Notice | undefined;
  busy: boolean;
  check: (record: RecoveryRecord) => void;
}) => {
  const p = usePresentation();
  useAnswerRenewal(record);
  const task = recoveryTask(record);
  const state = answer?.outcome.kind ?? "CHECKING";
  const view = answer?.outcome.view ?? pending;
  const zone = useAnswerZone(answer);
  return (
    <li className="recovery-attempt">
      <div className="recovery-card-heading">
        <span className="recovery-state" data-state={state}>
          {p.text(stateLabels[state])}
        </span>
        {state === "RECORDED" || task === undefined ? null : (
          <strong>{renderCatalogKey(p, task.labelId)}</strong>
        )}
      </div>
      <RecoveryContent view={view} timeZone={zone} notRecorded={state === "NOT_RECORDED"} />
      {state === "RECORDED" ? null : <p>{p.text("ui.recoveryIdentityOnly")}</p>}
      {failure === undefined ? null : (
        <div className="recovery-feedback">
          <NoticeView value={failure} />
        </div>
      )}
      <RecoveryControls answer={answer} record={record} busy={busy} check={check} />
      <OperationIdentity operationId={record.operationId} view={view} timeZone={zone} />
    </li>
  );
};

const journalMessage = {
  earlierFormat: "ui.recoveryEarlierFormat",
  unavailable: "ui.recoveryListingUnavailable",
  damaged: "ui.recoveryDamagedRecord",
  unscoped: "ui.recoveryDamagedRecord",
} as const;

export const UnresolvedNotice = ({ showEmpty = false }: { showEmpty?: boolean }) => {
  const p = usePresentation();
  const { operations, presentations, finals, failures, busy, journalIssues, check } = useRecovery();
  const records = [
    ...operations,
    ...Object.values(finals)
      .filter(
        (answer) => !operations.some((record) => record.attemptId === answer.record.attemptId),
      )
      .map((answer) => answer.record),
  ];
  if (!showEmpty && records.length === 0 && journalIssues.length === 0) {
    return null;
  }
  return (
    <section className="unconfirmed-list" role="status" aria-busy={busy !== null}>
      {showEmpty && records.length === 0 && journalIssues.length === 0 ? (
        <p>{p.text("ui.recoveryEmpty")}</p>
      ) : null}
      {journalIssues.map((issue) => (
        <p role="alert" key={issue}>
          {p.text(journalMessage[issue])}
        </p>
      ))}
      <ul>
        {records.map((record) => (
          <RecoveryCard
            key={record.attemptId}
            record={record}
            answer={finals[record.attemptId]}
            pending={presentations[record.attemptId]}
            failure={failures[record.attemptId]?.notice}
            busy={busy !== null}
            check={check}
          />
        ))}
      </ul>
    </section>
  );
};
