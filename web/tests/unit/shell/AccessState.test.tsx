import {
  installationActions,
  requesterLinks,
  activeRequester,
} from "../../support/human-requester.fixtures";
import { act } from "@testing-library/react";

import { DisclosureRefreshDriver } from "../../support/people-dialog.fixtures";
import { humanReadReply } from "../../support/human-read-reply.fixtures";
import userEvent from "@testing-library/user-event";
import { expect, it } from "vitest";
import { render, screen } from "../../support/presentation-test-support";
import { mockEndpoint } from "../../support/endpoint-mocks";
import { Dashboard } from "../../../src/shell/Dashboard";
import type { RequesterDocument } from "../../../src/protocol/types";
const inactive: ReadonlyArray<RequesterDocument> = [
  {
    subject: {
      kind: "REQUESTER",
      state: "NOT_REGISTERED",
      installationId: null,
      actorId: null,
      authorityVersion: null,
    },
    actions: [],
    links: [],
    history: null,
    nextCursor: null,
    screen: {
      regions: [
        {
          role: "NOTICE",
          content: {
            kind: "NOTICE",
            notices: [
              {
                messageId: "label.accessRequested",
                tone: "INFO",
                reason: { kind: "TEXT", value: "PRIVATE_NOTICE_CANARY" },
              },
            ],
          },
        },
        {
          role: "IDENTITY",
          titleId: "label.accessPending",
          content: {
            kind: "ENTRIES",
            entries: [
              {
                key: "subject",
                labelId: "field.principal.subject.label",
                prominence: "DETAIL",
                value: { kind: "IDENTIFIER", value: "own-account" },
              },
              {
                key: "hint",
                labelId: "label.details",
                prominence: "PRIMARY",
                value: { kind: "TEXT", value: "IdP hint" },
              },
            ],
          },
        },
      ],
    },
    basis: { kind: "UNAVAILABLE" },
    disclosure: "CURRENT",
  },
  {
    subject: {
      kind: "REQUESTER",
      state: "NO_ROLES",
      authorityVersion: null,
      installationId: "90000000-0000-4000-8000-000000000001",
      actorId: "10000000-0000-4000-8000-000000000001",
    },
    actions: [],
    links: [],
    history: null,
    nextCursor: null,
    screen: {
      regions: [
        {
          role: "IDENTITY",
          titleId: "label.accessPending",
          content: {
            kind: "ENTRIES",
            entries: [
              {
                key: "self",
                labelId: "label.account",
                prominence: "PRIMARY",
                value: { kind: "PARTY", value: "Registered name" },
              },
            ],
          },
        },
      ],
    },
    basis: { kind: "UNAVAILABLE" },
    disclosure: "CURRENT",
  },
  {
    subject: {
      kind: "REQUESTER",
      state: "DISABLED",
      authorityVersion: null,
      installationId: null,
      actorId: "10000000-0000-4000-8000-000000000001",
    },
    actions: [],
    links: [],
    history: null,
    nextCursor: null,
    screen: {
      regions: [
        {
          role: "IDENTITY",
          titleId: "label.accessDisabled",
          content: {
            kind: "ENTRIES",
            entries: [
              {
                key: "self",
                labelId: "label.account",
                prominence: "PRIMARY",
                value: { kind: "PARTY", value: "Disabled name" },
              },
            ],
          },
        },
      ],
    },
    basis: { kind: "UNAVAILABLE" },
    disclosure: "CURRENT",
  },
];
it.each(inactive)(
  "shows caller-owned $subject.state guidance and performs no resource reads",
  async (requester) => {
    mockEndpoint("context").mockResolvedValue({
      kind: "outcome",
      status: 200,
      value: {
        ...humanReadReply("context", requester),
      },
    });
    const cases = mockEndpoint("work.views");
    const directory = mockEndpoint("people.list");
    const view = render(<Dashboard />);
    expect(await screen.findByRole("heading", { level: 1 })).toHaveTextContent(
      requester.subject.state === "DISABLED"
        ? "This account is disabled"
        : "You don’t have access yet",
    );
    expect(cases).not.toHaveBeenCalled();
    expect(directory).not.toHaveBeenCalled();
    expect(screen.getByRole("button", { name: "Sign out" })).toBeVisible();
    if (requester.subject.state === "NOT_REGISTERED") {
      expect(view.container).toHaveTextContent("own-account");
      expect(view.container).toHaveTextContent("Your request was recorded.");
      expect(view.container).toHaveTextContent("IdP hint");
    } else {
      expect(view.container).toHaveTextContent(
        requester.subject.state === "NO_ROLES" ? "Registered name" : "Disabled name",
      );
    }
  },
);

