import { allActions } from "../../operation/affordances";
import { hasCaseAction, sameCaseAction } from "../../operation/operationConflict";
import { isCaseAct } from "../../operation/metadata";
import { operationTask } from "../../protocol/taskCatalog";
import { linkedCaseReceipt } from "../../protocol/types";

import { captureAmountEntry, normalizeAmountValues } from "../../presentation/amountEntry";
import { useCallback, useEffect, useEffectEvent, useLayoutEffect, useRef } from "react";
import { useOperationNavigation } from "../../hooks/useOperationNavigation";
import { useRequesterContext } from "../../hooks/useRequesterContext";
import { useCredential } from "../../session/SessionContext";
import { usePresentation } from "../../presentation/context";
import { useOperation } from "../../operation/useOperation";
import { AcceptedOperation } from "./OperationDialogs";
import { OperationPanel, OperationDiscard } from "./OperationPanel";
import type { OperationEditorProps } from "../../operation/editorTypes";
const useCaseOperation = (props: OperationEditorProps) => {
  const credential = useCredential();
  const p = usePresentation();
  const model = useOperation({
    subject: operationTask(props.initialAct).subject,
    ...(props.affordance === undefined ? {} : { affordance: props.affordance }),
    kind: props.initialAct,
    current: props.current,
    observedCase: props.observedCase,
    prefill: props.prefill ?? {},
    ...(props.binding === undefined ? {} : { binding: props.binding }),
    credential,
    normalizeValues: normalizeAmountValues,
    captureValue: (path, value, entry) => captureAmountEntry(path, value, entry, p.displayLocale),
    onLockChange: props.onMutationLockChange,
  });
  const reviewed = useRef(false);
  useEffect(() => {
    if (
      props.autoReview === true &&
      model.affordance?.blocked === null &&
      !reviewed.current &&
      model.ownerVerified &&
      model.disclosureCurrent
    ) {
      reviewed.current = true;
      void model.preview();
    }
  }, [props.autoReview, model]);
  const invalidate = useEffectEvent(() => {
    model.invalidateDisclosure();
  });
  useLayoutEffect(() => {
    if (props.disclosureAvailable === false) {
      invalidate();
    }
  }, [props.disclosureAvailable]);
  const navigation = useOperationNavigation(model, props.onClose);
  const recorded = useRef<string | null>(null);
  const commit = useCallback(
    (receipt: Parameters<OperationEditorProps["onCommitted"]>[0]) => {
      const operationId = model.prepared?.input.operationId;
      if (operationId !== undefined && recorded.current !== operationId) {
        recorded.current = operationId;
        navigation.committed();
        props.onCommitted(receipt, operationId);
      }
    },
    [navigation, props, model.prepared],
  );
  useEffect(() => {
    const receipt = model.receipt === null ? null : linkedCaseReceipt(model.receipt);
    if (model.ownerVerified && receipt !== null) {
      commit(receipt);
    }
  }, [model.receipt, model.ownerVerified, commit]);
  return { model, navigation, commit };
};
const caseOffers = (
  props: OperationEditorProps,
  current: OperationEditorProps["current"],
  requester: ReturnType<typeof useRequesterContext>,
) => {
  const { subject } = operationTask(props.initialAct);
  const { affordance } = props;
  const exactOffer =
    affordance !== undefined && props.current !== null && !hasCaseAction(props.current, affordance)
      ? [affordance]
      : [];
  const actions = current === null ? (requester?.actions ?? []) : allActions(current);
  return [...exactOffer, ...actions]
    .filter(
      (action) =>
        isCaseAct(action.task) &&
        operationTask(action.task).subject === subject &&
        action.blocked === null &&
        (affordance === undefined ||
          action.task !== affordance.task ||
          sameCaseAction(affordance, action)),
    )
    .map((action) => action.task);
};
export const OperationEditor = (props: OperationEditorProps) => {
  const { model, navigation, commit } = useCaseOperation(props);
  const requester = useRequesterContext();
  const receipt = model.receipt === null ? null : linkedCaseReceipt(model.receipt);
  const publish = useEffectEvent((value: NonNullable<typeof model.currentCase>) => {
    if (value !== props.observedCase) {
      props.onCaseObserved?.(value);
    }
  });
  const { current: initialCase } = props;
  const observed = model.currentCase;
  useEffect(() => {
    if (observed !== null && observed !== initialCase) {
      publish(observed);
    }
  }, [observed, initialCase]);
  if (props.disclosureAvailable !== false && receipt !== null) {
    return (
      <AcceptedOperation
        definition={props.definition}
        receipt={receipt}
        message={model.notice}
        onCommitted={commit}
      />
    );
  }
  const current = model.editorCase;
  const offered = caseOffers(props, observed, requester);
  return (
    <>
      <OperationDiscard model={model} onClose={navigation.close} />
      <OperationPanel
        model={model}
        current={current}
        offered={offered}
        entryFacts={props.entryFacts}
        disclosureAvailable={props.disclosureAvailable !== false}
        onClose={navigation.close}
      />
    </>
  );
};
