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
/** A conflict shows facts of its own and is read again instead. */
const feedbackToKeep = ({ notice, fieldErrors, rejection }: DisclosedResource) =>
  notice === null || rejection?.kind === "CONFLICT" ? null : { notice, fieldErrors, rejection };
export const invalidateResource = (
  resource: DisclosedResource,
  refused: boolean,
): DisclosedResource => ({
  ...resource,
  refused: resource.refused || refused,
  revision: resource.revision + (refused ? 1 : 0),
  read: null,
  review: null,
  receipt: null,
  caseObservation: null,
  conflict:
    resource.conflict === null ? null : { ...resource.conflict, diagnostic: null, latest: null },
  readNotice: null,
  ...noFeedback,
  withheld: resource.withheld ?? feedbackToKeep(resource),
});
/** Nothing that a refused or erased case said about itself may return. */
export const dropFeedback = (resource: DisclosedResource): DisclosedResource =>
  resource.notice === null && resource.withheld === null
    ? resource
    : { ...resource, ...noFeedback, withheld: null };
/** Access was confirmed again, so what a mask took away may return. */
export const restoreDisclosure = (resource: DisclosedResource): DisclosedResource => ({
  ...resource,
  ...resource.withheld,
  withheld: null,
  refused: false,
  readNotice: null,
});
export const confirmDisclosure = (resource: DisclosedResource): DisclosedResource => ({
  ...restoreDisclosure(resource),
  confirmedContext: resource.context,
});
const readFailed = (
  resource: DisclosedResource,
  action: Readonly<{ notice: Notice; refused: boolean }>,
): DisclosedResource => ({
  ...resource,
  read: null,
  readNotice: action.notice,
  refused: resource.refused || action.refused,
  revision: resource.revision + 1,
  ...(action.refused ? { ...noFeedback, withheld: null } : {}),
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
  ...confirmDisclosure(resource),
  caseObservation: value,
});
export const caseChanged = (
  basis: OperationDraft["caseBasis"],
  observed: DisclosedResource["caseObservation"],
): boolean =>
  basis !== null &&
  observed !== null &&
  observed.subject.caseId === basis.subject.caseId &&
  (observed.subject.revision > basis.subject.revision ||
    observed.subject.workRevision > basis.subject.workRevision);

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
    return readFailed(resource, action);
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
    erased: snapshot.erased || action.value.current.disclosure === "ERASED",
  };
  return {
    ...confirmDisclosure(resource),
    conflict: observed,
    caseObservation: conflictCase(observed),
    read: null,
    notice: null,
  };
};
