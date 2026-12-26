import type { Screen } from "@contracts/client";
import type { RecoveryReply } from "./recoveryLookup";
import { resultNotice } from "../api/service";
import { elapsedSince, privateDisplayLifetimeMs, type ClockReading } from "../hooks/displayLease";
import { changeConsequence } from "../protocol/delivery";
import type { Notice } from "../protocol/notices";
import type { RecoveryRecord } from "../protocol/recoveryJournal";
import { caseLinkId } from "../routing/coreLinks";

/** When the facts of an answer were asked for, and in which display generation. */
type Disclosed = {
  generation: number;
  /** Null once the facts left. That the change was recorded or not is no private fact and stays. */
  sent: ClockReading | null;
  /** Whether the operation may be asked about again. After a refusal only the person asks. */
  renews: boolean;
};
export type RecoveryFinalAnswer = Disclosed & {
  record: RecoveryRecord;
  outcome:
    | { kind: "RECORDED"; view: Screen | null; timeZone: string; caseId: string | null }
    | { kind: "NOT_RECORDED"; view: Screen | null };
  cleanup: Notice | null;
};
export type PendingAnswer = Disclosed & { view: Screen | null };
/** Why the last question about an attempt brought no answer, and when it was asked. */
type AttemptFailure = { notice: Notice; sent: ClockReading };
export type RecoveryAnswers = {
  failures: Readonly<Record<string, AttemptFailure>>;
  finals: Readonly<Record<string, RecoveryFinalAnswer>>;
  presentations: Readonly<Record<string, PendingAnswer>>;
};

const mapValues = <Value, Result>(
  values: Readonly<Record<string, Value>>,
  change: (value: Value) => Result,
): Record<string, Result> =>
  Object.fromEntries(Object.entries(values).map(([id, value]) => [id, change(value)]));

export const withoutAttempt = <Value>(
  values: Readonly<Record<string, Value>>,
  attemptId: string,
): Record<string, Value> =>
  Object.fromEntries(Object.entries(values).filter(([id]) => id !== attemptId));

export const finalWithoutFacts = (answer: RecoveryFinalAnswer): RecoveryFinalAnswer => ({
  ...answer,
  sent: null,
  outcome:
    answer.outcome.kind === "RECORDED"
      ? { ...answer.outcome, view: null, caseId: null }
      : { ...answer.outcome, view: null },
});

/** Keeps what became of each change, and the facts only of the answers that may still show them. */
export const disclosedAnswers = <Answers extends RecoveryAnswers>(
  answers: Answers,
  admits: (answer: Disclosed) => boolean,
): Answers => ({
  ...answers,
  finals: mapValues(answers.finals, (answer) =>
    admits(answer) ? answer : finalWithoutFacts(answer),
  ),
  presentations: mapValues(answers.presentations, (answer) =>
    admits(answer) ? answer : { ...answer, sent: null, view: null },
  ),
});

export const withinLifetime = ({ sent }: Disclosed, now: ClockReading): boolean =>
  sent !== null && elapsedSince(sent, now) < privateDisplayLifetimeMs;

export const askedAt = ({ finals, presentations }: RecoveryAnswers): ReadonlyArray<ClockReading> =>
  [...Object.values(finals), ...Object.values(presentations)].flatMap(({ sent }) =>
    sent === null ? [] : [sent],
  );

/** For each attempt that may be asked about again: when its facts were asked for, null without. */
export const renewableAnswers = ({
  finals,
  presentations,
}: RecoveryAnswers): Readonly<Record<string, ClockReading | null>> =>
  Object.fromEntries(
    [...Object.entries(presentations), ...Object.entries(finals)].flatMap(([id, answer]) =>
      answer.renews ? [[id, answer.sent]] : [],
    ),
  );

type AttemptFeedback =
  | { kind: "pending"; view: Screen }
  | { kind: "notice"; notice: Notice }
  | { kind: "final"; outcome: RecoveryFinalAnswer["outcome"]; renews: boolean };

export const attemptFeedback = (result: RecoveryReply): AttemptFeedback => {
  if (result.kind !== "outcome") {
    return { kind: "notice", notice: resultNotice(result) };
  }
  const { outcome } = result.value;
  if (outcome.kind === "PENDING") {
    return { kind: "pending", view: outcome.document.screen };
  }
  if (outcome.kind === "ACCEPTED" && changeConsequence(result).settlesRecovery) {
    const { byRequester, document } = outcome;
    if (document.basis.kind !== "SNAPSHOT") {
      return { kind: "notice", notice: { kind: "local", reason: "incomplete" } };
    }
    return byRequester
      ? {
          kind: "final",
          renews: true,
          outcome: {
            kind: "RECORDED",
            view: document.screen,
            timeZone: document.basis.observation.timeZone,
            caseId:
              document.links.flatMap((named) =>
                named.rel === "OPEN_CASE" && caseLinkId(named.link) !== undefined
                  ? [caseLinkId(named.link)!]
                  : [],
              )[0] ?? null,
          },
        }
      : { kind: "final", renews: false, outcome: { kind: "NOT_RECORDED", view: null } };
  }
  if (outcome.kind === "NOT_ACCEPTED" && changeConsequence(result).settlesRecovery) {
    return {
      kind: "final",
      renews: true,
      outcome: { kind: "NOT_RECORDED", view: outcome.document.screen },
    };
  }
  return { kind: "notice", notice: resultNotice(result) };
};

