import { apiEndpoints } from "../api/service";
import type { CaseSelector, OperationBinding, RequestByEndpoint } from "@contracts/client";

type MembersOf<T> = T extends unknown ? keyof T : never;
/** The members by which a binding names one entry of a case. */
export type EntryIdentity = Exclude<
  MembersOf<Extract<OperationBinding, { target: CaseSelector }>>,
  "kind" | "target" | "expectedRevision" | "erasureReviewToken"
>;
type EntrySource =
  | typeof apiEndpoints.reminderGet
  | typeof apiEndpoints.caseNotes
  | typeof apiEndpoints.caseAttachments
  | typeof apiEndpoints.casePayments;
export type EntryRead = Readonly<{
  from: EntrySource;
  /** Continues at a cursor where the entries are paged. */
  input: (
    target: CaseSelector,
    identity: string,
    cursor: string | null,
  ) => RequestByEndpoint[EntrySource];
}>;
const paged = (from: EntrySource): EntryRead => ({
  from,
  input: (target, _identity, cursor) => ({ target, ...(cursor === null ? {} : { cursor }) }),
});
/**
 * Where the current control of each kind of entry comes from. Null means the answer about the case,
 * which holds every party and link of a case, but only its next reminders and its latest notes and
 * payments, and no attachment. A new kind of entry does not compile until it is named here.
 */
const entryReads: Readonly<Record<EntryIdentity, EntryRead | null>> = {
  partyId: null,
  linkId: null,
  reminderId: {
    from: apiEndpoints.reminderGet,
    input: (target, reminderId) => ({ target, reminderId }),
  },
  noteId: paged(apiEndpoints.caseNotes),
  paymentId: paged(apiEndpoints.casePayments),
  attachmentId: {
    from: apiEndpoints.caseAttachments,
    input: (target) => ({ target }),
  },
};
const isEntryIdentity = (member: string): member is EntryIdentity =>
  Object.hasOwn(entryReads, member);
export const entryIdentities = Object.keys(entryReads).filter(isEntryIdentity);

/** The read that offers this entry's control, or null if the answer about its case does. */
export const entryReadOf = (
  binding: OperationBinding,
): (EntryRead & Readonly<{ identity: string }>) | null => {
  const named: Readonly<Record<string, unknown>> = binding;
  for (const member of entryIdentities) {
    const identity = named[member];
    const read = entryReads[member];
    if (typeof identity === "string" && read !== null) {
      return { ...read, identity };
    }
  }
  return null;
};
