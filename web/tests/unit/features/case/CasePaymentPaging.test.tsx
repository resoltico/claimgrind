import { useEndpointCache } from "../../../../src/hooks/EndpointProvider";
import { act } from "react";
import { rowActions, selectRowAction } from "../../../support/workspace-actions";
import { operationAffordance } from "../../../support/affordances.fixtures";
import { afterEach, expect, it, vi } from "vitest";
import userEvent from "@testing-library/user-event";
import { moneyText, render, screen, waitFor } from "../../../support/presentation-test-support";
import { requestText } from "../../../support/transport-response.fixtures";
import { current as source } from "../../../support/operation-form.fixtures";
import { workBasis } from "../../../support/inputs";
import type { CurrentCase } from "../../../../src/protocol/types";
import type { HumanDocument, Region } from "@contracts/client";
import { PaymentsOnPage } from "../../../support/case-payments.fixtures";
type Handle = { paymentId: string; removalOffered: boolean };
const ids = [
  "10000000-0000-7000-8000-000000000101",
  "10000000-0000-7000-8000-000000000102",
  "10000000-0000-7000-8000-000000000103",
];
const older = "10000000-0000-7000-8000-000000000110";
const other = "10000000-0000-7000-8000-000000000111";
const last = "10000000-0000-7000-8000-000000000112";
const table = (handles: ReadonlyArray<Handle>, currency: string, firstAmount: number): Region => ({
  role: "PAYMENTS",
  titleId: "label.payments",
  count: { kind: "payments", value: 55 },
  content: {
    kind: "TABLE",
    columns: [
      {
        key: "paidAmount",
        labelId: "field.paidAmount.label",
        prominence: "PRIMARY",
        joins: null,
        isMoney: true,
      },
    ],
    rows: handles.map((handle, index) => ({
      key: handle.paymentId,
      actions: handle.removalOffered
        ? [
            operationAffordance("case.removePayment", {
              kind: "PAYMENT",
              target: { kind: "ID", caseId: source.subject.caseId },

              paymentId: handle.paymentId,
            }),
          ]
        : [],
      values: [
        {
          kind: "MONEY",
          amount: String(firstAmount + index),
          currency,
          displayScale: 2,
        },
      ],
    })),
  },
});
const preview = ids.map((paymentId) => ({
  paymentId,
  removalOffered: true,
}));
const region = table(preview, "EUR", 1);
const current: CurrentCase = {
  ...source,
  screen: {
    regions: [region],
  },
  subject: { ...source.subject, revision: 7 },
  actions: source.actions.filter((action) =>
    new Set<string>(["case.removePayment"]).has(action.task),
  ),
};
const reply = (
  handles: ReadonlyArray<Handle>,
  cursor: string | null,
  revision = 7,
  disclosure: "CURRENT" | "ERASED" = "CURRENT",
) => {
  const document: HumanDocument = {
    screen: {
      regions: disclosure === "ERASED" ? [] : [table(handles, "USD", 41)],
    },
    subject: { kind: "CASE", caseId: current.subject.caseId, revision, workRevision: 0 },
    actions: [],
    links: [],
    history: null,
    nextCursor: cursor,
    basis: {
      kind: "SNAPSHOT",
      observation: workBasis,
    },
    disclosure,
  };
  const value = {
    representation: "HUMAN",
    outcome: {
      kind: "SUCCEEDED",
      document,
    },
  };
  return new Response(JSON.stringify(value), {
    status: 200,
    headers: {
      "Content-Type": "application/json",
    },
  });
};
afterEach(() => {
  vi.unstubAllGlobals();
});
it("expands a bounded preview using Core cursors and binds older-row removal to its supplied handle", async () => {
  const user = userEvent.setup();
  const fetch = vi
    .fn<typeof globalThis.fetch>()
    .mockResolvedValueOnce(
      reply(
        [
          {
            paymentId: older,
            removalOffered: true,
          },
          {
            paymentId: other,
            removalOffered: false,
          },
        ],
        "core-payment-cursor",
      ),
    )
    .mockResolvedValueOnce(
      reply(
        [
          {
            paymentId: last,
            removalOffered: true,
          },
        ],
        null,
      ),
    );
  vi.stubGlobal("fetch", fetch);
  const onAct = vi.fn();
  const onChanged = vi.fn();
  render(<PaymentsOnPage region={region} current={current} onAct={onAct} onChanged={onChanged} />);
  expect(fetch).not.toHaveBeenCalled();
  expect(screen.getByText(moneyText("3.00 EUR"))).toBeVisible();
  await user.click(
    screen.getByRole("button", {
      name: "Show all payments",
    }),
  );
  await screen.findByText(moneyText("41.00 USD"));
  expect(screen.queryByText(moneyText("3.00 EUR"))).not.toBeInTheDocument();
  expect(rowActions(screen.getByRole("row", { name: /41[.]00 USD/u }))).toBeVisible();
  expect(JSON.parse(requestText(fetch.mock.calls[0]?.[1]?.body))).toEqual({
    target: {
      kind: "ID",
      caseId: current.subject.caseId,
    },
  });
  expect(fetch.mock.calls[0]?.[1]?.headers).toMatchObject({
    "ClaimGrind-Representation": "HUMAN",
  });
  await user.click(
    screen.getByRole("button", {
      name: "Next page",
    }),
  );
  await waitFor(() => {
    expect(fetch).toHaveBeenCalledTimes(2);
  });
  expect(JSON.parse(requestText(fetch.mock.calls[1]?.[1]?.body))).toEqual({
    target: {
      kind: "ID",
      caseId: current.subject.caseId,
    },
    cursor: "core-payment-cursor",
  });
  const [, lastRow] = await waitFor(() => {
    expect(screen.getByRole("button", { name: "Next page" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Previous page" })).toBeEnabled();
    return screen.getAllByRole("row");
  });
  await selectRowAction(user, lastRow!, "Remove payment entry");
  expect(onAct).toHaveBeenCalledWith(
    expect.objectContaining<{ task: string; binding: unknown }>({
      task: "case.removePayment",
      binding: expect.objectContaining({ paymentId: last }),
    }),
    expect.any(String),
  );
  expect(onChanged).not.toHaveBeenCalled();
});
it("masks earlier payment rows on an erased continuation and refreshes the case disclosure", async () => {
  const user = userEvent.setup();
  vi.stubGlobal(
    "fetch",
    vi
      .fn<typeof globalThis.fetch>()
      .mockResolvedValueOnce(
        reply(
          [
            {
              paymentId: older,
              removalOffered: true,
            },
          ],
          "issued",
        ),
      )
      .mockResolvedValueOnce(reply([], null, 8, "ERASED")),
  );
  const onChanged = vi.fn();
  render(
    <PaymentsOnPage region={region} current={current} onAct={vi.fn()} onChanged={onChanged} />,
  );
  await user.click(
    screen.getByRole("button", {
      name: "Show all payments",
    }),
  );
  await screen.findByText(moneyText("41.00 USD"));
  await user.click(
    screen.getByRole("button", {
      name: "Next page",
    }),
  );
  await waitFor(() => {
    expect(onChanged).toHaveBeenCalled();
  });
  expect(screen.queryByText(moneyText("41.00 USD"))).not.toBeInTheDocument();
  expect(
    screen.queryByRole("button", {
      name: /^Actions for /u,
    }),
  ).not.toBeInTheDocument();
});
it("refuses to expose payment rows from a newer case version until its current document is refreshed", async () => {
  const user = userEvent.setup();
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof globalThis.fetch>().mockResolvedValueOnce(
      reply(
        [
          {
            paymentId: older,
            removalOffered: true,
          },
        ],
        null,
        8,
      ),
    ),
  );
  const onChanged = vi.fn();
  render(
    <PaymentsOnPage region={region} current={current} onAct={vi.fn()} onChanged={onChanged} />,
  );
  await user.click(
    screen.getByRole("button", {
      name: "Show all payments",
    }),
  );
  await waitFor(() => {
    expect(onChanged).toHaveBeenCalled();
  });
  expect(screen.queryByText(moneyText("41.00 USD"))).not.toBeInTheDocument();
  expect(
    screen.queryByRole("button", {
      name: /^Actions for /u,
    }),
  ).not.toBeInTheDocument();
});

it("keeps the unfolded list and its page through a mask, and starts a new unfolding at the first page", async () => {
  const user = userEvent.setup();
  const pages: Record<string, () => Response> = {
    first: () => reply([{ paymentId: older, removalOffered: true }], "second"),
    second: () => reply([{ paymentId: last, removalOffered: true }], null),
  };
  const asked: (string | undefined)[] = [];
  let revision = 7;
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof globalThis.fetch>().mockImplementation((_address, request) => {
      const { cursor } = JSON.parse(requestText(request?.body)) as { cursor?: string };
      asked.push(cursor);
      return Promise.resolve(
        revision === 7
          ? pages[cursor ?? "first"]!()
          : reply([{ paymentId: older, removalOffered: true }], "second", revision),
      );
    }),
  );
  let endpoints: ReturnType<typeof useEndpointCache> = null;
  const Page = ({ masked = false }: { masked?: boolean }) => {
    endpoints = useEndpointCache();
    return (
      <PaymentsOnPage
        masked={masked}
        region={region}
        current={{ ...current, subject: { ...current.subject, revision } }}
        onAct={vi.fn()}
        onChanged={vi.fn()}
      />
    );
  };
  const view = render(<Page />);
  const unfold = () => user.click(screen.getByRole("button", { name: "Show all payments" }));
  await unfold();
  await user.click(await screen.findByRole("button", { name: "Next page" }));
  await screen.findByText("Page 2");

  act(() => {
    endpoints!.maskDisplay();
    view.rerender(<Page masked />);
  });
  expect(screen.queryByRole("group", { name: "Pages" })).toBeNull();
  view.rerender(<Page />);
  await screen.findByText("Page 2");
  expect(asked).toEqual([undefined, "second", "second"]);

  // The removal of a payment changes the case, which folds the list.
  revision = 8;
  act(() => {
    endpoints!.invalidate();
    view.rerender(<Page />);
  });
  await unfold();
  await screen.findByText("Page 1");
  expect(asked.at(-1)).toBeUndefined();
});
