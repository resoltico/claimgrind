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
  private endedEpoch: number | null = null;

  suspend = (epoch: number, refusedOperation?: string) => {
    this.endedEpoch = epoch;
    const draft = this.current;
    if (draft?.owner.sessionEpoch !== epoch) {
      this.current = null;
    } else if (refusedOperation !== undefined && refusedOperation === draft.operationId) {
      this.current = { ...draft, restorable: true };
    }
  };

  clear = () => {
    this.current = null;
    this.endedEpoch = null;
  };

  admit = (owner: PrincipalScope) => {
    if (this.current !== null && !sameAccount(this.current.owner, owner)) {
      this.clear();
    }
  };

  record = (draft: AuthoredDraft) => {
    this.admit(draft.owner);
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
      this.clear();
    }
  };

  resume = (owner: OwnerScope, key: string) => {
    this.admit(owner);
    const draft = this.current;
    return draft !== null &&
      draft.key === key &&
      draft.restorable &&
      draft.owner.sessionEpoch === this.endedEpoch &&
      draft.owner.sessionEpoch !== owner.sessionEpoch
      ? draft
      : null;
  };

  text = () =>
    this.current === null || this.current.owner.sessionEpoch !== this.endedEpoch
      ? []
      : Object.values(this.current.values).flatMap(authoredText);
}

export const SessionDraftContext = createContext<SessionDraft | null>(null);
