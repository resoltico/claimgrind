import { requestText } from "../../../support/transport-response.fixtures";
import { afterEach, expect, it, vi } from "vitest";
import userEvent from "@testing-library/user-event";
import { render, screen, waitFor } from "../../../support/presentation-test-support";
import { WorklistFilters } from "../../../../src/features/work/worklist/WorklistFilters";
import { SearchablePeople } from "../../../support/people-listing.fixtures";

afterEach(() => vi.unstubAllGlobals());
it("renders semantic worklist sets as independent Core-labelled checkboxes", async () => {
  const change = vi.fn();
  render(
    <WorklistFilters query={{ lifecycle: ["ACTIVE"], progress: ["DECIDED"] }} onChange={change} />,
  );
  await userEvent.click(
    screen.getByRole("button", { name: /^(?:More filters|Filters \(\d+\))$/u }),
  );
  const active = screen.getByRole("checkbox", { name: "Active" });
  expect(active).toBeChecked();
  await userEvent.click(active);
  await userEvent.click(screen.getByRole("checkbox", { name: "Voided" }));
  expect(change).not.toHaveBeenCalled();
  await userEvent.click(screen.getByRole("button", { name: "Apply filters" }));
  expect(change).toHaveBeenCalledExactlyOnceWith({ lifecycle: ["VOIDED"], progress: ["DECIDED"] });
});
it("takes role choices from the semantic people query and sends only authored filters", async () => {
  const fetch = vi.fn<typeof globalThis.fetch>().mockImplementation(() =>
    Promise.resolve(
      new Response(
        JSON.stringify({
          representation: "HUMAN",
          outcome: {
            kind: "SUCCEEDED",
            document: {
              screen: { regions: [] },
              subject: { kind: "LIST" },
              actions: [],
              links: [],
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
            },
          },
        }),
        { status: 200, headers: { "Content-Type": "application/json" } },
      ),
    ),
  );
  vi.stubGlobal("fetch", fetch);
  render(
    <SearchablePeople
      onSelect={vi.fn()}
      onDisclosureRefused={vi.fn()}
      onDisclosureRestored={vi.fn()}
    />,
  );
  await userEvent.type(screen.getByRole("searchbox"), "Authored filter Ω");
  await userEvent.click(screen.getByRole("combobox", { name: /role/iu }));
  await userEvent.click(screen.getByRole("option", { name: "Case reader" }));
  await userEvent.type(screen.getByRole("searchbox"), "{Enter}");
  await waitFor(() => {
    expect(JSON.parse(requestText(fetch.mock.calls.at(-1)?.[1]?.body))).toEqual({
      text: "Authored filter Ω",
      role: "CASE_READER",
      limit: 50,
    });
  });
});

it("does not display the previous selection's applied order while editing the view", async () => {
  const change = vi.fn();
  render(
    <WorklistFilters
      query={{ view: "ALL" }}
      effectiveOrder="RECENT"
      allInDialog
      onChange={change}
    />,
  );
  await userEvent.click(screen.getByRole("button", { name: /filters/iu }));
  const order = screen.getByRole("combobox", { name: /order/iu });
  expect(order).toHaveTextContent("Recently changed");
  await userEvent.click(screen.getByRole("combobox", { name: /case view/iu }));
  await userEvent.click(screen.getByRole("option", { name: "Needs attention" }));
  expect(order).toHaveTextContent("View default");
  await userEvent.click(order);
  await userEvent.click(screen.getByRole("option", { name: "Case reference" }));
  expect(order).toHaveTextContent("Case reference");
  await userEvent.click(screen.getByRole("button", { name: "Apply filters" }));
  expect(change).toHaveBeenCalledExactlyOnceWith({ view: "NEEDS_ATTENTION", order: "REFERENCE" });
});
