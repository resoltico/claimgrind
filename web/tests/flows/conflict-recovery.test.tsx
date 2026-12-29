import { withReviewContext } from "../support/review-context.fixtures";
import {
  caseSubject,
  caseDocumentInput,
  registrationInputs,
} from "../support/case-document.fixtures";
import { prefixedInputs } from "../support/submission-inputs";
import { operationAffordance } from "../support/affordances.fixtures";
import type {
  ResponseFor,
  HumanRejection_CONFLICT,
  HumanDocument,
  RegionTimelineEntry,
  RequestByEndpoint,
  Screen,
} from "@contracts/client";

import { expect, it, vi } from "vitest";
import userEvent from "@testing-library/user-event";
import { render, screen, waitFor } from "../support/presentation-test-support";
import { within } from "@testing-library/react";
import { timelineDocument } from "../support/timeline-document.fixtures";
import { humanReadHttpReply } from "../support/human-read-reply.fixtures";
import { definition, fields } from "../support/service-ui.fixtures";
import { OperationEditor } from "../../src/features/operation/OperationEditor";
import { endpointResponse } from "../support/transport-response.fixtures";
import { taskForCommand } from "../../src/protocol/taskCatalog";
const requestBody = (init?: RequestInit): string => {
  if (typeof init?.body !== "string") {
    throw Error("Serialized request required");
  }
  return init.body;
};
const suppliedContinuation = (): Screen => ({
  regions: [
    {
      role: "RESULTS",
      content: {
        kind: "TABLE",
        sections: [],
        columns: [
          {
            key: "server-continuation",
            labelId: "label.changes",
            prominence: "PRIMARY",
            joins: null,
            isMoney: false,
          },
        ],
        rows: (
          [
            [
              {
                kind: "TEXT",
                value: "SUPPLIED CONTINUATION ONLY",
              },
            ],
            [
              {
                kind: "TEXT",
                value: "SECOND SUPPLIED ROW",
              },
            ],
          ] as const
        ).map((values, index) => ({
          key: String(index),
          values,
        })),
      },
    },
  ],
});
const basis = {
  observedAt: "2026-11-04T12:00:00.000000Z",
  businessDate: "2026-11-04",
  timeZone: "Etc/UTC",
};
const timelineResponse = (
  nextCursor: string | null,
  disclosure: "FULL" | "SUMMARY" | "ERASED",
  readScreen: Screen,
): Response =>
  humanReadHttpReply("case.timeline", {
    screen: readScreen,
    subject: { kind: "LIST" },
    actions: [],
    links: [],
    history: null,
    nextCursor,
    basis: {
      kind: "SNAPSHOT",
      observation: basis,
    },
    disclosure,
  });
