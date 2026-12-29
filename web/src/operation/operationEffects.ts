import { recommendedActions, replyKinds, unwitnessedRetryAfterSeconds } from "@contracts/client";
import { recoveryLookup, type RecoveryReply } from "../recovery/recoveryLookup";
import {
  apiEndpoints,
  service,
  requestEndpoint,
  isCurrentCase,
  resultNotice,
  type ApiResult,
  type ServiceResponse,
} from "../api/service";
import { isDisclosureRefused } from "../api/outcomes";
import { reportChange } from "../session/sessionLoss";
import type { Asked } from "../hooks/endpointCache";
import type { OwnSend } from "../recovery/ownSends";
import type {
  DirectAction,
  OperationAction,
  EffectIdentity,
  LocalSource,
  OperationEffect,
  Renewal,
} from "./operationTypes";
import { changeConsequence, changeFate } from "../protocol/delivery";
import {
  journalBeforeSend,
  recoveryRecordFormat,
  sameRecoveryScope,
  type RecoveryScope,
  type RecoveryRecord,
  type RecoveryJournal,
} from "../protocol/recoveryJournal";
import { readConflict } from "./readConflict";
import { operationTask } from "../protocol/taskCatalog";
import { obtainApproval } from "./approval";

type Reply = ApiResult<
  | ServiceResponse<typeof apiEndpoints.operationExecute>
  | ServiceResponse<typeof apiEndpoints.operationPreview>
