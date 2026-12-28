import { InlineDetails } from "../../ui/TechnicalDetails";
import type { ReviewStep } from "../../operation/reviewStep";
import { objectIdentity } from "../../utils/objectIdentity";
import { SuppliedMessage } from "../../ui/SuppliedMessage";
import { TextInput } from "../../ui/TextField";
import type { apiEndpoints, CurrentCase } from "../../api/service";
import { Button } from "../../ui/Button";
import { useId, useState, type ReactNode } from "react";
import { ScreenView } from "../../ui/ScreenView";
import { ReviewPresentation } from "../../components/ReviewPresentation";
import { isHumanReviewComplete } from "../../presentation/review";
import { taskForCommand } from "../../protocol/taskCatalog";
import type { HumanReview } from "@contracts/client";
import type { PreparedRequest } from "../../protocol/preparedRequest";
import { usePresentation } from "../../presentation/context";
import { NoticeView } from "../../presentation/Message";
import { renderCatalogKey } from "../../presentation/messages";

type ReviewModel = {
  prepared: PreparedRequest<typeof apiEndpoints.operationExecute> | null;
  review: HumanReview | null;
  /** How to confirm the review in this step, also while its facts are not shown. */
  reviewStep: ReviewStep | null;
  phase: string;
  busy: boolean;
  confirmed: boolean;
  confirm: (value: boolean) => void;
  execute: () => Promise<void>;
  returnToEdit: () => void;
};
const ReviewBody = ({ review, showsSubject }: { review: HumanReview; showsSubject: boolean }) => {
  const p = usePresentation();
  if (review.document.basis.kind !== "SNAPSHOT") {
    return null;
  }
  const basis = review.document.basis.observation;
  const ordinary = review.document.screen.regions.filter(
    ({ role }) => (!showsSubject && role === "IDENTITY") || role === "NOTICE" || role === "FACTS",
  );
  const absent = review.presentation.notEntered ?? [];
  return (
    <>
      <ScreenView view={{ regions: ordinary }} timeZone={basis.timeZone} />
      <ReviewPresentation value={review.presentation} timeZone={basis.timeZone} />
      {absent.length > 0 ? (
        <p>
          {p.text("label.reviewNotEntered", {
            fields: new Intl.ListFormat(p.language === "en-XA" ? "en" : p.language).format(
              absent.map((key) => renderCatalogKey(p, key)),
            ),
          })}
        </p>
      ) : null}
    </>
  );
};
const useReviewChallenge = (model: ReviewModel) => {
  const operationId = model.prepared?.input.operationId ?? null;
  const review = model.review === null ? null : objectIdentity(model.review);
  const [checked, setChecked] = useState(false);
  const [challenge, setChallenge] = useState<{
    operationId: string | null;
    review: number | null;
    text: string;
  }>({ operationId, review, text: "" });
  // What was typed stands while it is acted on, under the ID that an approval gave the request.
  const changed =
    !model.busy &&
    (challenge.operationId !== operationId || (review !== null && challenge.review !== review));
  if (changed) {
    setChallenge({ operationId, review, text: "" });
    setChecked(false);
  }
  return {
    typed: changed ? "" : challenge.text,
    setChallenge,
    checked: !changed && checked,
    setChecked,
    operationId,
    reviewed: review,
  };
};
const canSubmit = (ready: boolean, paused: boolean, busy: boolean) => ready && !paused && !busy;
const confirmationLabel = (
  kind: ReviewStep["confirmation"],
  p: ReturnType<typeof usePresentation>,
) => {
  switch (kind) {
    case "ACKNOWLEDGEMENT":
      return null;
    case "CASE_REFERENCE":
      return p.text("ui.exactCaseReference", { label: p.fieldLabel("caseReference") });
    case "OPERATION":
      return p.text("ui.exactOperationId");
    case "PRINCIPAL":
      return p.text("ui.exactPrincipalSubject");
  }
};
/** What to type, or null while the review's facts are not shown. */
const expectedText = (review: HumanReview | null) => {
  if (review?.document.subject.kind !== "REVIEW") {
    return null;
  }
  const target = review.document.subject.confirmation;
  switch (target.kind) {
    case "ACKNOWLEDGEMENT":
      return null;
    case "CASE_REFERENCE":
      return target.reference;
    case "OPERATION":
      return target.operationId;
    case "PRINCIPAL":
      return target.confirmationText;
  }
};
const ExactConfirmation = ({
  id,
  label,
  expected,
  typed,
  timeZone,
  disabled,
  mismatch,
  check,
  change,
}: {
  id: string;
  label: string;
  expected: string | null;
  typed: string;
  timeZone: string;
  disabled: boolean;
  mismatch: boolean;
  check: () => void;
  change: (text: string) => void;
}) => {
  const p = usePresentation();
  return (
    <div className="text-field irreversible-confirmation">
      <p id={`${id}-instruction`}>
        {expected === null ? null : (
          <SuppliedMessage
            timeZone={timeZone}
            message={{
              messageId: "label.review.exactInstruction",
              arguments: [{ key: "target", value: { kind: "IDENTIFIER", value: expected } }],
            }}
          />
        )}
      </p>
      <label htmlFor={id}>{label}</label>
      <TextInput
        id={id}
        type="text"
        aria-describedby={mismatch ? `${id}-instruction ${id}-mismatch` : `${id}-instruction`}
        aria-invalid={mismatch || undefined}
        autoComplete="off"
        spellCheck={false}
        dir="ltr"
        value={typed}
        disabled={disabled}
        onKeyDown={(event) => {
          if (event.key === "Enter" && typed !== expected) {
            event.preventDefault();
            check();
          }
        }}
        onBlur={() => {
          if (typed !== "") {
            check();
          }
        }}
        onChange={(event) => {
          change(event.target.value);
        }}
      />
      <p id={`${id}-mismatch`} role="status">
        {mismatch ? renderCatalogKey(p, "label.review.exactMismatch") : null}
      </p>
    </div>
  );
};
const submitLabel = (
  p: ReturnType<typeof usePresentation>,
  phase: ReviewModel["phase"],
  labelId: string,
) => {
  if (phase === "PREPARING") {
    return p.text("ui.preparingRecovery");
  }
  return phase === "SUBMITTING" ? p.text("ui.submitting") : renderCatalogKey(p, labelId);
};
const useReviewControls = (model: ReviewModel, paused: boolean) => {
  const p = usePresentation();
  const id = useId();
  const { typed, setChallenge, checked, setChecked, operationId, reviewed } =
    useReviewChallenge(model);
  const { review, reviewStep: step } = model;
  if (model.prepared === null || step === null) {
    return null;
  }
  const task = taskForCommand(model.prepared.input);
  const label = confirmationLabel(step.confirmation, p);
  const expected = expectedText(review);
  const ready = label === null ? !step.irreversible : typed === expected;
  const timeZone =
    review?.document.basis.kind === "SNAPSHOT" ? review.document.basis.observation.timeZone : "UTC";
  return {
    body:
      label === null ? (
        <p>{renderCatalogKey(p, "label.review.acknowledgement")}</p>
      ) : (
        <ExactConfirmation
          id={id}
          label={label}
          expected={expected}
          typed={typed}
          timeZone={timeZone}
          disabled={model.busy}
          mismatch={review !== null && checked && !ready}
          check={() => {
            if (review !== null && !ready) {
              setChecked(true);
            }
          }}
          change={(text) => {
            setChecked(false);
            setChallenge({ operationId, review: reviewed, text });
            model.confirm(text === expected);
          }}
        />
      ),
    action: (
      <Button
        variant={step.irreversible ? "danger" : "primary"}
        data-confirm-operation
        isWaiting={review === null}
        isDisabled={review !== null && !canSubmit(ready, paused, model.busy)}
        onPress={() => {
          if (canSubmit(ready, paused, model.busy)) {
            model.confirm(true);
            void model.execute();
          }
        }}
      >
        {submitLabel(p, model.phase, task.labelId)}
      </Button>
    ),
  };
};
const ReviewFacts = ({
  review,
  complete,
  showsSubject,
}: {
  review: HumanReview;
  complete: boolean;
  showsSubject: boolean;
}) => {
  const p = usePresentation();
  if (!complete || review.document.basis.kind !== "SNAPSHOT") {
    return (
      <p role="alert" data-incomplete-review>
        <NoticeView value={{ kind: "local", reason: "incomplete" }} />
      </p>
    );
  }
  const basis = review.document.basis.observation;
  return (
    <>
      <ReviewBody review={review} showsSubject={showsSubject} />
      <p className="review-basis" title={basis.observedAt}>
        {p.text("ui.review.checked", { when: p.recordedTime(basis.observedAt, basis.timeZone) })}
      </p>
      <ScreenView view={review.document.screen} roles={["DETAILS"]} timeZone={basis.timeZone} />
      {review.presentation.changes.some((entry) => entry.prominence === "DETAIL") ? (
        <InlineDetails subject="review" className="review-request">
          <ReviewPresentation value={review.presentation} timeZone={basis.timeZone} technical />
        </InlineDetails>
      ) : null}
      <p className="review-advisory">{p.text("ui.unchangedUntilSubmit")}</p>
    </>
  );
};
/** Hidden facts can't be incomplete; the review is checked when it is shown again. */
const isComplete = ({ review, prepared }: ReviewModel, current?: CurrentCase | null) =>
  review === null || (prepared !== null && isHumanReviewComplete(review, prepared.input, current));
export const OperationReview = ({
  model,
  paused = false,
  showsSubject = false,
  current,
  children,
}: {
  model: ReviewModel;
  paused?: boolean;
  showsSubject?: boolean;
  current?: CurrentCase | null;
  children: (parts: { body: ReactNode; actions: ReactNode } | null) => ReactNode;
}) => {
  const p = usePresentation();
  const complete = isComplete(model, current);
  const controls = useReviewControls(model, paused || !complete);
  if ((model.review === null && model.reviewStep === null) || model.prepared === null) {
    return children(null);
  }
  const body = (
    <>
      {model.review === null ? null : (
        <ReviewFacts review={model.review} complete={complete} showsSubject={showsSubject} />
      )}
      {complete ? controls?.body : null}
    </>
  );
  const actions = (
    <>
      <Button variant="secondary" isDisabled={model.busy} onPress={model.returnToEdit}>
        {p.text("ui.returnToEdit")}
      </Button>
      {controls?.action}
    </>
  );
  return children({ body, actions });
};