it.each(inactive)(
  "masks the previous $subject.state observation when Check access cannot reach the service",
  async (requester) => {
    mockEndpoint("context")
      .mockResolvedValueOnce({
        kind: "outcome",
        status: 200,
        value: {
          ...humanReadReply("context", requester),
        },
      })
      .mockResolvedValue({
        kind: "deliveryFailure",
        notice: { kind: "local", reason: "unreachable" },
        dispatched: false,
      });
    const cases = mockEndpoint("work.views");
    const directory = mockEndpoint("people.list");
    render(<Dashboard />);
    await screen.findByRole("heading", { level: 1 });
    if (requester.subject.state === "NOT_REGISTERED") {
      expect(screen.getByText("PRIVATE_NOTICE_CANARY")).toBeVisible();
    }
    await userEvent.setup().click(screen.getByRole("button", { name: "Check access" }));
    expect(await screen.findByRole("alert")).toHaveTextContent(
      "ClaimGrind could not be reached. Check your connection.",
    );
    expect(screen.queryByText("This account is disabled")).toBeNull();
    expect(screen.queryByText("You don’t have access yet")).toBeNull();
    expect(screen.queryByText("IdP hint")).toBeNull();
    expect(screen.queryByText("Registered name")).toBeNull();
    expect(screen.queryByText("Disabled name")).toBeNull();
    expect(screen.queryByText("own-account")).toBeNull();
    expect(screen.queryByText("PRIVATE_NOTICE_CANARY")).toBeNull();
    expect(cases).not.toHaveBeenCalled();
    expect(directory).not.toHaveBeenCalled();
  },
);

it("does not retain caller guidance after an explicit HUMAN refusal", async () => {
  mockEndpoint("context")
    .mockResolvedValueOnce({
      kind: "outcome",
      status: 200,
      value: humanReadReply("context", inactive[0]!),
    })
    .mockResolvedValue({
      kind: "outcome",
      status: 200,
      value: {
        representation: "HUMAN",
        outcome: {
          kind: "REJECTED",
          rejection: {
            kind: "REFUSED",
            advice: {
              message: { messageId: "diagnostic.RESOURCE_UNAVAILABLE", arguments: [] },
              action: "ASK_FOR_ACCESS",
            },
          },
        },
      },
    });
  render(<Dashboard />);
  await screen.findByRole("heading", { name: "You don’t have access yet" });
  await userEvent.setup().click(screen.getByRole("button", { name: "Check access" }));
  await screen.findByRole("alert");
  expect(screen.queryByRole("heading", { name: "You don’t have access yet" })).toBeNull();
  expect(screen.queryByText("IdP hint")).toBeNull();
  expect(screen.queryByText("own-account")).toBeNull();
});

it("does not revive active requester presentation or permissions after transport failure", async () => {
  mockEndpoint("context")
    .mockResolvedValueOnce({
      kind: "outcome",
      status: 200,
      value: {
        representation: "HUMAN",
        outcome: {
          kind: "SUCCEEDED",
          document: {
            ...activeRequester,
            actions: installationActions([]),
            links: requesterLinks([], []),
            screen: {
              regions: [
                {
                  role: "IDENTITY",
                  content: {
                    kind: "ENTRIES",
                    entries: [
                      {
                        key: "self",
                        labelId: "label.account",
                        prominence: "PRIMARY",
                        value: { kind: "TEXT", value: "ACTIVE_PREVIOUS_CANARY" },
                      },
                    ],
                  },
                },
              ],
            },
          },
        },
      },
    })
    .mockResolvedValue({
      kind: "deliveryFailure",
      notice: { kind: "local", reason: "unreachable" },
    });
  let invalidate: (() => void) | undefined;
  render(
    <>
      <DisclosureRefreshDriver
        capture={(next) => {
          invalidate = next;
        }}
      />
      <Dashboard />
    </>,
  );
  await screen.findByText("ACTIVE_PREVIOUS_CANARY");
  act(() => {
    invalidate!();
  });
  await screen.findByRole("alert");
  expect(screen.queryByText("ACTIVE_PREVIOUS_CANARY")).toBeNull();
  expect(screen.queryByRole("button", { name: "Check access" })).toBeNull();
});
