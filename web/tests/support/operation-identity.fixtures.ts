import { testWorkspaceIdentity } from "./presentation-test-support";
const owner = {
  serviceOrigin: location.origin,
  installationId: testWorkspaceIdentity.installationId,
  actorId: testWorkspaceIdentity.actorId,
  sessionEpoch: 0,
};
import {
  type OperationState,
  type EffectIdentity,
  operationReducer,
  type OperationAction,
} from "../../src/operation/operationState";
import type { AnswerCredential, DirectAction } from "../../src/operation/operationTypes";

import { valuesFor, preparedFor, current } from "./operation-form.fixtures";
import { closeReview } from "./operation-documents.fixtures";
export { secondId } from "./operation-form.fixtures";
export const effect = (id = "preview"): EffectIdentity => ({
  owner,
  id,
  contextGeneration: 0,
  credential: "token",
  target: "CASE:CC-3PBY-1JRP-Z70W-2VXH-71",
});
export const initial = (): OperationState => {
  const context = {
    generation: 0,
    owner,
    epoch: 0,
    credential: "token",
    target: "CASE:CC-3PBY-1JRP-Z70W-2VXH-71",
  };
  return {
    outbox: [],
    draft: {
      owner,
      entry: {
        subject: "CASE",
        kind: "case.close",
      },
      target: "CASE:CC-3PBY-1JRP-Z70W-2VXH-71",
      binding: {
        kind: "CASE",
        target: {
          kind: "REFERENCE",
          caseReference: "CC-3PBY-1JRP-Z70W-2VXH-71",
        },
        expectedRevision: 4,
      },
      dateEntries: {},
      values: valuesFor(),
      entered: new Set<string>(),
      baseline: valuesFor(),
      generation: 0,
      pendingDiscard: null,
      affordance: null,
      caseBasis: null,
      openedAt: null,
      released: null,
      withdrawn: false,
    },
    disclosed: {
      review: null,
      receipt: null,
      replied: null,
      context,
      caseObservation: current,
      rejection: null,
      read: null,
      conflict: null,
      refused: false,
      revision: 0,
      readNotice: null,
      notice: null,
      fieldErrors: {},
    },
    delivery: {
      notice: null,
      owner,
      credential: "token",
      phase: {
        kind: "EDITING",
        exposed: null,
      },
    },
  };
};
/** A reply as useOperation passes it on. The time and mask of its request matter only to the lease. */
export const answered = (
  answer: DirectAction,
  credential: AnswerCredential = { sent: { monotonic: 0, wall: 0 }, display: 0 },
): OperationAction => ({ type: "ANSWERED", answer, credential });
export const begin = (state = initial()) =>
  operationReducer(state, {
    type: "PREVIEW",
    painted: true,
    source: {
      prepared: preparedFor(),
      submittedRows: {},
    },
    identity: effect(),
    generation: state.draft.generation,
  });
export const refused = (state = begin()) =>
  operationReducer(state, {
    type: "REFUSE",
    notice: {
      kind: "local",
      reason: "unreachable",
    },
    target: null,
    uncertain: false,
    disclosure: false,
  });
export const reviewed = () =>
  operationReducer(
    operationReducer(
      begin(),
      answered({ type: "REVIEW", review: closeReview, identity: effect() }),
    ),
    {
      type: "CONFIRM",
      value: true,
      painted: true,
    },
  );
