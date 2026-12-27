import { createContext } from "react";
import type { DateEntryDrafts } from "../operation/dateEntryDraft";
import {
  isFormCollection,
  isLocalizedAmount,
  type FormValue,
  type FormValues,
} from "../protocol/forms";
import type { OwnerScope, PrincipalScope } from "../protocol/ownerScope";

export type AuthoredDraft = Readonly<{
  owner: OwnerScope;
  key: string;
  values: FormValues;
  omitted: ReadonlyArray<string>;
  dates: DateEntryDrafts;
  restorable: boolean;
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
  private current: AuthoredDraft | null = null;
  /** What earlier sessions of the same person left, until a form takes it back. */
  private kept: ReadonlyArray<AuthoredDraft> = [];
  private readonly listeners = new Set<() => void>();

  private keep(drafts: ReadonlyArray<AuthoredDraft>) {
    this.kept = drafts;
    for (const listener of this.listeners) {
      listener();
    }
  }

  subscribe = (listener: () => void) => {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  };

  suspend = (epoch: number, refusedOperation?: string) => {
    const draft = this.current;
    this.current = null;
    const kept =
      draft?.owner.sessionEpoch === epoch
        ? [...this.kept.filter(({ key }) => key !== draft.key), draft]
        : this.kept;
    // The server refused this one before it did anything, so its form may take the text back.
    const unsent = kept.find(
      ({ operationId }) => operationId !== undefined && operationId === refusedOperation,
    );
    this.keep(
      unsent === undefined
        ? kept
        : [...kept.filter((entry) => entry !== unsent), { ...unsent, restorable: true }],
    );
  };

  clear = () => {
    this.current = null;
    this.keep([]);
  };

  discardKept = () => {
    this.keep([]);
  };

  admit = (owner: PrincipalScope) => {
    if (
      [this.current, ...this.kept].some(
        (draft) => draft !== null && !sameAccount(draft.owner, owner),
      )
    ) {
      this.clear();
    }
  };

  record = (draft: AuthoredDraft) => {
    this.admit(draft.owner);
    // The form that opened again for the same entry has taken the kept text back.
    const takenBack = this.kept.find(
      ({ key, restorable, owner }) =>
        restorable && key === draft.key && owner.sessionEpoch !== draft.owner.sessionEpoch,
    );
    if (takenBack !== undefined) {
      this.keep(this.kept.filter((kept) => kept !== takenBack));
    }
    if (
      Object.keys(draft.values).length > 0 ||
      draft.omitted.length > 0 ||
      Object.keys(draft.dates).length > 0
    ) {
      this.current = draft;
    } else if (
      this.current?.key === draft.key &&
      this.current.owner.sessionEpoch === draft.owner.sessionEpoch
    ) {
      this.current = null;
    }
  };

  resume = (owner: OwnerScope, key: string) => {
    this.admit(owner);
    return (
      this.kept.find(
        (draft) =>
          draft.key === key && draft.restorable && draft.owner.sessionEpoch !== owner.sessionEpoch,
      ) ?? null
    );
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
