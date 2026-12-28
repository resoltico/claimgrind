import { createContext } from "react";
import type { DateEntryDrafts } from "../operation/dateEntryDraft";
import {
  isFormCollection,
  isLocalizedAmount,
  type FormValue,
  type FormValues,
} from "../protocol/forms";
import type { OwnerScope, PrincipalScope } from "../protocol/ownerScope";
import type { ChangeFate } from "../protocol/delivery";

export type AuthoredDraft = Readonly<{
  owner: OwnerScope;
  key: string;
  values: FormValues;
  omitted: ReadonlyArray<string>;
  dates: DateEntryDrafts;
  /** The change that carries this text, once there is one. */
  operationId?: string | undefined;
}>;

const sameAccount = (prior: PrincipalScope, current: PrincipalScope) =>
  prior.serviceOrigin === current.serviceOrigin &&
  prior.installationId === current.installationId &&
  prior.actorId === current.actorId;

const authoredText = (value: FormValue): string[] => {
  if (typeof value === "string") {
    return value === "" ? [] : [value];
  }
  if (isLocalizedAmount(value)) {
    return value.text === "" ? [] : [value.text];
  }
  if (isFormCollection(value)) {
    return value.rows.flatMap((row) => Object.values(row.values).flatMap(authoredText));
  }
  return [];
};

export class SessionDraft {
  /** What the forms of this session hold, each under its own key. */
  private readonly open = new Map<string, AuthoredDraft>();
  /** What forms held that the person left while their change was on its way. */
  private leaving: ReadonlyArray<AuthoredDraft> = [];
  /** What earlier sessions of the same person left, until a form takes it back. */
  private kept: ReadonlyArray<AuthoredDraft> = [];
  /** Kept drafts that a form has read. Its next record shows that it holds the text. */
  private readonly resumed = new WeakSet<AuthoredDraft>();
  private readonly fates = new Map<string, ChangeFate>();
  private readonly listeners = new Set<() => void>();

  private keep(drafts: ReadonlyArray<AuthoredDraft>) {
    this.kept = drafts;
    for (const listener of this.listeners) {
      listener();
    }
  }

  private fateOf({ operationId }: AuthoredDraft) {
    return operationId === undefined ? undefined : this.fates.get(operationId);
  }

  subscribe = (listener: () => void) => {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  };

  suspend = (epoch: number) => {
    const ended = [...this.leaving, ...this.open.values()].filter(
      (draft) => draft.owner.sessionEpoch === epoch && this.fateOf(draft) !== "RECORDED",
    );
    this.open.clear();
    this.leaving = [];
    if (ended.length > 0) {
      this.keep([...this.kept, ...ended]);
    }
  };

  /** What became of a change, before or after the session ended. */
  learn = (operationId: string, fate: ChangeFate) => {
    this.fates.set(operationId, fate);
    const carries = (draft: AuthoredDraft) => draft.operationId === operationId;
    // Text that is recorded needs no keeping. An open form shows what became of it.
    if (fate === "RECORDED" && this.leaving.some(carries)) {
      this.leaving = this.leaving.filter((draft) => !carries(draft));
    }
    if (fate === "RECORDED" && this.kept.some(carries)) {
      this.keep(this.kept.filter((draft) => !carries(draft)));
    }
  };

  /** The person left the form. Only a change that is on its way still needs its text. */
  release = (key: string) => {
    const draft = this.open.get(key);
    this.open.delete(key);
    if (draft !== undefined && this.fateOf(draft) === "SENT") {
      this.leaving = [...this.leaving, draft];
    }
  };

  clear = () => {
    this.open.clear();
    this.leaving = [];
    this.fates.clear();
    this.keep([]);
  };

  discardKept = () => {
    this.keep([]);
  };

  admit = (owner: PrincipalScope) => {
    const held = [...this.open.values(), ...this.leaving, ...this.kept];
    if (held.some((draft) => !sameAccount(draft.owner, owner))) {
      this.clear();
    }
  };

  record = (draft: AuthoredDraft) => {
    this.admit(draft.owner);
    // The form that opened again for the same entry has taken the kept text back.
    const takenBack = this.kept.find(
      (kept) =>
        this.resumed.has(kept) &&
        kept.key === draft.key &&
        kept.owner.sessionEpoch !== draft.owner.sessionEpoch,
    );
    if (takenBack !== undefined) {
      this.keep(this.kept.filter((kept) => kept !== takenBack));
    }
    if (
      Object.keys(draft.values).length > 0 ||
      draft.omitted.length > 0 ||
      Object.keys(draft.dates).length > 0
    ) {
      this.open.set(draft.key, draft);
    } else {
      this.open.delete(draft.key);
    }
  };

  /** The latest text of this form that no change on its way carries. */
  resume = (owner: OwnerScope, key: string) => {
    this.admit(owner);
    const draft = this.kept
      .filter(
        (kept) =>
          kept.key === key &&
          this.fateOf(kept) !== "SENT" &&
          kept.owner.sessionEpoch !== owner.sessionEpoch,
      )
      .at(-1);
    if (draft === undefined) {
      return null;
    }
    this.resumed.add(draft);
    return draft;
  };

  /** The same list until it changes. It says that there is text, not whose or what it is. */
  keptDrafts = () => this.kept;
}

/** The text of kept drafts, for the person who wrote it and for nobody else. */
export const keptText = (
  drafts: ReadonlyArray<AuthoredDraft>,
  owner: PrincipalScope,
): ReadonlyArray<string> => [
  ...new Set(
    drafts
      .filter((draft) => sameAccount(draft.owner, owner))
      .flatMap(({ values }) => Object.values(values).flatMap(authoredText)),
  ),
];

export const SessionDraftContext = createContext<SessionDraft | null>(null);
