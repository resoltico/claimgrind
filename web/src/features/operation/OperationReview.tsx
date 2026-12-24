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
  const changed =
    challenge.operationId !== operationId || (review !== null && challenge.review !== review);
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
const describeTarget = (
  target: Extract<HumanReview["document"]["subject"], { kind: "REVIEW" }>["confirmation"],
  p: ReturnType<typeof usePresentation>,
) => {
  switch (target.kind) {
    case "ACKNOWLEDGEMENT":
      return null;
    case "CASE_REFERENCE":
      return {
        expected: target.reference,
        label: p.text("ui.exactCaseReference", { label: p.fieldLabel("caseReference") }),
      };
    case "OPERATION":
      return { expected: target.operationId, label: p.text("ui.exactOperationId") };
    case "PRINCIPAL":
      return { expected: target.confirmationText, label: p.text("ui.exactPrincipalSubject") };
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
  expected: string;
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
        <SuppliedMessage
          timeZone={timeZone}
          message={{
            messageId: "label.review.exactInstruction",
            arguments: [{ key: "target", value: { kind: "IDENTIFIER", value: expected } }],
          }}
        />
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
const useReviewControls = (model: ReviewModel, paused: boolean) => {
  const p = usePresentation();
  const id = useId();
  const { typed, setChallenge, checked, setChecked, operationId, reviewed } =
    useReviewChallenge(model);
  const { review } = model;
  if (
    model.prepared === null ||
    review === null ||
    review.document.subject.kind !== "REVIEW" ||
    review.document.basis.kind !== "SNAPSHOT"
  ) {
    return null;
  }
  const task = taskForCommand(model.prepared.input);
  const binding = review.document.subject;
  const target = binding.confirmation;
  const requirement = describeTarget(target, p);
  const irreversible = binding.consequence === "IRREVERSIBLE";
  const ready = requirement === null ? !irreversible : typed === requirement.expected;
  let submitText = renderCatalogKey(p, task.labelId);
  if (model.phase === "PREPARING") {
    submitText = p.text("ui.preparingRecovery");
  } else if (model.phase === "SUBMITTING") {
    submitText = p.text("ui.submitting");
  }
  return {
    body:
      requirement === null ? (
        <p>{renderCatalogKey(p, "label.review.acknowledgement")}</p>
      ) : (
        <ExactConfirmation
          id={id}
          label={requirement.label}
          expected={requirement.expected}
          typed={typed}
          timeZone={review.document.basis.observation.timeZone}
          disabled={model.busy}
          mismatch={checked && !ready}
          check={() => {
            if (!ready) {
              setChecked(true);
            }
          }}
          change={(text) => {
            setChecked(false);
            setChallenge({ operationId, review: reviewed, text });
            model.confirm(text === requirement.expected);
          }}
        />
      ),
    action: (
      <Button
        variant={irreversible ? "danger" : "primary"}
        data-confirm-operation
        isDisabled={!canSubmit(ready, paused, model.busy)}
        onPress={() => {
          if (canSubmit(ready, paused, model.busy)) {
            model.confirm(true);
            void model.execute();
          }
        }}
      >
        {submitText}
      </Button>
    ),
  };
};
const ReviewContents = ({
  review,
  complete,
  confirmation,
  showsSubject,
}: {
  review: HumanReview;
  complete: boolean;
  confirmation: ReactNode;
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
        <details className="review-request">
          <summary>{p.text("label.technicalDetails")}</summary>
          <ReviewPresentation value={review.presentation} timeZone={basis.timeZone} technical />
        </details>
      ) : null}
      <p className="review-advisory">{p.text("ui.unchangedUntilSubmit")}</p>
      {confirmation}
    </>
  );
};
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
  const complete =
    model.review === null ||
    (model.prepared !== null && isHumanReviewComplete(model.review, model.prepared.input, current));
  const controls = useReviewControls(model, paused || !complete);
  if (model.review === null || model.prepared === null) {
    return children(null);
  }
  const body = (
    <ReviewContents
      review={model.review}
      complete={complete}
      confirmation={complete ? controls?.body : null}
      showsSubject={showsSubject}
    />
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
