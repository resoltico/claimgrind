import type { PersonDocument } from "../../../../src/protocol/types";
import type { PrivateAnswer } from "../../../../src/hooks/usePrivateAnswer";
import { selectRowAction } from "../../../support/workspace-actions";
import { operationAffordance } from "../../../support/affordances.fixtures";
import { afterEach, expect, it, vi } from "vitest";
import userEvent from "@testing-library/user-event";
import { render, screen } from "../../../support/presentation-test-support";
import { PeopleGrants } from "../../../../src/features/people/PeopleGrants";
import type { HumanDocument } from "@contracts/client";
const actorId = "00000000-0000-4000-8000-000000000001";
const caseId = "00000000-0000-4000-8000-000000000002";
const document: HumanDocument = {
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
                value: "Core person caption Ω",
              },
            },
            {
              key: "responsibleCases",
              labelId: "label.responsibleCases",
              prominence: "SECONDARY",
              value: {
                kind: "TEXT",
                value: "Core responsibility caption Δ",
              },
            },
            {
              key: "other-count",
              labelId: "label.details",
              prominence: "SECONDARY",
              value: {
                kind: "COUNT",
                value: 17,
              },
            },
          ],
        },
      },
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
              key: "selected-grant",
              actions: [
                operationAffordance(
                  "people.revoke",
                  { kind: "PEOPLE", actorId, expectedRevision: 1 },
                  {
                    "input:role": "CASE_READER",
                    "input:scope": "CASE",
                    "field:caseReference": "PRIVATE-REFERENCE",
                  },
                  [],
                ),
              ],
              values: [
                {
                  kind: "TEXT",
                  value: "Core grant caption Ψ",
                },
              ],
            },
          ],
        },
      },
    ],
  },
  subject: { kind: "PERSON", actorId },
  actions: [
    operationAffordance(
      "people.revoke",
      { kind: "PEOPLE", actorId, expectedRevision: 1 },
      {},
      undefined,
      {},
    ),
  ],
  links: [
    {
      rel: "VIEW",
      labelId: "field.responsibleActor.label",
      link: {
        endpoint: "case.list",
        input: {
          limit: 20,
          view: "ALL",
          lifecycle: ["ACTIVE"],
          status: ["OPENED"],
          responsibleActor: actorId,
        },
      },
    },
  ],
  history: null,
  nextCursor: null,
  basis: {
    kind: "SNAPSHOT",
    observation: {
      observedAt: "2026-11-09T12:00:00.000000Z",
      businessDate: "2026-11-09",
      timeZone: "Etc/UTC",
    },
  },
  disclosure: "CURRENT",
};
const reply = (personDocument: unknown) => ({
  representation: "HUMAN",
  outcome: {
    kind: "SUCCEEDED",
    document: personDocument,
  },
});
const response = (personDocument: unknown) =>
  new Response(JSON.stringify(reply(personDocument)), {
    status: 200,
    headers: {
      "Content-Type": "application/json",
    },
  });
afterEach(() => vi.unstubAllGlobals());
it("renders an opaque Core person title and binds revoke/navigation to typed controls without a business DTO", async () => {
  vi.stubGlobal("fetch", vi.fn<typeof globalThis.fetch>().mockResolvedValue(response(document)));
  const revoke = vi.fn();
  const observed = vi.fn();
  render(
    <PeopleGrants
      actorId={actorId}
      onBack={vi.fn()}
      onDisclosureRefused={vi.fn()}
      onActor={observed}
      onRevoke={revoke}
    />,
  );
  await screen.findByRole("dialog", {
    name: "Core person caption Ω",
  });
  expect(screen.getByText("Core grant caption Ψ")).toBeVisible();
  const link = screen.getByRole("link", {
    name: /Core responsibility caption Δ/u,
  });
  const href = new URL(link.getAttribute("href")!, "https://example.test");
  expect(href.searchParams.get("view")).toBe("ALL");
  expect(href.searchParams.get("responsibleActor")).toBe(actorId);
  expect(href.searchParams.get("lifecycle")).toBe("ACTIVE");
  expect(href.searchParams.get("status")).toBe("OPENED");
  expect(
    screen.queryByRole("link", {
      name: /17/u,
    }),
  ).not.toBeInTheDocument();
  await selectRowAction(
    userEvent.setup(),
    screen.getByRole("row", { name: /Core grant caption/u }),
    "Revoke role",
  );
  expect(revoke).toHaveBeenCalledExactlyOnceWith(
    document.screen.regions.flatMap((region) =>
      region.content.kind === "TABLE"
        ? region.content.rows.flatMap((row) => row.actions ?? [])
        : [],
    )[0],
  );
  const [answer] = observed.mock.calls.at(-1) as [PrivateAnswer<PersonDocument>];
  expect(answer.read(({ subject }) => subject)).toEqual(document.subject);
});
it("does not publish a person document for a different requested actor", async () => {
  vi.stubGlobal("fetch", vi.fn<typeof globalThis.fetch>().mockResolvedValue(response(document)));
  const observed = vi.fn();
  render(
    <PeopleGrants
      actorId={caseId}
      onBack={vi.fn()}
      onDisclosureRefused={vi.fn()}
      onActor={observed}
    />,
  );
  await screen.findByRole("alert");
  expect(screen.queryByText("Core person caption Ω")).not.toBeInTheDocument();
  expect(observed).not.toHaveBeenCalled();
});
