import type {
  HumanDocument,
  HumanReview,
  OperationSubmission,
  OperationBinding,
  PresentedEntry,
  PresentedValue,
  Region,
} from "@contracts/client";
import { isOperationAffordance } from "../../src/operation/affordances";
import { operationTask } from "../../src/protocol/taskCatalog";
import { caseLinkTarget } from "../../src/routing/coreLinks";
import { operationAffordance } from "./affordances.fixtures";
import { caseReference } from "./service-foundation.fixtures";

type Append = (key: string, labelId: string, value: PresentedValue) => void;

const personContext = (
  binding: Extract<OperationBinding, { kind: "PEOPLE" }>,
  fields: Readonly<Record<string, unknown>>,
  append: Append,
) => {
  if ("actorId" in binding) {
    append("target", "label.targetAccount", {
      kind: "ACTOR",
      value: {
        actorId: binding.actorId,
        displayName: { kind: "NAMED", value: "Synthetic reviewed person" },
        availability: "AVAILABLE",
        principalKind: "HUMAN",
      },
    });
    return;
  }
  const kind = fields["input:principal.kind"];
  const issuer = fields["input:principal.issuer"];
  const subject = fields["input:principal.subject"];
  if (
    (kind === "HUMAN" || kind === "SERVICE") &&
    typeof issuer === "string" &&
    typeof subject === "string"
  ) {
    append("principalKind", "field.principal.kind.label", {
      kind: "CODE",
      vocabulary: "principalKind",
      token: kind,
    });
    append("issuer", "field.principal.issuer.label", { kind: "IDENTIFIER", value: issuer });
    append("subject", "field.principal.subject.label", { kind: "IDENTIFIER", value: subject });
  }
};

const fixtureReference = (document: HumanDocument, entries: PresentedEntry[]) => {
  const supplied = entries.find(({ value }) => value.kind === "REFERENCE")?.value;
  if (supplied?.kind === "REFERENCE") {
    return supplied.value;
  }
  const [link] = document.links;
  const linked = link === undefined ? undefined : caseLinkTarget(link.link);
  if (linked?.kind === "REFERENCE") {
    return linked.caseReference;
  }
  const { subject } = document;
  return subject.kind === "REVIEW" && subject.confirmation.kind === "CASE_REFERENCE"
    ? subject.confirmation.reference
    : caseReference;
};

const caseContext = (
  document: HumanDocument,
  binding: Extract<OperationBinding, { target: unknown }>,
  member: string | undefined,
  regions: Region[],
  entries: PresentedEntry[],
  append: Append,
): HumanDocument["links"] => {
  const reference =
    binding.target.kind === "REFERENCE"
      ? binding.target.caseReference.toUpperCase()
      : fixtureReference(document, entries);
  append("reference", "field.caseReference.label", { kind: "REFERENCE", value: reference });
  const fields: Readonly<Record<string, unknown>> = binding;
  const alreadyIncludesChild = regions.some(
    ({ role, content }) =>
      role === "DETAILS" &&
      content.kind === "ENTRIES" &&
      content.entries.some(({ key }) => key === member),
  );
  if (member !== undefined && typeof fields[member] === "string" && !alreadyIncludesChild) {
    regions.push({
      role: "DETAILS",
      content: {
        kind: "ENTRIES",
        entries: [
          {
            key: member,
            labelId: `field.${member}.label`,
            prominence: "DETAIL",
            value: { kind: "IDENTIFIER", value: fields[member] },
          },
        ],
      },
    });
  }
  return document.links.length > 0
    ? document.links
    : [
        {
          rel: "OPEN_CASE",
          labelId: "field.caseReference.label",
          link: {
            endpoint: "case.get",
            input: { target: { kind: "REFERENCE", caseReference: reference } },
          },
        },
      ];
};

const suppliedRegions = (
  regions: Region[],
  prior: Region | undefined,
  entries: PresentedEntry[],
  notice: string | null,
) => {
  const identity: Region = { ...prior, role: "IDENTITY", content: { kind: "ENTRIES", entries } };
  if (prior === undefined) {
    regions.unshift(identity);
  } else {
    regions[regions.indexOf(prior)] = identity;
  }
  if (notice !== null && !regions.some(({ role }) => role === "NOTICE")) {
    regions.push({
      role: "NOTICE",
      content: { kind: "NOTICE", notices: [{ messageId: notice, tone: "INFO" }] },
    });
  }
};

const subjectLinks = (
  document: HumanDocument,
  binding: OperationBinding,
  member: string | undefined,
  fields: Readonly<Record<string, unknown>>,
  regions: Region[],
  entries: PresentedEntry[],
  append: Append,
) => {
  if ("target" in binding) {
    return caseContext(document, binding, member, regions, entries, append);
  }
  if (binding.kind === "CASE") {
    append("reference", "field.caseReference.label", {
      kind: "MESSAGE",
      messageId: "label.caseReferencePending",
    });
  } else {
    personContext(binding, fields, append);
  }
  return document.links;
};

const fixtureActions = (document: HumanDocument, request: OperationSubmission | undefined) =>
  document.actions.length === 0 && request !== undefined
    ? [operationAffordance(request.task, request.binding, {}, [])]
    : document.actions;

const fixtureNotice = (binding: OperationBinding, meaning: string) =>
  "target" in binding || binding.kind === "PEOPLE" ? meaning : null;

const fixtureSubject = (
  subject: HumanDocument["subject"],
  binding: OperationBinding,
  links: HumanDocument["links"],
) => {
  if (subject.kind !== "REVIEW" || subject.case !== undefined || !("target" in binding)) {
    return subject;
  }
  const [link] = links;
  const lookup = link === undefined ? undefined : caseLinkTarget(link.link);
  if (lookup?.kind !== "REFERENCE") {
    return subject;
  }
  return {
    ...subject,
    case: {
      caseId:
        binding.target.kind === "ID"
          ? binding.target.caseId
          : "20000000-0000-4000-8000-000000000001",
      caseReference: lookup.caseReference,
    },
  };
};

/** Supply typed review context for synthetic replies that exercise other presentation facts. */
export const withReviewContext = <T extends HumanReview>(
  review: T,
  request?: OperationSubmission,
): T => {
  const { document } = review;
  const actions = fixtureActions(document, request);
  const [action] = actions;
  if (action === undefined || !isOperationAffordance(action)) {
    return review;
  }
  const { binding } = action;
  const task = operationTask(action.task);
  const regions = [...document.screen.regions];
  const prior = regions.find(({ role }) => role === "IDENTITY");
  const content = prior?.content;
  const entries: PresentedEntry[] = content?.kind === "ENTRIES" ? [...content.entries] : [];
  const append: Append = (key, labelId, value) => {
    if (!entries.some((entry) => entry.key === key)) {
      entries.push({ key, labelId, value, prominence: "PRIMARY" });
    }
  };
  const links = subjectLinks(
    document,
    binding,
    task.binding?.identity?.memberName,
    request?.inputs ?? action.seeds,
    regions,
    entries,
    append,
  );
  suppliedRegions(regions, prior, entries, fixtureNotice(binding, task.meaningId));
  return {
    ...review,
    document: {
      ...document,
      subject: fixtureSubject(document.subject, binding, links),
      actions,
      links,
      screen: { ...document.screen, regions },
    },
  };
};