>;
const completionNotice = (result: Reply, recoveryOnly: boolean) => {
  const notice = resultNotice(result);
  return recoveryOnly && notice.kind === "local" && notice.reason === "outcomeUnknown"
    ? ({ kind: "local", reason: "outcomeCheckRequired" } as const)
    : notice;
};
const completion = (
  effect: Extract<
    OperationEffect,
    {
      kind: "PREVIEW" | "EXECUTE";
    }
  >,
  result: Reply,
  consequence = changeConsequence(result),
  canResend = true,
): Extract<DirectAction, { type: "RECORD" | "REVIEW" | "REFUSE" }> => {
  if (result.kind === "outcome") {
    const { outcome } = result.value;
    if (consequence.settlement === "RECORDED") {
      return {
        type: "RECORD",
        receipt: "document" in outcome ? outcome.document : null,
        identity: effect.identity,
      };
    }
    if (outcome.kind === replyKinds.REVIEWED) {
      return {
        type: "REVIEW",
        review: outcome.review,
        identity: effect.identity,
      };
    }
  }
  const uncertain = effect.kind === "EXECUTE" && consequence.mayHaveRecorded;
  const recoveryOnly = uncertain && !(consequence.canResendExact && canResend);
  return {
    type: "REFUSE",
    identity: effect.identity,
    notice: completionNotice(result, recoveryOnly),
    target: null,
    rejection:
      result.kind === "outcome" && result.value.outcome.kind === replyKinds.REJECTED
        ? result.value.outcome.rejection
        : undefined,
    uncertain,
    recoveryOnly,
    disclosure: isDisclosureRefused(result),
  };
};
const lookupAction = (
  identity: OperationEffect["identity"],
  result: RecoveryReply,
): DirectAction => {
  if (result.kind === "outcome") {
    if (result.value.outcome.kind === replyKinds.ACCEPTED && !result.value.outcome.byRequester) {
      return {
        type: "RECORD_ABSENT",
        identity,
      };
    }
    if (result.value.outcome.kind === replyKinds.ACCEPTED) {
      return {
        type: "RECORD",
        identity,
        receipt: result.value.outcome.document,
      };
    }
    if (result.value.outcome.kind === replyKinds.PENDING) {
      return {
        type: "OPERATION_PENDING",
        identity,
        screen: result.value.outcome.document.screen,
      };
    }
    if (result.value.outcome.kind === replyKinds.NOT_ACCEPTED) {
      return {
        type: "RECORD_ABSENT",
        identity,
      };
    }
  }
  const disclosure = isDisclosureRefused(result);
  return {
    type: "REFUSE",
    identity,
    notice: resultNotice(result),
    target: null,
    uncertain: true,
    recoveryOnly: disclosure,
    disclosure,
  };
};
const ownedNetworkRead = async <T>(
  identity: OperationEffect["identity"],
  reads: Map<string, AbortController>,
  read: (signal: AbortSignal) => Promise<T>,
): Promise<T> => {
  const controller = new AbortController();
  reads.set(identity.id, controller);
  try {
    return await read(controller.signal);
  } finally {
    reads.delete(identity.id);
  }
};
const settleAttempt = async (
  journal: RecoveryJournal,
  attempts: Map<string, RecoveryRecord>,
  owned: RecoveryRecord,
  terminalHandoff = false,
): Promise<boolean> => {
  try {
    await (terminalHandoff
      ? (journal.confirm?.(owned) ?? journal.remove(owned))
      : journal.remove(owned));
  } catch {
    return false;
  }
  if (attempts.get(owned.operationId) === owned) {
    attempts.delete(owned.operationId);
  }
  return true;
};
type AnsweredEffect = Pick<Extract<OperationAction, { type: "ANSWERED" }>, "answer" | "credential">;
const checkOwnedStatus = async (
  effect: Extract<
    OperationEffect,
    {
      kind: "CHECK_OPERATION";
    }
  >,
  scope: RecoveryScope,
  attempts: Map<string, RecoveryRecord>,
  journal: RecoveryJournal,
  current: () => boolean,
  reads: Map<string, AbortController>,
  asking: () => Asked,
): Promise<AnsweredEffect> => {
  const owned = attempts.get(effect.source.prepared.input.operationId);
  const stillCurrent = () => current() && owned !== undefined && sameRecoveryScope(scope, owned);
  if (owned === undefined || !stillCurrent()) {
    return {
      credential: asking(),
      answer: {
        type: "REFUSE",
        identity: effect.identity,
        notice: { kind: "local", reason: "recoveryUnavailable" },
        target: null,
        uncertain: true,
        disclosure: false,
      },
    };
  }
  // A passive read uses the existing attempt; it never publishes another journal write.
  const { identity } = effect;
  if (identity.owner === null) {
    throw new Error("Operation recovery requires an owned identity");
  }
  const { sessionEpoch } = identity.owner;
  const { reply, asked } =
    effect.answered ??
    (await ownedNetworkRead(identity, reads, (signal) =>
      recoveryLookup(owned, identity.credential, sessionEpoch, signal, { asking }),
    ));
  if (stillCurrent() && changeConsequence(reply).settlesRecovery) {
    await settleAttempt(journal, attempts, owned, true);
  }
  return { answer: lookupAction(identity, reply), credential: asked ?? asking() };
};
const readCaseDisclosure = async (
  effect: Extract<
    OperationEffect,
    {
      kind: "READ_CASE";
    }
  >,
  reads: Map<string, AbortController>,
): Promise<DirectAction> => {
  const controller = new AbortController();
  reads.set(effect.identity.id, controller);
  try {
    const result = await requestEndpoint(
      apiEndpoints.caseGet,
      effect.identity.credential,
      {
        target: {
          kind: "ID",
          caseId: effect.caseId,
        },
      },
      controller.signal,
    );
    if (result.kind === "outcome" && result.value.outcome.kind === replyKinds.SUCCEEDED) {
      const value = result.value.outcome.document;
      if (isCurrentCase(value)) {
        return {
          type: "DISCLOSED",
          identity: effect.identity,
          value,
        };
      }
      if (
        value.subject.kind === "CASE" &&
        value.subject.caseId === effect.caseId &&
        value.disclosure === "ERASED"
      ) {
        return {
          type: "DISCLOSURE_READ_FAILED",
          identity: effect.identity,
          notice: { kind: "local", reason: "resourceUnavailable" },
          refused: true,
        };
      }
      return {
        type: "DISCLOSURE_READ_FAILED",
        identity: effect.identity,
        notice: {
          kind: "local",
          reason: "incomplete",
        },
        refused: false,
      };
    }
    return {
      type: "DISCLOSURE_READ_FAILED",
      identity: effect.identity,
      notice: resultNotice(result),
      refused: isDisclosureRefused(result),
    };
  } finally {
    reads.delete(effect.identity.id);
  }
};
type DisclosureEffect = Extract<
  OperationEffect,
  {
    kind: "READ_CASE" | "READ_CONFLICT";
  }
>;
const isDisclosureEffect = (effect: OperationEffect): effect is DisclosureEffect =>
  effect.kind === "READ_CASE" || effect.kind === "READ_CONFLICT";
