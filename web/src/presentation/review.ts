import type { CurrentCase } from "../protocol/types";
import { caseLinkTarget } from "../routing/coreLinks";
import { taskDefinitions } from "@contracts/client";
import { suspiciousCodePoints } from "../utils/text";
import { messageShapes } from "@contracts/messages";
import type {
  HumanDocument,
  HumanReview,
  PresentedValue,
  ReviewPresentation,
  Region,
  OperationSubmission,
  OperationBinding,
  OperationTaskDefinition,
  CaseRef,
  CaseSelector,
} from "@contracts/client";

const shapes: Readonly<Record<string, Readonly<Record<string, unknown>>>> = messageShapes;
const plainMessage = (key: string) =>
  Object.hasOwn(shapes, key) && Object.keys(shapes[key]!).length === 0;
const valuePresentable = (value: PresentedValue) => {
  switch (value.kind) {
    case "ABSENT":
      return plainMessage(value.reasonId);
    case "MESSAGE":
      return plainMessage(value.messageId);
    default:
      return true;
  }
};

/** Renderability is an interface boundary, independent of the core's authoritative value delta. */
export const isReviewPresentationComplete = (value: ReviewPresentation): boolean =>
  value.changes.every(
    (entry) =>
      plainMessage(entry.labelId) &&
      (entry.groupId === undefined || plainMessage(entry.groupId)) &&
      valuePresentable(entry.before) &&
      valuePresentable(entry.after),
  ) && (value.notEntered ?? []).every(plainMessage);

const isReviewedSubject = ({ basis, disclosure, subject }: HumanDocument): boolean => {
  if (basis.kind !== "SNAPSHOT" || disclosure !== "CURRENT" || subject.kind !== "REVIEW") {
    return false;
  }
  switch (subject.confirmation.kind) {
    case "ACKNOWLEDGEMENT":
      return subject.consequence !== "IRREVERSIBLE";
    case "PRINCIPAL":
      return (
        subject.confirmation.confirmationText.length > 0 &&
        suspiciousCodePoints(subject.confirmation.confirmationText).length === 0
      );
    case "OPERATION":
    case "CASE_REFERENCE":
      return subject.consequence === "IRREVERSIBLE";
  }
};

const regionPresentable = ({ titleId, content }: Region): boolean => {
  if (titleId !== undefined && !plainMessage(titleId)) {
    return false;
  }
  if (content.kind === "ENTRIES") {
    return content.entries.every(
      ({ labelId, value }) => plainMessage(labelId) && valuePresentable(value),
    );
  }
  if (content.kind === "NOTICE") {
    return content.notices.every(
      ({ messageId, arguments: supplied = [], reason }) =>
        Object.hasOwn(shapes, messageId) &&
        Object.keys(shapes[messageId]!).length === supplied.length &&
        supplied.every(
          ({ key, value }) => Object.hasOwn(shapes[messageId]!, key) && valuePresentable(value),
        ) &&
        (reason === undefined || valuePresentable(reason)),
    );
  }
  return false;
};

const identityEntries = ({ screen }: HumanDocument) => {
  const [region, ...others] = screen.regions.filter(({ role }) => role === "IDENTITY");
  return others.length === 0 && region?.content.kind === "ENTRIES" ? region.content.entries : [];
};

const entryValue = (document: HumanDocument, key: string) => {
  const [entry, ...duplicates] = identityEntries(document).filter((item) => item.key === key);
  return duplicates.length === 0 ? entry?.value : undefined;
};

const reviewedCase = ({ subject }: HumanDocument): CaseRef | undefined =>
  subject.kind === "REVIEW" ? subject.case : undefined;

const matchesCase = (target: CaseSelector, reviewCase: CaseRef): boolean =>
  target.kind === "ID"
    ? target.caseId === reviewCase.caseId
    : target.caseReference.toUpperCase() === reviewCase.caseReference;

const corroboratesCase = (
  current: CurrentCase | null | undefined,
  reviewCase: CaseRef,
): boolean => {
  if (current === null || current === undefined) {
    return true;
  }
  const references = identityEntries(current).filter(({ value }) => value.kind === "REFERENCE");
  const [reference] = references;
  return (
    current.subject.caseId === reviewCase.caseId &&
    (references.length !== 1 ||
      reference?.value.kind !== "REFERENCE" ||
      reference.value.value === reviewCase.caseReference)
  );
};

const linkedCaseReference = ({ links }: HumanDocument) => {
  const [link, ...others] = links;
  if (others.length !== 0 || link?.rel !== "OPEN_CASE") {
    return null;
  }
  const target = caseLinkTarget(link.link);
  return target?.kind === "REFERENCE" ? target.caseReference : null;
};

const principalMatches = (document: HumanDocument, request: OperationSubmission): boolean => {
  const inputs: Readonly<Record<string, unknown>> = request.inputs;
  const kind = entryValue(document, "principalKind");
  const issuer = entryValue(document, "issuer");
  const subject = entryValue(document, "subject");
  return (
    kind?.kind === "CODE" &&
    kind.vocabulary === "principalKind" &&
    kind.token === inputs["input:principal.kind"] &&
    issuer?.kind === "IDENTIFIER" &&
    issuer.value === inputs["input:principal.issuer"] &&
    subject?.kind === "IDENTIFIER" &&
    subject.value === inputs["input:principal.subject"]
  );
};