const response = (
  endpoint: "operation.preview" | "case.get" | "case.timeline",
  kind: "REJECTED" | "SUCCEEDED",
  authored: unknown,
): Response => {
  const endpointReply = {
    representation: "HUMAN",
    ...(endpoint === "operation.preview"
      ? {
          operationId: "10000000-0000-7000-8000-000000000001",
        }
      : {}),
    outcome:
      kind === "SUCCEEDED"
        ? {
            kind,
            document: authored,
          }
        : {
            kind,
            rejection: authored,
          },
  } as ResponseFor<typeof endpoint, "HUMAN">;
  if (!(!("representation" in endpointReply) || endpointReply.representation === "HUMAN")) {
    throw new Error("Authored HUMAN conflict interaction response is invalid");
  }
  return endpointResponse(endpoint, endpointReply);
};
const conflictDocument = (
  entries: ReadonlyArray<RegionTimelineEntry>,
  nextCursor: string | null,
): HumanDocument => ({
  screen: {
    regions: [
      {
        role: "ACTIVITY",
        content: {
          kind: "TIMELINE",
          entries,
        },
      },
    ],
  },
  subject: { kind: "LIST" },
  actions: [],
  links: [
    {
      rel: "OPEN_CASE",
      labelId: "field.caseReference.label",
      link: {
        endpoint: "case.get",
        input: { target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" } },
      },
    },
  ],
  history: null,
  nextCursor,
  basis: {
    kind: "SNAPSHOT",
    observation: basis,
  },
  disclosure: "FULL",
});
const withheldConflictDocument: HumanDocument = {
  screen: {
    regions: [
      {
        role: "NOTICE",
        content: {
          kind: "ENTRIES",
          entries: [
            {
              key: "withheld",
              labelId: "label.changes",
              prominence: "PRIMARY",
              value: {
                kind: "MESSAGE",
                messageId: "label.changesWithheld",
              },
            },
          ],
        },
      },
    ],
  },
  subject: { kind: "LIST" },
  actions: [],
  links: [
    {
      rel: "OPEN_CASE",
      labelId: "field.caseReference.label",
      link: {
        endpoint: "case.get",
        input: { target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" } },
      },
    },
  ],
  history: null,
  nextCursor: null,
  basis: {
    kind: "SNAPSHOT",
    observation: basis,
  },
  disclosure: "WITHHELD",
};
const current = (
  revision: number,
  name = "Original name",
  history: "NONE" | "SUMMARY" | "FULL" = "FULL",
) => {
  const value = caseDocumentInput(
    {
      subject: { ...caseSubject, revision },
      actions: [
        operationAffordance(
          "case.amendRegistration",
          {
            kind: "CASE",
            target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
            expectedRevision: revision,
          },
          {
            ...prefixedInputs("field:", {
              ...fields.registration,
              policyNumber: name,
            }),
          },
          registrationInputs,
          {},
        ),
      ],
      history,
    },
    {
      regions: [
        {
          role: "IDENTITY",
          content: {
            kind: "ENTRIES",
            entries: [
              {
                key: "caseReference",
                labelId: "field.caseReference.label",
                prominence: "PRIMARY",
                value: {
                  kind: "REFERENCE",
                  value: "CC-55KW-SSJ4-8HMS-G1BH-73",
                },
              },
              {
                key: "policyNumber",
                labelId: "field.policyNumber.label",
                prominence: "PRIMARY",
                value: {
                  kind: "PARTY",
                  value: name,
                },
              },
            ],
          },
        },
      ],
    },
  );
  return {
    ...value,
    basis: {
      kind: "SNAPSHOT" as const,
      observation: basis,
    },
  };
};
const inputFrom = (init?: RequestInit): RequestByEndpoint["operation.preview"] => {
  if (typeof init?.body !== "string") {
    throw new Error("Expected a serialized preview frame.");
  }
  const operationPreviewRequest = JSON.parse(init.body) as RequestByEndpoint["operation.preview"];
  return operationPreviewRequest;
};
const fact = (revision: number): RegionTimelineEntry => ({
  key: `${revision}/0`,
  when: "2026-11-02T12:00:00.000000Z",
  who: {
    kind: "ACTOR",
    value: {
      actorId: "10000000-0000-4000-8000-000000000001",
      displayName: {
        kind: "NAMED",
        value: "Laila Haddad",
      },
      principalKind: "HUMAN",
      availability: "AVAILABLE",
    },
  },
  summary: {
    messageId: "task.case.open.activity",
    arguments: [],
  },
  target: { kind: "TEXT", value: `Core change ${revision}` },
  highlights: [
    {
      titleId: "field.policyNumber.label",
      entries: [
        {
          key: "before",
          labelId: "label.before",
          prominence: "PRIMARY",
          value: {
            kind: "PARTY",
            value: "Earlier stored name",
          },
        },
        {
          key: "after",
          labelId: "label.after",
          prominence: "PRIMARY",
          value: {
            kind: "PARTY",
            value: `Core change ${revision}`,
          },
        },
      ],
    },
  ],
  details: [],
});
const editor = (onCaseObserved = vi.fn()) => (
  render(
    <OperationEditor
      definition={definition}
      current={current(1)}
      observedCase={current(1)}
      initialAct="case.amendRegistration"
      onCaseObserved={onCaseObserved}
      onClose={vi.fn()}
      onCommitted={vi.fn()}
      onMutationLockChange={vi.fn()}
    />,
  ),
  onCaseObserved
);
const author = async (user: ReturnType<typeof userEvent.setup>) => {
  const field = screen.getByLabelText("Policy number", {
    exact: true,
  });
  await user.clear(field);
  await user.type(field, "My retained draft");
  await user.click(
    screen.getByRole("button", {
      name: "Review changes",
    }),
  );
  return field;
};
it("prefills decision edits and keeps money and the Before panel current through a conflict", async () => {
  const decision = (revision: number, amount: string) => {
    const target = { kind: "ID", caseId: caseSubject.caseId } as const;
    return caseDocumentInput(
      {
        subject: { ...caseSubject, revision },
        actions: [
          operationAffordance(
            "case.reviseDecision",
            { kind: "CASE", target, expectedRevision: revision },
            {
              "field:paymentDecisionDate": "2026-11-03",
              "field:payableAmount": amount,
              "field:payableCurrency": "EUR",
              "field:decisionBasis": "Original evidence",
            },
          ),
        ],
      },
      {
        regions: current(revision).screen.regions,
        currentGroups: [
          {
            group: "decision",
            section: {
              titleId: "task.case.decide.label",
              entries: [
                {
                  key: "payableAmount",
                  labelId: "field.payableAmount.label",
                  prominence: "PRIMARY",
                  value: { kind: "MONEY", amount, currency: "EUR", displayScale: 2 },
                },
              ],
            },
          },
        ],
      },
    );
  };
  const latest = decision(2, "222");
  const drafts: RequestByEndpoint["operation.preview"][] = [];
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof globalThis.fetch>().mockImplementation((path, init) => {
      if (typeof path === "string" && path.endsWith("operation.preview")) {
        drafts.push(inputFrom(init));
        return Promise.resolve(
          response("operation.preview", "REJECTED", {
            kind: "CONFLICT",
            advice: {
              message: { messageId: "diagnostic.REVISION_CONFLICT", arguments: [] },
              action: "REVIEW_LATEST",
            },
            actualRevision: 2,
            document: conflictDocument([fact(2)], null),
          }),
        );
      }
      if (typeof path === "string" && path.endsWith("case.get")) {
        return Promise.resolve(response("case.get", "SUCCEEDED", latest));
      }
      throw new Error("Unexpected request during decision review");
    }),
  );
  const user = userEvent.setup();
  render(
    <OperationEditor
      definition={definition}
      current={decision(1, "4")}
      observedCase={decision(1, "4")}
      initialAct="case.reviseDecision"
      onClose={vi.fn()}
      onCommitted={vi.fn()}
      onMutationLockChange={vi.fn()}
    />,
  );
  const amount = screen.getByRole("textbox", { name: "Payable amount" });
  expect(amount).toHaveValue("4.00");
  expect(screen.getByRole("combobox", { name: "Payable currency" })).toHaveValue("EUR");
  expect(screen.getByLabelText("Decision basis", { exact: true })).toHaveValue("Original evidence");
  expect(screen.getByRole("spinbutton", { name: /year/u })).toHaveTextContent("2026");
  expect(screen.getByRole("spinbutton", { name: /month/u })).toHaveTextContent("11");
  expect(screen.getByRole("spinbutton", { name: /day/u })).toHaveTextContent("3");
  expect(document.querySelector(".correction-current .money-value")).toHaveTextContent("4.00 EUR");
  await user.clear(amount);
  await user.type(amount, "111.00");
  await user.click(screen.getByRole("button", { name: "Review changes" }));
  await screen.findByRole("button", { name: "Review against latest" });
  expect(
    within(screen.getByRole("row", { name: /^Payable amount /u }))
      .getAllByRole("cell")
      .map(({ textContent }) => textContent),
  ).toEqual(["222.00 EUR", "4.00 EUR", "111.00 EUR"]);
  expect(document.querySelector(".correction-current .money-value")).toHaveTextContent(
    "222.00 EUR",
  );
  expect(screen.getByRole("textbox", { name: "Payable amount" })).toHaveValue("111.00");
  expect(drafts).toHaveLength(1);
  expect(drafts[0]?.inputs).toEqual({
    "field:payableAmount": "111.00",
    "field:payableCurrency": "EUR",
  });
});
it("seeds the bounded conflict range, pages its issued cursor, and explicitly re-prepares the retained draft with a new identity", async () => {
  const conflict: HumanRejection_CONFLICT = {
    kind: "CONFLICT",
    advice: {
      message: {
        messageId: "diagnostic.REVISION_CONFLICT",
        arguments: [],
      },
      action: "REVIEW_LATEST",
    },
    actualRevision: 53,
    document: conflictDocument(
      Array.from(
        {
          length: 10,
        },
        (_, index) => fact(53 - index),
      ),
      "opaque-observed-range",
    ),
  };
  const drafts: RequestByEndpoint["operation.preview"][] = [];
  const latest = current(54, "Latest stored name");
  const pages: unknown[] = [];
  const fetch = vi.fn<typeof globalThis.fetch>().mockImplementation((path, init) => {
    if (typeof path !== "string") {
      throw new Error("Expected the same-origin API path.");
    }
    if (path.endsWith("operation.preview")) {
      const input = inputFrom(init);
      drafts.push(input);
      if (drafts.length === 1) {
        return Promise.resolve(response("operation.preview", "REJECTED", conflict));
      }
      if (input.binding.kind !== "CASE") {
        throw new Error("Expected the retained case draft.");
      }
      const task = taskForCommand(input);
      return Promise.resolve(
        endpointResponse("operation.preview", {
          representation: "HUMAN",
          outcome: {
            kind: "REVIEWED",
            review: withReviewContext({
              document: {
                screen: {
                  regions: [],
                },
                subject: {
                  kind: "REVIEW",
                  confirmation: { kind: "ACKNOWLEDGEMENT" },
                  consequence: task.consequence,
                },
                actions: [
                  operationAffordance(
                    task.id,
                    {
                      kind: "CASE",
                      target: { kind: "ID", caseId: latest.subject.caseId },
                      expectedRevision: 54,
                    },
                    {},
                    [],
                  ),
                ],
                links: [],
                history: null,
                nextCursor: null,
                basis: {
                  kind: "SNAPSHOT",
                  observation: basis,
                },
                disclosure: "CURRENT",
              },
              presentation: {
                changes: [
                  {
                    key: "policyNumber",
                    labelId: "field.policyNumber.label",
                    before: {
                      kind: "PARTY",
                      value: "Latest stored name",
                    },
                    after: {
                      kind: "PARTY",
                      value: "My retained draft",
                    },
                  },
                ],
              },
            }),
          },
        }),
      );
    }
    if (path.endsWith("case.get")) {
      return Promise.resolve(response("case.get", "SUCCEEDED", latest));
    }
    if (path.endsWith("case.timeline")) {
      if (typeof init?.body !== "string") {
        throw new Error("Expected continuation bytes.");
      }
      pages.push(JSON.parse(init.body));
      return Promise.resolve(timelineResponse(null, "FULL", suppliedContinuation()));
    }
    throw new Error(`Unexpected conflict request: ${path}`);
  });
  vi.stubGlobal("fetch", fetch);
  const user = userEvent.setup();
  const observed = editor();
  const field = await author(user);
  await screen.findByRole("button", {
    name: "Review against latest",
  });
  expect(field).toHaveValue("My retained draft");
  expect(JSON.stringify(observed.mock.calls.at(-1)?.[0])).toContain("Latest stored name");
  expect(screen.getByRole("columnheader", { name: "Value your draft was based on" })).toBeVisible();
  expect(
    within(screen.getByRole("row", { name: /^Policy number /u }))
      .getAllByRole("cell")
      .map((cell) => cell.textContent),
  ).toEqual(["Latest stored name", "Original name", "My retained draft"]);
  expect(
    document.querySelectorAll(
      ".revision-conflict .region-timeline > li, .revision-conflict .table-view tbody > tr",
    ),
  ).toHaveLength(10);
  expect(drafts).toHaveLength(1);
  expect(pages).toHaveLength(0);
  await user.click(
    screen.getByRole("button", {
      name: "Next page",
    }),
  );
  await waitFor(() => {
    expect(
      document.querySelectorAll(
        ".revision-conflict .region-timeline > li, .revision-conflict .table-view tbody > tr",
      ),
    ).toHaveLength(2);
  });
  expect(document.querySelector(".revision-conflict")).toHaveTextContent(
    "SUPPLIED CONTINUATION ONLY",
  );
  expect(document.querySelector(".revision-conflict")).not.toHaveTextContent(
    "Core change 3Core change 2",
  );
  expect(pages).toEqual([
    {
      target: {
        kind: "ID",
        caseId: "20000000-0000-4000-8000-000000000001",
      },
      cursor: "opaque-observed-range",
      limit: 50,
    },
  ]);
  await user.click(
    screen.getByRole("button", {
      name: "Review against latest",
    }),
  );
  await screen.findByRole("dialog");
  expect(drafts).toHaveLength(2);
  expect(drafts[1]).toMatchObject({
    task: "case.amendRegistration",
    binding: { kind: "CASE", expectedRevision: 54 },
    inputs: { "field:policyNumber": "My retained draft" },
  });
  expect(drafts[1]!.operationId).not.toBe(drafts[0]!.operationId);
  expect(
    fetch.mock.calls.some(
      ([path]) => typeof path === "string" && path.endsWith("operation.execute"),
    ),
  ).toBe(false);
});
it("keeps a withheld conflict opaque and refreshes before allowing an explicit new review", async () => {
  const conflict: HumanRejection_CONFLICT = {
    kind: "CONFLICT",
    advice: {
      message: {
        messageId: "diagnostic.REVISION_CONFLICT",
        arguments: [],
      },
      action: "REVIEW_LATEST",
    },
    actualRevision: 2,
    document: withheldConflictDocument,
  };
  const fetch = vi
    .fn<typeof globalThis.fetch>()
    .mockImplementation((path) =>
      Promise.resolve(
        typeof path === "string" && path.endsWith("operation.preview")
          ? response("operation.preview", "REJECTED", conflict)
          : response("case.get", "SUCCEEDED", current(2, "Latest name", "NONE")),
      ),
    );
  vi.stubGlobal("fetch", fetch);
  const user = userEvent.setup();
  editor();
  const field = await author(user);
  await screen.findByRole("button", {
    name: "Review against latest",
  });
  expect(field).toHaveValue("My retained draft");
  expect(document.querySelector(".revision-conflict")).toHaveTextContent(
    "You do not have access to these changes.",
  );
  expect(
    document.querySelector(
      ".revision-conflict .region-timeline > li, .revision-conflict .table-view tbody > tr",
    ),
  ).toBeNull();
  expect(fetch).toHaveBeenCalledTimes(2);
  expect(
    fetch.mock.calls.some(([path]) => typeof path === "string" && path.endsWith("case.timeline")),
  ).toBe(false);
});
it("does not use an older-than-conflict read as latest or replay the refused operation", async () => {
  const conflict: HumanRejection_CONFLICT = {
    kind: "CONFLICT",
    advice: {
      message: {
        messageId: "diagnostic.REVISION_CONFLICT",
        arguments: [],
      },
      action: "REVIEW_LATEST",
    },
    actualRevision: 3,
    document: withheldConflictDocument,
  };
  const fetch = vi
    .fn<typeof globalThis.fetch>()
    .mockResolvedValueOnce(response("operation.preview", "REJECTED", conflict))
    .mockResolvedValueOnce(response("case.get", "SUCCEEDED", current(2, "Stale name")))
    .mockResolvedValueOnce(response("case.get", "SUCCEEDED", current(4, "Fresh name")));
  vi.stubGlobal("fetch", fetch);
  const user = userEvent.setup();
  const observed = editor();
  const field = await author(user);
  await screen.findByRole("alert");
  expect(
    screen.queryByRole("button", {
      name: "Review against latest",
    }),
  ).toBeNull();
  expect(document.body).not.toHaveTextContent("Stale name");
  expect(document.querySelector(".case-detail")).toBeNull(); // An older current snapshot is hidden while conflict disclosure is refreshed.
  expect(field).toHaveValue("My retained draft");
  expect(fetch).toHaveBeenCalledTimes(2);
  await user.click(
    screen.getByRole("button", {
      name: "Reload current case",
    }),
  );
  await screen.findByRole("button", {
    name: "Review against latest",
  });
  expect(JSON.stringify(observed.mock.calls.at(-1)?.[0])).toContain("Fresh name");
  expect(fetch).toHaveBeenCalledTimes(3);
});
it.each(["NONE", "SUMMARY"] as const)(
  "hides previously disclosed changes when a continuation refusal is followed by %s history access",
  async (history) => {
    const conflict: HumanRejection_CONFLICT = {
      kind: "CONFLICT",
      advice: {
        message: {
          messageId: "diagnostic.REVISION_CONFLICT",
          arguments: [],
        },
        action: "REVIEW_LATEST",
      },
      actualRevision: 53,
      document: conflictDocument(
        Array.from(
          {
            length: 10,
          },
          (_, index) => fact(53 - index),
        ),
        "private-range",
      ),
    };
    let reads = 0;
    let previews = 0;
    const fetch = vi.fn<typeof globalThis.fetch>().mockImplementation((path) => {
      if (typeof path !== "string") {
        throw new Error("Expected an API path.");
      }
      if (path.endsWith("operation.preview")) {
        previews += 1;
        return Promise.resolve(response("operation.preview", "REJECTED", conflict));
      }
      if (path.endsWith("case.get")) {
        reads += 1;
        return Promise.resolve(
          response(
            "case.get",
            "SUCCEEDED",
            current(
              reads === 1 ? 54 : 55,
              reads === 1 ? "Before access change" : "After access change",
              reads === 1 ? "FULL" : history,
            ),
          ),
        );
      }
      return Promise.resolve(
        response("case.timeline", "REJECTED", {
          kind: "REFUSED",
          advice: {
            message: {
              messageId: "diagnostic.RESOURCE_UNAVAILABLE",
              arguments: [],
            },
            action: "ASK_FOR_ACCESS",
          },
        }),
      );
    });
    vi.stubGlobal("fetch", fetch);
    const user = userEvent.setup();
    const observed = editor();
    const field = await author(user);
    await screen.findByRole("button", {
      name: "Review against latest",
    });
    expect(document.body).toHaveTextContent("Core change 53");
    await user.click(
      screen.getByRole("button", {
        name: "Next page",
      }),
    );
    await waitFor(() => {
      expect(JSON.stringify(observed.mock.calls.at(-1)?.[0])).toContain("After access change");
    });
    expect(document.body).not.toHaveTextContent("Core change 53");
    expect(
      document.querySelector(
        ".revision-conflict .region-timeline > li, .revision-conflict .table-view tbody > tr",
      ),
    ).toBeNull();
    expect(field).toHaveValue("My retained draft");
    expect(
      screen.getByRole("columnheader", { name: "Value your draft was based on" }),
    ).toBeVisible();
    expect(
      within(screen.getByRole("row", { name: /^Policy number /u }))
        .getAllByRole("cell")
        .map((cell) => cell.textContent),
    ).toEqual([
      "After access change",
      "You do not have access to these changes.",
      "My retained draft",
    ]);
    expect(previews).toBe(1);
  },
);
it("discards a late conflict page when explicit re-preparation replaces its owner", async () => {
  const conflict: HumanRejection_CONFLICT = {
    kind: "CONFLICT",
    advice: {
      message: {
        messageId: "diagnostic.REVISION_CONFLICT",
        arguments: [],
      },
      action: "REVIEW_LATEST",
    },
    actualRevision: 53,
    document: conflictDocument(
      Array.from(
        {
          length: 10,
        },
        (_, index) => fact(53 - index),
      ),
      "late-range",
    ),
  };
  let release!: (value: Response) => void;
  const late = new Promise<Response>((resolve) => {
    release = resolve;
  });
  let previewCount = 0;
  const fetch = vi.fn<typeof globalThis.fetch>().mockImplementation((path) => {
    if (typeof path !== "string") {
      throw new Error("Expected an API path.");
    }
    if (path.endsWith("operation.preview")) {
      previewCount += 1;
      return Promise.resolve(
        previewCount === 1
          ? response("operation.preview", "REJECTED", conflict)
          : response("operation.preview", "REJECTED", {
              kind: "INPUT",
              advice: {
                message: {
                  messageId: "diagnostic.INVALID_INPUT",
                  arguments: [
                    {
                      key: "issueCount",
                      value: {
                        kind: "COUNT",
                        value: 1,
                      },
                    },
                  ],
                },
                action: "CORRECT_INPUT",
              },
              issues: [
                {
                  input: "field:policyNumber",
                  row: null,
                  message: {
                    messageId: "diagnostic.TEXT_REQUIRED",
                    arguments: [],
                  },
                },
              ],
            }),
      );
    }
    return path.endsWith("case.timeline")
      ? late
      : Promise.resolve(response("case.get", "SUCCEEDED", current(54, "Current stored name")));
  });
  vi.stubGlobal("fetch", fetch);
  const user = userEvent.setup();
  editor();
  await author(user);
  await screen.findByRole("button", {
    name: "Review against latest",
  });
  await user.click(
    screen.getByRole("button", {
      name: "Next page",
    }),
  );
  const pageCall = fetch.mock.calls.find(
    ([path]) => typeof path === "string" && path.endsWith("case.timeline"),
  );
  expect(pageCall).toBeDefined();
  await user.click(
    screen.getByRole("button", {
      name: "Review against latest",
    }),
  );
  await waitFor(() => {
    expect(previewCount).toBe(2);
  }); // An uncooperative transport may finish late; its obsolete owner still discards the payload.
  expect(pageCall?.[1]?.signal?.aborted).toBe(true);
  release(
    response(
      "case.timeline",
      "SUCCEEDED",
      timelineDocument([
        {
          ...fact(1),
          highlights: [
            {
              titleId: "label.changes",
              entries: [
                {
                  key: "late",
                  labelId: "label.changes",
                  prominence: "PRIMARY",
                  value: {
                    kind: "TEXT",
                    value: "LATE_PAGE_PAYLOAD_CANARY",
                  },
                },
              ],
            },
          ],
        },
      ]),
    ),
  );
  await late;
  await waitFor(() => {
    expect(document.querySelector(".revision-conflict")).toBeNull();
  });
  expect(document.body).not.toHaveTextContent("LATE_PAGE_PAYLOAD_CANARY");
});
it.each([
  ["SUMMARY", false],
  ["ERASED", false],
  ["SUMMARY", true],
  ["ERASED", true],
] as const)(
  "discards full conflict pages on successful %s continuation (empty=%s) before revalidation",
  async (level, empty) => {
    const initial = Array.from(
      {
        length: 10,
      },
      (_, index) => fact(53 - index),
    );
    const conflict: HumanRejection_CONFLICT = {
      kind: "CONFLICT",
      advice: {
        message: {
          messageId: "diagnostic.REVISION_CONFLICT",
          arguments: [],
        },
        action: "REVIEW_LATEST",
      },
      actualRevision: 53,
      document: conflictDocument(initial, "observed-range"),
    };
    let reads = 0;
    const refresh = Promise.withResolvers<Response>();
    const cursors: unknown[] = [];
    const fetch = vi.fn<typeof globalThis.fetch>().mockImplementation((path, init) => {
      if (typeof path !== "string") {
        throw Error("API path required");
      }
      if (path.endsWith("operation.preview")) {
        return Promise.resolve(response("operation.preview", "REJECTED", conflict));
      }
      if (path.endsWith("case.get")) {
        reads += 1;
        return reads === 1
          ? Promise.resolve(response("case.get", "SUCCEEDED", current(54, "Current case")))
          : refresh.promise;
      }
      if (path.endsWith("case.timeline")) {
        const asked: unknown = JSON.parse(requestBody(init));
        cursors.push(asked);
        const further = JSON.stringify(asked).includes("remaining-range");
        const rows = empty
          ? []
          : [
              {
                key: "supplied",
                values: [],
              },
            ];
        return Promise.resolve(
          timelineResponse(further ? null : "remaining-range", level, {
            regions: [
              {
                role: "RESULTS",
                content: {
                  kind: "TABLE",
                  columns: [],
                  sections: [
                    {
                      titleId: "label.changes",
                      entries: [
                        {
                          key: "supplied-only",
                          labelId: "label.changes",
                          prominence: "PRIMARY",
                          value: {
                            kind: "TEXT",
                            value: `${level}_CONTINUATION_${further ? 2 : 1}`,
                          },
                        },
                      ],
                    },
                  ],
                  rows,
                },
              },
            ],
          }),
        );
      }
      throw Error("Unexpected request");
    });
    vi.stubGlobal("fetch", fetch);
    const user = userEvent.setup();
    editor();
    const field = await author(user);
    await screen.findByRole("button", {
      name: "Review against latest",
    });
    expect(document.body).toHaveTextContent("Core change 53");
    await user.click(
      screen.getByRole("button", {
        name: "Next page",
      }),
    );
    await screen.findByText(`${level}_CONTINUATION_1`);
    expect(document.body).not.toHaveTextContent("Core change 53");
    if (level === "ERASED") {
      expect(field).not.toBeInTheDocument();
      expect(document.body).not.toHaveTextContent("My retained draft");
    } else {
      expect(field).toHaveValue("My retained draft");
    }
    expect(reads).toBe(2);
    expect(document.querySelector(".case-detail")).toBeNull();
    const after =
      level === "SUMMARY"
        ? current(55, "After downgrade", "SUMMARY")
        : {
            ...caseDocumentInput(
              { subject: { ...caseSubject, revision: 55 }, history: "SUMMARY" },
              {
                regions: [
                  {
                    role: "IDENTITY",
                    content: {
                      kind: "ENTRIES",
                      entries: [
                        {
                          key: "caseReference",
                          labelId: "field.caseReference.label",
                          prominence: "PRIMARY",
                          value: {
                            kind: "REFERENCE",
                            value: "CC-55KW-SSJ4-8HMS-G1BH-73",
                          },
                        },
                      ],
                    },
                  },
                ],
              },
            ),
            disclosure: "ERASED" as const,
          };
    refresh.resolve(response("case.get", "SUCCEEDED", after));
    if (level === "ERASED") {
      await waitFor(() => {
        expect(screen.queryByRole("button", { name: "Review against latest" })).toBeNull();
      });
    } else {
      await screen.findByRole("button", { name: "Review against latest" });
    }
    await user.click(
      screen.getByRole("button", {
        name: "Next page",
      }),
    );
    await screen.findByText(`${level}_CONTINUATION_2`);
    // Once the case is known to be erased, the page on screen is read again.
    expect(cursors).toHaveLength(level === "ERASED" ? 3 : 2);
    expect([cursors[0], cursors.at(-1)]).toEqual([
      {
        target: {
          kind: "ID",
          caseId: "20000000-0000-4000-8000-000000000001",
        },
        cursor: "observed-range",
        limit: 50,
      },
      {
        target: {
          kind: "ID",
          caseId: "20000000-0000-4000-8000-000000000001",
        },
        cursor: "remaining-range",
        limit: 50,
      },
    ]);
    expect(document.body).not.toHaveTextContent("Core change 53");
    if (level === "ERASED") {
      expect(field).not.toBeInTheDocument();
      expect(document.body).not.toHaveTextContent("My retained draft");
    } else {
      expect(field).toHaveValue("My retained draft");
    }
    expect(
      fetch.mock.calls.some(
        ([path]) => typeof path === "string" && path.endsWith("operation.execute"),
      ),
    ).toBe(false);
  },
);
it("tells why a further page is refused and leads back, without replaying or revalidating", async () => {
  const initial = [fact(53)];
  let reads = 0;
  const conflict: HumanRejection_CONFLICT = {
    kind: "CONFLICT",
    advice: {
      message: {
        messageId: "diagnostic.REVISION_CONFLICT",
        arguments: [],
      },
      action: "REVIEW_LATEST",
    },
    actualRevision: 53,
    document: conflictDocument(initial, "invalid-range"),
  };
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof globalThis.fetch>().mockImplementation((path) => {
      if (typeof path !== "string") {
        throw Error("Expected API path");
      }
      if (path.endsWith("operation.preview")) {
        return Promise.resolve(response("operation.preview", "REJECTED", conflict));
      }
      if (path.endsWith("case.get")) {
        reads += 1;
        return Promise.resolve(response("case.get", "SUCCEEDED", current(54)));
      }
      if (path.endsWith("case.timeline")) {
        return Promise.resolve(
          response("case.timeline", "REJECTED", {
            kind: "REFUSED",
            advice: {
              message: {
                messageId: "diagnostic.INVALID_CURSOR",
                arguments: [],
              },
              action: "READ_CURRENT",
            },
          }),
        );
      }
      throw Error("Unexpected write");
    }),
  );
  const user = userEvent.setup();
  editor();
  const field = await author(user);
  await screen.findByRole("button", {
    name: "Review against latest",
  });
  await user.click(
    screen.getByRole("button", {
      name: "Next page",
    }),
  );
  await screen.findByRole("alert");
  expect(document.body).not.toHaveTextContent("Core change 53");
  expect(screen.getByRole("button", { name: "Next page" })).toBeDisabled();
  expect(field).toHaveValue("My retained draft");
  await user.click(screen.getByRole("button", { name: "Previous page" }));
  expect(document.body).toHaveTextContent("Core change 53");
  expect(screen.queryByRole("alert")).toBeNull();
  expect(reads).toBe(1);
});