const readDisclosure = (effect: DisclosureEffect, reads: Map<string, AbortController>) =>
  effect.kind === "READ_CONFLICT"
    ? ownedNetworkRead(
        effect.identity,
        reads,
        async (signal) => (await readConflict(effect, signal)).answer,
      )
    : readCaseDisclosure(effect, reads);
/** Asks for the review on screen again, under the same operation ID. */
export const previewAgain = async (
  source: LocalSource,
  identity: EffectIdentity,
  signal: AbortSignal,
): Promise<Renewal> => {
  const reply = await service.preview(source.prepared, identity.credential, signal);
  const answer = completion({ kind: "PREVIEW", identity, source }, reply);
  const unanswered =
    answer.type === "REFUSE" && answer.rejection === undefined && !answer.disclosure;
  return { answer, failure: unanswered ? reply : null };
};
type ExecuteEffect = Extract<
  OperationEffect,
  {
    kind: "EXECUTE";
  }
>;
type AttemptContext = {
  journal: RecoveryJournal;
  scope: RecoveryScope;
  attempts: Map<string, RecoveryRecord>;
  current: () => boolean;
  handoff: () => void;
  beginSend: (attemptId: string) => OwnSend;
  upload: File | undefined;
  transfers: Map<string, AbortController>;
};
const sendOwnedAttempt = async (
  effect: ExecuteEffect,
  context: AttemptContext,
  owned: RecoveryRecord,
  sending: OwnSend,
): Promise<DirectAction> => {
  const { journal, scope, current } = context;
  const executing = effect;
  const stillCurrent = () => current() && sameRecoveryScope(scope, owned);
  const { upload } = context;
  const signal =
    upload === undefined ? undefined : context.transfers.get(effect.identity.id)?.signal;
  const prepared = await journalBeforeSend(
    journal,
    owned,
    () => stillCurrent() && signal?.aborted !== true,
    async (publication) => {
      context.handoff();
      if (upload !== undefined && signal === undefined) {
        throw new Error("Attachment upload requires an owned cancellation signal.");
      }
      const deliver = () =>
        upload !== undefined && signal !== undefined
          ? service.uploadAttachment(
              executing.source.prepared,
              upload,
              effect.identity.credential,
              scope.installationId,
              signal,
            )
          : service.execute(
              executing.source.prepared,
              effect.identity.credential,
              scope.installationId,
            );
      const { operationId } = executing.source.prepared.input;
      const send = async (order: "first" | "repeated") => {
        reportChange(operationId, "SENT");
        const reply = await deliver();
        const fate = changeFate(reply, order);
        if (fate !== null) {
          reportChange(operationId, fate);
        }
        return reply;
      };
      const active = () => stillCurrent() && signal?.aborted !== true;
      let reply = await send(publication === "inserted" ? "first" : "repeated");
      // The same request confirms a change the recovery witness has not yet anchored.
      if (changeConsequence(reply).settlement === "UNWITNESSED" && active()) {
        await new Promise<void>((resolve) => {
          setTimeout(resolve, unwitnessedRetryAfterSeconds * 1000);
        });
        if (active()) {
          // A resend that does not settle the operation, such as a refusal before writing,
          // must not replace the reply that says the change was recorded.
          const resent = await send("repeated");
          if (changeConsequence(resent).settlesRecovery) {
            reply = resent;
          }
        }
      }
      const consequence = changeConsequence(reply);
      return {
        action: completion(executing, reply, consequence, upload === undefined),
        consequence,
      };
    },
    () => stillCurrent() && signal?.aborted === true,
  );
  if (prepared.kind === "notSent") {
    return {
      type: "REFUSE",
      identity: effect.identity,
      notice: {
        kind: "local",
        reason: prepared.reason === "storage" ? "recoveryUnavailable" : "cancelled",
      },
      target: null,
      uncertain: false,
      disclosure: false,
    };
  }
  const { action, consequence } = prepared.value;
  const keep =
    prepared.publication === "inserted"
      ? consequence.keepFreshRecovery
      : consequence.keepPriorRecovery;
  // A page that left shows nothing. The entry that it leaves has recovery report the result.
  if (!keep && (await settleAttempt(journal, context.attempts, owned, !sending.held()))) {
    sending.settle();
  }
  return action;
};
const executeOwnedAttempt = async (
  effect: ExecuteEffect,
  context: AttemptContext,
): Promise<DirectAction> => {
  const { operationId, task } = effect.source.prepared.input;
  if (!context.current()) {
    return {
      type: "REFUSE",
      identity: effect.identity,
      notice: {
        kind: "local",
        reason: "cancelled",
      },
      target: null,
      uncertain: false,
      disclosure: false,
    };
  }
  let record = context.attempts.get(operationId);
  if (record === undefined) {
    record = {
      ...context.scope,
      format: recoveryRecordFormat,
      attemptId: effect.identity.id,
      operationId,
      subject: operationTask(task).subject,
      act: task,
    };
    context.attempts.set(operationId, record);
  }
  const sending = context.beginSend(record.attemptId);
  try {
    await sending.claimed;
    return await sendOwnedAttempt(effect, context, record, sending);
  } finally {
    sending.handOver();
  }
};
type NetworkEffect = Exclude<OperationEffect, { kind: "RECORDED" | "DISCLOSURE_REFUSED" }>;
type EffectContext = Omit<AttemptContext, "journal" | "scope"> & {
  journal: RecoveryJournal | undefined;
  scope: RecoveryScope | undefined;
  reads: Map<string, AbortController>;
  asking: () => Asked;
  /** The person can approve the request in another window from now on. */
  approving: (location: string) => void;
};

