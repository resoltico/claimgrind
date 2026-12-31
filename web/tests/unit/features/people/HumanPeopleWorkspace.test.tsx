import { expectReviewedRequest } from "../../../support/approved-request";
import { withReviewContext } from "../../../support/review-context.fixtures";
import { fireEvent } from "@testing-library/react";
import { selectRowAction } from "../../../support/workspace-actions";
import { openPersonEditor } from "../../../support/people-dialog.fixtures";
import { withRecommendation, operationAffordance } from "../../../support/affordances.fixtures";
import {
  installationActions,
  requesterLinks,
  activeRequester,
} from "../../../support/human-requester.fixtures";

import type { RequestByEndpoint, HumanDocument, HumanReview } from "@contracts/client";
import { requestAddress, requestText } from "../../../support/transport-response.fixtures";
import { afterEach, expect, it, vi } from "vitest";
import userEvent from "@testing-library/user-event";
import { render, screen, waitFor, TestSession } from "../../../support/presentation-test-support";
import { RequesterContext, type ActiveRequester } from "../../../../src/hooks/useRequesterContext";

import { PeoplePanel } from "../../../../src/features/people/PeoplePanel";
import { useEndpointCache } from "../../../../src/hooks/EndpointProvider";
import { navigate } from "../../../../src/routing/navigation";
const actorId = "00000000-0000-4000-8000-000000000001";
const basis = {
  kind: "SNAPSHOT",
  observation: {
    observedAt: "2026-11-09T12:00:00.000000Z",
    businessDate: "2026-11-09",
    timeZone: "Etc/UTC",
  },
} as const;
const owner: ActiveRequester = {
  ...activeRequester,
  actions: installationActions(["people.enable", "people.list", "people.grants", "people.history"]),
  links: requesterLinks(
    ["PEOPLE", "OPERATIONS"],
    ["people.enable", "people.list", "people.grants", "people.history"],
  ),
};
const person: HumanDocument = withRecommendation(
  {
    screen: {
      regions: [
        {
          role: "ACCOUNT",
          content: {
            kind: "ENTRIES",
            entries: [
              {
                key: "actor",
                labelId: "field.profile.displayName.label",
                prominence: "PRIMARY",
                value: {
                  kind: "TEXT",
                  value: "Core selected person Ω",
                },
              },
            ],
          },
        },
      ],
    },
    subject: { kind: "PERSON", actorId },
    actions: [
      operationAffordance(
        "people.enable",
        { kind: "PEOPLE", actorId, expectedRevision: 1 },
        {},
        undefined,
        {},
      ),
    ],
    links: [],
    history: null,
    nextCursor: null,
    basis,
    disclosure: "CURRENT",
  },
  "people.enable",
);
const receipt = (caption: string): HumanDocument => ({
  screen: {
    regions: [
      {
        role: "FACTS",
        content: {
          kind: "ENTRIES",
          entries: [
            {
              key: "outcome",
              labelId: "label.details",
              prominence: "PRIMARY",
              value: {
                kind: "TEXT",
                value: caption,
              },
            },
          ],
        },
      },
    ],
  },
  subject: { kind: "RECEIPT", operationId: "10000000-0000-7000-8000-000000000001" },
  actions: [],
  links: [],
  history: null,
  nextCursor: null,
  basis,
  disclosure: "CURRENT",
});
const response = (outcome: unknown, operationId?: string) =>
  new Response(
    JSON.stringify({
      representation: "HUMAN",
      ...(operationId === undefined
        ? {}
        : {
            operationId,
          }),
      outcome,
    }),
    {
      status: 200,
      headers: {
        "Content-Type": "application/json",
      },
    },
  );
