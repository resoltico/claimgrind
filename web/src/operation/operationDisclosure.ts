import { apiEndpoints } from "../api/service";
import type { Notice } from "../protocol/notices";
import { sameOwnerScope } from "../protocol/ownerScope";
import { isCurrentCase } from "../protocol/types";
import type {
  DisclosedResource,
  EffectIdentity,
  OperationDraft,
  OperationAction,
  RevisionConflictSnapshot,
} from "./operationTypes";

export const ownsDisclosure = (resource: DisclosedResource, identity: EffectIdentity): boolean =>
  sameOwnerScope(resource.context.owner, identity.owner) &&
  resource.context.generation === identity.contextGeneration &&
  resource.context.credential === identity.credential &&
  resource.context.target === identity.target;
export const noFeedback = { notice: null, fieldErrors: {}, rejection: null } as const;
/** What a refused or erased case, or one of another requester, told this operation. */
export const dropFacts = (resource: DisclosedResource): DisclosedResource => ({
  ...resource,
  revision: resource.revision + 1,
  read: null,
  review: null,
  receipt: null,
  replied: null,
  caseObservation: null,
  conflict:
    resource.conflict === null ? null : { ...resource.conflict, diagnostic: null, latest: null },
  readNotice: null,
  ...noFeedback,
});
/** Access was confirmed again after a refusal. What the refusal took away stays gone. */
export const grant = (resource: DisclosedResource): DisclosedResource => ({
  ...resource,
  refused: false,
  readNotice: null,
});
const readFailed = (
  resource: DisclosedResource,
  action: Readonly<{ notice: Notice; refused: boolean }>,
): DisclosedResource => ({
  ...(action.refused ? dropFacts(resource) : { ...resource, revision: resource.revision + 1 }),
  read: null,
  readNotice: action.notice,
  refused: resource.refused || action.refused,
});
export const beginCaseRead = (
  resource: DisclosedResource,
  identity: EffectIdentity,
  caseId: string,
): DisclosedResource => ({
  ...resource,
  read: { resource: apiEndpoints.caseGet, identity, query: { target: { kind: "ID", caseId } } },
  readNotice: null,
});
export const admitCase = (
  resource: DisclosedResource,
  value: NonNullable<DisclosedResource["caseObservation"]>,
): DisclosedResource => ({
  ...grant(resource),
  caseObservation: value,
});
export const caseChanged = (
  openedAt: OperationDraft["openedAt"],
  observed: DisclosedResource["caseObservation"],
): boolean =>
  openedAt !== null &&
  observed !== null &&
  observed.subject.caseId === openedAt.caseId &&
  (observed.subject.revision > openedAt.revision ||
    observed.subject.workRevision > openedAt.workRevision);

export const beginConflictRead = (
  resource: DisclosedResource,
  identity: EffectIdentity,
  snapshot: RevisionConflictSnapshot,
): DisclosedResource => ({
  ...resource,
  conflict: { ...snapshot, latest: null },
  caseObservation: null,
  read: { resource: "conflict", identity, query: snapshot.source },
  readNotice: null,
  notice: null,
});
export const observeCase = (
  resource: DisclosedResource,
  action: Extract<OperationAction, { type: "DISCLOSED" | "DISCLOSURE_READ_FAILED" }>,
): DisclosedResource => {
  const { read } = resource;
  if (
    !ownsDisclosure(resource, action.identity) ||
    read?.resource !== apiEndpoints.caseGet ||
    read.identity.id !== action.identity.id
  ) {
    return resource;
  }
  if (action.type === "DISCLOSURE_READ_FAILED") {
    return readFailed(resource, action);
  }
  if (read.query.target.kind === "ID" && action.value.subject.caseId !== read.query.target.caseId) {
    return readFailed(resource, {
      notice: { kind: "local", reason: "incomplete" },
      refused: false,
    });
  }
  return { ...admitCase(resource, action.value), read: null };
};
const conflictCase = (snapshot: RevisionConflictSnapshot) => {
  const current = snapshot.latest?.current;
  return !snapshot.erased && current !== undefined && isCurrentCase(current) ? current : null;
};

export const conflictReviewBasis = (snapshot: RevisionConflictSnapshot) => {
  const current = conflictCase(snapshot);
  const revision = snapshot.latest?.revision;
  return current !== null && typeof revision === "number" ? { current, revision } : null;
};

export const observeConflict = (
  resource: DisclosedResource,
  action: Extract<OperationAction, { type: "CONFLICT_OBSERVED" | "CONFLICT_READ_FAILED" }>,
): DisclosedResource => {
  const snapshot = resource.conflict;
  if (
    snapshot === null ||
    snapshot.identity.id !== action.conflictId ||
    resource.read?.resource !== "conflict" ||
    resource.read.identity.id !== action.identity.id ||
    !ownsDisclosure(resource, action.identity)
  ) {
    return resource;
  }
  if (action.type === "CONFLICT_READ_FAILED") {
    const failed = readFailed(resource, action);
    return failed.conflict === null || !action.refused
      ? failed
      : { ...failed, conflict: { ...failed.conflict, refused: true } };
  }
  if (action.value.current.subject.caseId !== snapshot.target.caseId) {
    return readFailed(resource, {
      notice: { kind: "local", reason: "incomplete" },
      refused: false,
    });
  }
  const observed = {
    ...snapshot,
    latest: action.value,
    refused: false,
    erased: snapshot.erased || action.value.current.disclosure === "ERASED",
  };
  return {
    ...grant(resource),
    conflict: observed,
    caseObservation: conflictCase(observed),
    read: null,
    notice: null,
  };
};