const withoutRecovery = ({ identity }: NetworkEffect): DirectAction => ({
  type: "REFUSE",
  identity,
  notice: { kind: "local", reason: "recoveryUnavailable" },
  target: null,
  uncertain: false,
  disclosure: false,
});

/** Whether the server would record the request if the person approved it. */
const requiresApproval = (answer: DirectAction): boolean =>
  answer.type === "REFUSE" &&
  answer.rejection !== undefined &&
  recommendedActions[answer.rejection.advice.action].requestsApproval;

const sendEffect = async (
  effect: Exclude<NetworkEffect, { kind: "CHECK_OPERATION" }>,
  context: EffectContext,
): Promise<AnsweredEffect> => {
  const { journal, scope, reads, approving, asking } = context;
  const credential = asking();
  if (isDisclosureEffect(effect)) {
    return { answer: await readDisclosure(effect, reads), credential };
  }
  if (effect.kind === "PREVIEW") {
    const answer = await ownedNetworkRead(effect.identity, reads, async (signal) =>
      completion(
        effect,
        await service.preview(effect.source.prepared, effect.identity.credential, signal),
      ),
    );
    return { answer, credential };
  }
  if (scope === undefined || journal === undefined) {
    return { answer: withoutRecovery(effect), credential };
  }
  const send = async (): Promise<AnsweredEffect> => {
    // An approval can take longer than an answer may be shown.
    const sending = asking();
    const answer = await executeOwnedAttempt(effect, { ...context, scope, journal });
    return { answer, credential: sending };
  };
  if (effect.sentBefore) {
    // It may be recorded, or its ID too old by now. Neither needs the person to sign in.
    const answered = await send();
    if (!requiresApproval(answered.answer)) {
      return answered;
    }
  } else if (!operationTask(effect.source.prepared.input.task).requiresApproval) {
    return send();
  }
  const { identity, source } = effect;
  const missed = await ownedNetworkRead(identity, reads, (signal) =>
    obtainApproval(
      { kind: "CHANGE", submission: source.prepared.input },
      identity.credential,
      signal,
      approving,
    ),
  );
  return missed === null
    ? send()
    : {
        answer: {
          type: "REFUSE",
          identity,
          notice: missed,
          target: null,
          uncertain: false,
          disclosure: false,
        },
        credential,
      };
};

/** The answer, and the moment its facts count from. */
export const runOperationEffect = (
  effect: NetworkEffect,
  context: EffectContext,
): Promise<AnsweredEffect> => {
  if (effect.kind !== "CHECK_OPERATION") {
    return sendEffect(effect, context);
  }
  const { journal, scope, attempts, current, reads, asking } = context;
  return scope === undefined || journal === undefined
    ? Promise.resolve({ answer: withoutRecovery(effect), credential: asking() })
    : checkOwnedStatus(effect, scope, attempts, journal, current, reads, asking);
};