const Refresh = () => {
  const cache = useEndpointCache();
  return <button onClick={() => cache?.invalidate()}>Invalidate read artifacts</button>;
};
const workspace = (credential = "owner-a", requester = owner, epoch = 0) => (
  <TestSession credential={credential} epoch={epoch}>
    <RequesterContext value={requester}>
      <Refresh />
      <PeoplePanel onLockChange={vi.fn()} />
    </RequesterContext>
  </TestSession>
);
afterEach(() => vi.unstubAllGlobals());
it("uses a bound person task and renders the current Core people outcome after acceptance and cache invalidation", async () => {
  const previews: string[] = [];
  const executions: string[] = [];
  const lookups: string[] = [];
  let currentOwner = owner;
  let finishLookup: (value: Response) => void = () => {
    throw new Error("No lookup pending");
  };
  let acceptedId = "";
  const fetch = vi.fn<typeof globalThis.fetch>().mockImplementation((url, options) =>
    Promise.try(() => {
      const endpoint = requestAddress(url);
      if (endpoint.endsWith("/context")) {
        return response({
          kind: "SUCCEEDED",
          document: currentOwner,
        });
      }
      if (endpoint.endsWith("people.list")) {
        return response({
          kind: "SUCCEEDED",
          document: {
            screen: {
              regions: [
                {
                  role: "RESULTS",
                  content: {
                    kind: "TABLE",
                    columns: [
                      {
                        key: "actor",
                        labelId: "field.profile.displayName.label",
                        prominence: "PRIMARY",
                        joins: null,
                        isMoney: false,
                      },
                    ],
                    rows: [
                      {
                        key: actorId,
                        values: [
                          {
                            kind: "TEXT",
                            value: "Core directory caption Δ",
                          },
                        ],
                      },
                    ],
                  },
                },
              ],
            },
            subject: { kind: "LIST" },
            actions: [],
            links: [],
            history: null,
            nextCursor: null,
            basis,
            disclosure: "CURRENT",
          },
        });
      }
      if (endpoint.endsWith("people.grants")) {
        return response({
          kind: "SUCCEEDED",
          document: person,
        });
      }
      if (endpoint.endsWith("operation.get")) {
        const { operationId } = JSON.parse(requestText(options?.body)) as {
          operationId: string;
        };
        lookups.push(operationId);
        return lookups.length === 1
          ? response(
              {
                kind: "ACCEPTED",
                byRequester: true,
                document: receipt("Core accepted people outcome Ψ"),
              },
              operationId,
            )
          : new Promise<Response>((resolve) => {
              finishLookup = resolve;
            });
      }
      const bytes = requestText(options?.body);
      const input: unknown = JSON.parse(bytes);
      if (endpoint.endsWith("operation.preview")) {
        previews.push(bytes);
        const operationExecuteRequest = input as RequestByEndpoint["operation.execute"];
        const review: HumanReview = {
          presentation: {
            changes: [],
          },
          document: {
            screen: {
              regions: [],
            },
            subject: {
              kind: "REVIEW",
              confirmation: { kind: "ACKNOWLEDGEMENT" },
              consequence: "ROUTINE",
            },
            actions: [
              operationAffordance(
                "people.enable",
                { kind: "PEOPLE", actorId, expectedRevision: 1 },
                {},
                [],
              ),
            ],
            links: [],
            history: null,
            nextCursor: null,
            basis,
            disclosure: "CURRENT",
          },
        };
        return response(
          {
            kind: "REVIEWED",
            review: withReviewContext(review),
          },
          operationExecuteRequest.operationId,
        );
      }
      executions.push(bytes);
      const operationExecuteRequest = input as RequestByEndpoint["operation.execute"];
      acceptedId = operationExecuteRequest.operationId;
      return response(
        {
          kind: "ACCEPTED",
          document: receipt("Original acceptance facts must be re-observed"),
        },
        operationExecuteRequest.operationId,
      );
    }),
  );
  vi.stubGlobal("fetch", fetch);
  navigate(`/people/${actorId}`, true);
  const view = render(workspace());
  await screen.findByRole("dialog", {
    name: "Core selected person Ω",
  });
  await userEvent.click(
    await screen.findByRole("button", {
      name: /enable.*account/iu,
    }),
  );
  await userEvent.click(
    screen.getByRole("button", {
      name: "Review changes",
    }),
  );
  await waitFor(() => {
    expect(screen.getByRole("dialog").querySelector("[data-confirm-operation]")).not.toBeNull();
  });
  await userEvent.click(
    screen.getByRole("dialog").querySelector<HTMLButtonElement>("[data-confirm-operation]")!,
  );
  const invalidate = screen.getByRole("button", { name: "Invalidate read artifacts" });
  await userEvent.click(await screen.findByRole("button", { name: "View receipt" }));
  await screen.findByText("Core accepted people outcome Ψ");
  expect(previews).toHaveLength(1);
  expect(executions).toHaveLength(1);
  expectReviewedRequest(executions[0]!, previews[0]!);
  expect(JSON.parse(executions[0]!)).toMatchObject({
    task: "people.enable",
    binding: { kind: "PEOPLE", expectedRevision: 1 },
  });
  expect(lookups).toEqual([acceptedId]);
  expect(
    screen.queryByText("Original acceptance facts must be re-observed"),
  ).not.toBeInTheDocument();
  fireEvent.click(invalidate);
  expect(screen.queryByText("Core accepted people outcome Ψ")).not.toBeInTheDocument();
  await waitFor(() => {
    expect(lookups).toHaveLength(2);
  });
  finishLookup(
    response(
      {
        kind: "ACCEPTED",
        byRequester: true,
        document: receipt("Core current people outcome Χ"),
      },
      acceptedId,
    ),
  );
  await screen.findByText("Core current people outcome Χ");
  expect(executions).toHaveLength(1);
  currentOwner = {
    ...owner,
    subject: { ...owner.subject, actorId: "00000000-0000-4000-8000-000000000099" },
  };
  view.rerender(workspace("owner-b", currentOwner, 1));
  expect(screen.queryByText("Core current people outcome Χ")).not.toBeInTheDocument();
  expect(executions).toHaveLength(1);
});
it("binds a selected revocation to the Core case identity without editable role/scope shadows", async () => {
  const caseId = "00000000-0000-4000-8000-000000000002";
  const grant = {
    key: "chosen-role",
    role: "CASE_READER",
    scope: {
      kind: "CASE",
      caseId,
    },
  } as const;
  const document: HumanDocument = {
    ...person,
    actions: person.actions.filter((action) => new Set<string>(["people.revoke"]).has(action.task)),
    screen: {
      regions: [
        ...person.screen.regions,
        {
          role: "ACCESS",
          content: {
            kind: "TABLE",
            columns: [
              {
                key: "role",
                labelId: "field.role.label",
                prominence: "PRIMARY",
                joins: null,
                isMoney: false,
              },
            ],
            rows: [
              {
                key: grant.key,
                actions: [
                  operationAffordance(
                    "people.revoke",
                    { kind: "PEOPLE", actorId, expectedRevision: 1 },
                    { "input:role": "CASE_READER", "input:scope": "CASE", "input:caseId": caseId },
                    [],
                  ),
                ],
                values: [
                  {
                    kind: "TEXT",
                    value: "Core selected grant Φ",
                  },
                ],
              },
            ],
          },
        },
      ],
    },
  };
  const previews: unknown[] = [];
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof globalThis.fetch>().mockImplementation((url, options) =>
      Promise.try(() => {
        if (requestAddress(url).endsWith("/context")) {
          return response({
            kind: "SUCCEEDED",
            document: {
              ...owner,
              actions: owner.actions.filter((action) =>
                new Set<string>(["people.revoke", "people.list", "people.grants"]).has(action.task),
              ),
            },
          });
        }
        if (requestAddress(url).endsWith("people.list")) {
          return response({
            kind: "SUCCEEDED",
            document: {
              screen: {
                regions: [],
              },
              subject: { kind: "LIST" },
              actions: [],
              links: [],
              history: null,
              nextCursor: null,
              basis,
              disclosure: "CURRENT",
            },
          });
        }
        if (requestAddress(url).endsWith("people.grants")) {
          return response({
            kind: "SUCCEEDED",
            document,
          });
        }
        if (requestAddress(url).endsWith("operation.preview")) {
          const operationExecuteRequest = JSON.parse(
            requestText(options?.body),
          ) as RequestByEndpoint["operation.execute"];
          previews.push(operationExecuteRequest);
          return response(
            {
              kind: "REJECTED",
              rejection: {
                kind: "REFUSED",
                advice: {
                  message: {
                    messageId: "diagnostic.RESOURCE_UNAVAILABLE",
                    arguments: [],
                  },
                  action: "ASK_FOR_ACCESS",
                },
              },
            },
            operationExecuteRequest.operationId,
          );
        }
        throw new Error(`Unexpected endpoint ${requestAddress(url)}`);
      }),
    ),
  );
  navigate(`/people/${actorId}`, true);
  render(workspace());
  const row = await screen.findByRole("row", {
    name: /Core selected grant Φ/u,
  });
  await selectRowAction(userEvent.setup(), row, "Revoke role");
  expect(
    screen.queryByRole("combobox", {
      name: /role|scope/iu,
    }),
  ).not.toBeInTheDocument();
  expect(
    screen.queryByRole("textbox", {
      name: /case reference/iu,
    }),
  ).not.toBeInTheDocument();
  await userEvent.click(
    screen.getByRole("button", {
      name: "Review changes",
    }),
  );
  await waitFor(() => {
    expect(previews).toHaveLength(1);
  });
  expect(previews[0]).toMatchObject({
    task: "people.revoke",
    binding: { kind: "PEOPLE", actorId, expectedRevision: 1 },
    inputs: {
      "input:role": "CASE_READER",
      "input:scope": { kind: "CASE", target: { kind: "ID", caseId } },
    },
  });
});
it("acquires admission inputs and ordered role rows through the actual semantic form", async () => {
  const admitting: ActiveRequester = {
    ...owner,
    actions: installationActions(["people.admit"], "https://issuer.example/"),
    links: requesterLinks(
      ["PEOPLE", "OPERATIONS"],
      ["people.list", "people.grants", "people.requests"],
    ),
  };
  const previews: unknown[] = [];
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof globalThis.fetch>().mockImplementation((url, options) =>
      Promise.try(() => {
        const endpoint = requestAddress(url);
        if (endpoint.endsWith("/context")) {
          return response({
            kind: "SUCCEEDED",
            document: admitting,
          });
        }
        if (endpoint.endsWith("people.list")) {
          return response({
            kind: "SUCCEEDED",
            document: {
              screen: {
                regions: [],
              },
              subject: { kind: "LIST" },
              actions: [],
              links: [],
              history: null,
              nextCursor: null,
              basis,
              disclosure: "CURRENT",
            },
          });
        }
        if (endpoint.endsWith("people.requests")) {
          return response({
            kind: "SUCCEEDED",
            document: {
              screen: {
                regions: [],
              },
              subject: { kind: "LIST" },
              actions: [],
              links: [],
              history: null,
              nextCursor: null,
              basis,
              disclosure: "CURRENT",
            },
          });
        }
        if (endpoint.endsWith("operation.preview")) {
          const operationExecuteRequest = JSON.parse(
            requestText(options?.body),
          ) as RequestByEndpoint["operation.execute"];
          previews.push(operationExecuteRequest);
          return response(
            {
              kind: "REJECTED",
              rejection: {
                kind: "REFUSED",
                advice: {
                  message: {
                    messageId: "diagnostic.RESOURCE_UNAVAILABLE",
                    arguments: [],
                  },
                  action: "ASK_FOR_ACCESS",
                },
              },
            },
            operationExecuteRequest.operationId,
          );
        }
        throw new Error(`Unexpected endpoint ${endpoint}`);
      }),
    ),
  );
  navigate("/people", true);
  render(workspace("owner-a", admitting));
  await openPersonEditor();
  expect(
    screen.getByRole("textbox", {
      name: "Sign-in provider",
    }),
  ).toHaveValue("https://issuer.example/");
  await userEvent.type(
    screen.getByRole("textbox", {
      name: "Sign-in ID",
    }),
    "new-principal",
  );
  await userEvent.type(
    screen.getByRole("textbox", {
      name: "Name",
    }),
    "Core-authored person",
  );
  await userEvent.click(
    screen.getByRole("radio", {
      name: "Case reader",
    }),
  );
  await userEvent.click(screen.getByRole("radio", { name: "All cases" }));
  await userEvent.click(
    screen.getByRole("button", {
      name: "Review changes",
    }),
  );
  await waitFor(() => {
    expect(previews).toHaveLength(1);
  });
  expect(previews[0]).toMatchObject({
    task: "people.admit",
    binding: { kind: "PEOPLE", expectedRevision: 0 },
    inputs: {
      "input:principal.kind": "HUMAN",
      "input:principal.issuer": "https://issuer.example/",
      "input:principal.subject": "new-principal",
      "input:profile.displayName": "Core-authored person",
      "input:grants": [{ "input:role": "CASE_READER", "input:scope": { kind: "INSTALLATION" } }],
    },
  });
});
