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
export type RecoveryAnswers = {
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

type Known = RecoveryAnswers & { notice: Notice | null };

const withRefusal = <Answers extends Known>(
  known: Answers,
  attemptId: string,
  notice: Notice,
): Answers => {
  const final = known.finals[attemptId];
  return {
    ...known,
    notice,
    finals:
      final === undefined
        ? known.finals
        : { ...known.finals, [attemptId]: { ...finalWithoutFacts(final), renews: false } },
    presentations: withoutAttempt(known.presentations, attemptId),
  };
};

const withFinal = <Answers extends Known>(
  known: Answers,
  answer: RecoveryFinalAnswer,
  keepsKnown: boolean,
): Answers => {
  const { attemptId } = answer.record;
  const final = known.finals[attemptId];
  return {
    ...known,
    notice: null,
    finals: {
      ...known.finals,
      [attemptId]:
        keepsKnown && final !== undefined ? final : { ...answer, cleanup: final?.cleanup ?? null },
    },
    presentations: withoutAttempt(known.presentations, attemptId),
  };
};

const askedBefore = (sent: ClockReading, known: Disclosed | undefined): boolean => {
  const latest = known?.sent ?? null;
  return latest !== null && sent.monotonic < latest.monotonic;
};

/**
 * The one rule for which answer about an attempt counts, because two questions about it may be under
 * way at once and answer in either order. A final answer is never replaced by a pending one or a
 * failure. Otherwise the answer that was asked for later counts. A refusal always takes the facts.
 */
export const withReply = <Answers extends Known>(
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
    return withRefusal(known, attemptId, feedback.notice);
  }
  if (superseded || (feedback.kind === "pending" ? final !== undefined : isSettled(final))) {
    return known;
  }
  const others = withoutAttempt(known.presentations, attemptId);
  if (feedback.kind === "notice") {
    return { ...known, notice: feedback.notice, presentations: others };
  }
  const answer = { generation, sent, renews: true, view: feedback.view };
  return { ...known, notice: null, presentations: { ...others, [attemptId]: answer } };
};
