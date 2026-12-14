import { afterEach, expect, it, vi } from "vitest";
import userEvent from "@testing-library/user-event";
import { navigate } from "../../src/routing/navigation";
import { Dashboard } from "../../src/shell/Dashboard";
import { chooseOption } from "../support/choice-entry";
import { stubViewCounts } from "../support/dashboard-context.fixtures";
import { mockEndpoint } from "../support/endpoint-mocks";
import { humanReadHttpReply, humanReadReply } from "../support/human-read-reply.fixtures";
import { activeRequester, requesterLinks, viewRefusal } from "../support/human-requester.fixtures";
import { requestText } from "../support/transport-response.fixtures";
import { workBasis } from "../support/inputs";
import { act } from "@testing-library/react";
import { fireEvent, render, screen } from "../support/presentation-test-support";

const actorId = "10000000-0000-7000-8000-000000000001";
const caseId = "20000000-0000-7000-8000-000000000001";
const fromDate = "2026-11-04";
const throughDate = "2026-11-05";

const page = (recordedCase: string, nextCursor: string | null = null) =>
  humanReadHttpReply("disclosure.trail", {
    screen: {
      regions: [
        {
          role: "RESULTS",
          emptyId: "empty.disclosureTrail",
          content: {
            kind: "TABLE",
            rows:
              recordedCase === ""
                ? []
                : [
                    {
                      key: recordedCase,
                      values: [{ kind: "IDENTIFIER", value: recordedCase }],
                      actions: [],
                    },
                  ],
            columns: [
              {
                key: "caseId",
                labelId: "input.caseId.label",
                prominence: "PRIMARY",
                joins: null,
                isMoney: false,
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
    nextCursor,
    basis: { kind: "SNAPSHOT", observation: workBasis },
    disclosure: "CURRENT",
  });

const showTrail = (allowed: boolean) => {
  stubViewCounts();
  mockEndpoint("context").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: humanReadReply("context", {
      ...activeRequester,
      subject: {
        ...activeRequester.subject,
        ...(allowed ? {} : { viewRefusals: [viewRefusal("disclosure.trail", "AUDITOR")] }),
      },
      basis: { kind: "SNAPSHOT", observation: workBasis },
      links: allowed
        ? [
            {
              rel: "VIEW",
              labelId: "endpoint.disclosure.trail.label",
              link: { endpoint: "disclosure.trail", input: { limit: 50 } },
            },
          ]
        : requesterLinks(["OPERATIONS"], []),
    }),
  });
  navigate("/disclosure-trail", true);
  render(<Dashboard />);
};

afterEach(() => vi.unstubAllGlobals());

it("submits the applied trail filters on all pages and replaces results when filters change", async () => {
  const fetch = vi.fn<typeof globalThis.fetch>().mockImplementation((_path, options) => {
    const body = JSON.parse(requestText(options?.body)) as {
      actorId?: string;
      cursor?: string;
    };
    if (body.cursor === "older-events") {
      return Promise.resolve(page("older-case"));
    }
    if (body.actorId === actorId) {
      return Promise.resolve(page("selected-case", "older-events"));
    }
    return Promise.resolve(page("unfiltered-case"));
  });
  vi.stubGlobal("fetch", fetch);
  showTrail(true);
  const user = userEvent.setup();
  await screen.findByText("unfiltered-case");

  const picker = screen.getByRole("combobox", { name: "Account" });
  await user.click(picker);
  await user.paste(actorId);
  await chooseOption(user, picker, actorId);
  await act(async () => {
    // Let the directory debounce expire after accepting the localized ID option.
    await new Promise<void>((resolve) => {
      window.setTimeout(resolve, 350);
    });
  });
  await user.type(screen.getByRole("textbox", { name: "Case reference or ID" }), caseId);
  await chooseOption(user, screen.getByRole("combobox", { name: "Event kind" }), "CASE_READ");
  fireEvent.change(screen.getByLabelText("From business date"), { target: { value: fromDate } });
  fireEvent.change(screen.getByLabelText("Through business date"), {
    target: { value: throughDate },
  });
  await user.click(screen.getByRole("button", { name: "Apply filters" }));

  await screen.findByText("selected-case");
  expect(screen.queryByText("unfiltered-case")).toBeNull();
  await user.click(screen.getByRole("button", { name: "Load more" }));
  expect(await screen.findByText("older-case")).toBeVisible();
  expect(screen.getByText("selected-case")).toBeVisible();

  const actual = fetch.mock.calls.map(([path, options]) => {
    expect(path, requestText(options?.body)).toBe("/api/disclosure.trail");
    expect(options?.method).toBe("POST");
    return JSON.parse(requestText(options?.body)) as unknown;
  });
  const selection = { actorId, caseId, kind: "CASE_READ", fromDate, throughDate, limit: 50 };
  expect(actual).toEqual([{ limit: 50 }, selection, { ...selection, cursor: "older-events" }]);
});

it("shows a refusal for an unoffered trail and sends no query", async () => {
  const fetch = vi.fn<typeof globalThis.fetch>();
  vi.stubGlobal("fetch", fetch);
  showTrail(false);
  expect(await screen.findByRole("alert")).toHaveTextContent(
    "You need the Auditor role to use this feature. Ask an owner for access.",
  );
  expect(screen.queryByRole("link", { name: "Access and export log" })).toBeNull();
  expect(fetch).not.toHaveBeenCalled();
});

it("presents the declared empty state once with the shared observation footer", async () => {
  vi.stubGlobal("fetch", vi.fn<typeof globalThis.fetch>().mockResolvedValueOnce(page("")));
  showTrail(true);
  const message = await screen.findByText("No access or export entries match this selection.");
  expect(message).toBeVisible();
  expect(screen.getAllByText("No access or export entries match this selection.")).toHaveLength(1);
  expect(screen.queryByText("No recorded events match.")).toBeNull();
  expect(screen.getByRole("button", { name: "Refresh" })).toBeVisible();
});