/** Nothing is left to ask about. After a refusal, the person may ask again. */
export const isSettled = (answer: RecoveryFinalAnswer | undefined): boolean =>
  answer !== undefined &&
  answer.cleanup === null &&
  (answer.renews || answer.outcome.kind === "NOT_RECORDED");

type AttemptReply = {
  generation: number;
  sent: ClockReading;
  /** Whether its facts may still be shown. */
  disclosed: boolean;
  refused: boolean;
  feedback: AttemptFeedback;
};

const withoutFailure = <Answers extends RecoveryAnswers>(
  known: Answers,
  attemptId: string,
): Answers => ({ ...known, failures: withoutAttempt(known.failures, attemptId) });

const withFailure = <Answers extends RecoveryAnswers>(
  known: Answers,
  attemptId: string,
  failure: AttemptFailure,
): Answers => ({
  ...known,
  failures: { ...known.failures, [attemptId]: failure },
  presentations: withoutAttempt(known.presentations, attemptId),
});

const withRefusal = <Answers extends RecoveryAnswers>(
  known: Answers,
  attemptId: string,
  failure: AttemptFailure,
): Answers => {
  const final = known.finals[attemptId];
  const refused = withFailure(known, attemptId, failure);
  return final === undefined
    ? refused
    : {
        ...refused,
        finals: { ...known.finals, [attemptId]: { ...finalWithoutFacts(final), renews: false } },
      };
};

const withFinal = <Answers extends RecoveryAnswers>(
  known: Answers,
  answer: RecoveryFinalAnswer,
  keepsKnown: boolean,
): Answers => {
  const { attemptId } = answer.record;
  const final = known.finals[attemptId];
  const shown =
    keepsKnown && final !== undefined ? final : { ...answer, cleanup: final?.cleanup ?? null };
  const settled = {
    ...known,
    finals: { ...known.finals, [attemptId]: shown },
    presentations: withoutAttempt(known.presentations, attemptId),
  };
  // The reason of a refusal stays with a card that the refusal took the facts from.
  return isSettled({ ...shown, cleanup: null }) ? withoutFailure(settled, attemptId) : settled;
};

const askedBefore = (sent: ClockReading, known: { sent: ClockReading | null } | undefined) => {
  const latest = known?.sent ?? null;
  return latest !== null && sent.monotonic < latest.monotonic;
};

/**
 * The one rule for which answer about an attempt counts, because two questions about it may be under
 * way at once and answer in either order. A final answer is never replaced by a pending one or a
 * failure. Otherwise the answer that was asked for later counts. A refusal always takes the facts.
 * What is known about other attempts stays as it is.
 */
export const withReply = <Answers extends RecoveryAnswers>(
  known: Answers,
  record: RecoveryRecord,
  { generation, sent, disclosed, refused, feedback }: AttemptReply,
): Answers => {
  const { attemptId } = record;
  const final = known.finals[attemptId];
  const superseded = askedBefore(sent, final ?? known.presentations[attemptId]);
  if (feedback.kind === "final") {
    const { outcome, renews } = feedback;
    const answer = { record, generation, sent, renews, outcome, cleanup: null };
    return disclosed
      ? withFinal(known, answer, superseded)
      : withFinal(known, finalWithoutFacts(answer), true);
  }
  if (refused && feedback.kind === "notice") {
    return withRefusal(known, attemptId, { notice: feedback.notice, sent });
  }
  if (superseded || askedBefore(sent, known.failures[attemptId])) {
    return known;
  }
  if (feedback.kind === "notice") {
    return isSettled(final)
      ? known
      : withFailure(known, attemptId, { notice: feedback.notice, sent });
  }
  const answer = { generation, sent, renews: true, view: feedback.view };
  return final === undefined
    ? {
        ...withoutFailure(known, attemptId),
        presentations: { ...known.presentations, [attemptId]: answer },
      }
    : known;
};

/** A failure leaves with its attempt. */
export const withKnownFailures = <Answers extends RecoveryAnswers>(
  known: Answers,
  operations: ReadonlyArray<RecoveryRecord>,
): Answers => {
  const attempts = new Set([
    ...operations.map(({ attemptId }) => attemptId),
    ...Object.keys(known.finals),
  ]);
  return {
    ...known,
    failures: Object.fromEntries(
      Object.entries(known.failures).filter(([attemptId]) => attempts.has(attemptId)),
    ),
  };
};