const challengeMatches = (
  document: HumanDocument,
  request: OperationSubmission,
  required: "ACKNOWLEDGEMENT" | "OPERATION" | "CASE_REFERENCE" | "PRINCIPAL",
): boolean => {
  if (document.subject.kind !== "REVIEW") {
    return false;
  }
  const { confirmation } = document.subject;
  if (confirmation.kind !== required) {
    return false;
  }
  switch (confirmation.kind) {
    case "ACKNOWLEDGEMENT":
      return true;
    case "OPERATION":
      return confirmation.operationId === request.operationId;
    case "CASE_REFERENCE":
      return confirmation.reference === reviewedCase(document)?.caseReference;
    case "PRINCIPAL": {
      const subject = entryValue(document, "subject");
      if (subject?.kind !== "IDENTIFIER") {
        return false;
      }
      if (!confirmation.confirmationText.startsWith('"')) {
        return confirmation.confirmationText === subject.value;
      }
      try {
        return JSON.parse(confirmation.confirmationText) === subject.value;
      } catch {
        return false;
      }
    }
  }
};

const bindingMatches = (
  authored: OperationBinding,
  reviewed: OperationBinding,
  reviewCase: CaseRef | undefined,
): boolean => {
  const left: Readonly<Record<string, unknown>> = authored;
  const right: Readonly<Record<string, unknown>> = reviewed;
  const keys = Object.keys(left);
  if (
    keys.length !== Object.keys(right).length ||
    !keys.every((key) => key === "target" || left[key] === right[key])
  ) {
    return false;
  }
  if ("target" in authored && "target" in reviewed) {
    return (
      reviewCase !== undefined &&
      matchesCase(authored.target, reviewCase) &&
      matchesCase(reviewed.target, reviewCase)
    );
  }
  return reviewCase === undefined && !("target" in authored || "target" in reviewed);
};

const reviewedBinding = (
  document: HumanDocument,
  request: OperationSubmission,
  task: OperationTaskDefinition,
) => {
  const [action, ...others] = document.actions;
  if (
    others.length !== 0 ||
    action?.task !== request.task ||
    !("binding" in action) ||
    document.subject.kind !== "REVIEW" ||
    task.consequence !== document.subject.consequence
  ) {
    return null;
  }
  const { binding } = action;
  return bindingMatches(request.binding, binding, reviewedCase(document)) ? binding : null;
};

const requiredChallenge = (binding: OperationBinding, task: OperationTaskDefinition) => {
  if (
    binding.kind === "PEOPLE" &&
    !("actorId" in binding) &&
    task.collections.some(({ input }) => input === "input:grants")
  ) {
    return "PRINCIPAL";
  }
  if (task.consequence === "IRREVERSIBLE") {
    return "target" in binding ? "CASE_REFERENCE" : "OPERATION";
  }
  return "ACKNOWLEDGEMENT";
};

const displaysCase = (document: HumanDocument, reviewCase: CaseRef): boolean => {
  const reference = entryValue(document, "reference");
  return (
    reference?.kind === "REFERENCE" &&
    reference.value === reviewCase.caseReference &&
    linkedCaseReference(document) === reviewCase.caseReference
  );
};

const caseSubjectMatches = (
  document: HumanDocument,
  binding: OperationBinding,
  task: OperationTaskDefinition,
  current: CurrentCase | null | undefined,
) => {
  const reviewCase = reviewedCase(document);
  if (
    reviewCase === undefined ||
    !displaysCase(document, reviewCase) ||
    !corroboratesCase(current, reviewCase)
  ) {
    return false;
  }
  const member = task.binding?.identity?.memberName;
  if (member === undefined) {
    return true;
  }
  const children = document.screen.regions
    .flatMap(({ role, content }) =>
      role === "DETAILS" && content.kind === "ENTRIES" ? content.entries : [],
    )
    .filter(({ key }) => key === member);
  const [child, ...duplicates] = children;
  const fields: Readonly<Record<string, unknown>> = binding;
  return (
    duplicates.length === 0 &&
    child?.value.kind === "IDENTIFIER" &&
    child.value.value === fields[member]
  );
};

const personSubjectMatches = (
  document: HumanDocument,
  request: OperationSubmission,
  binding: Extract<OperationBinding, { kind: "PEOPLE" }>,
) => {
  if (!("actorId" in binding)) {
    return principalMatches(document, request);
  }
  const actor = entryValue(document, "target");
  return actor?.kind === "ACTOR" && actor.value.actorId === binding.actorId;
};

const hasReviewContext = (
  document: HumanDocument,
  request: OperationSubmission,
  current: CurrentCase | null | undefined,
): boolean => {
  const task = taskDefinitions.find((definition) => definition.id === request.task);
  if (task?.kind !== "OPERATION") {
    return false;
  }
  const binding = reviewedBinding(document, request, task);
  if (binding === null || !challengeMatches(document, request, requiredChallenge(binding, task))) {
    return false;
  }
  if (binding.kind === "CASE" && !("target" in binding)) {
    const reference = entryValue(document, "reference");
    return reference?.kind === "MESSAGE" && reference.messageId === "label.caseReferencePending";
  }
  const hasConsequence = document.screen.regions.some(
    ({ role, content }) =>
      role === "NOTICE" && content.kind === "NOTICE" && content.notices.length > 0,
  );
  if (!hasConsequence) {
    return false;
  }
  if (binding.kind === "PEOPLE") {
    return personSubjectMatches(document, request, binding);
  }
  return caseSubjectMatches(document, binding, task, current);
};

export const isHumanReviewComplete = (
  { document, presentation }: HumanReview,
  request: OperationSubmission,
  current?: CurrentCase | null,
): boolean =>
  isReviewedSubject(document) &&
  hasReviewContext(document, request, current) &&
  isReviewPresentationComplete(presentation) &&
  document.screen.regions.every(regionPresentable);
