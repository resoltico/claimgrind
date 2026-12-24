import userEvent from "@testing-library/user-event";
import { afterEach, expect, it, vi } from "vitest";
import { navigate } from "../../src/routing/navigation";
import { Dashboard } from "../../src/shell/Dashboard";
import { stubDashboardContext } from "../support/dashboard-context.fixtures";
import { getEndpointMock, mockEndpoint } from "../support/endpoint-mocks";
import { humanReadReply } from "../support/human-read-reply.fixtures";
import { workBasis } from "../support/inputs";
import { leaseClock } from "../support/lease-clock";
import { render, screen, waitFor } from "../support/presentation-test-support";

// The page reads this when its modules load: it is as narrow as a phone.
vi.hoisted(() => {
  window.matchMedia = (query) =>
    ({
      matches: query.includes("width"),
      media: query,
      addEventListener: () => undefined,
      removeEventListener: () => undefined,
    }) as unknown as MediaQueryList;
});
afterEach(() => {
  vi.restoreAllMocks();
});

it("keeps the filter panel and the dialog around it open over a refresh, and Escape closes one", async () => {
  const clock = leaseClock();
  stubDashboardContext();
  mockEndpoint("case.list").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: humanReadReply("case.list", {
      screen: { regions: [] },
      subject: { kind: "LIST" },
      actions: [],
      links: [],
      history: null,
      nextCursor: null,
      basis: { kind: "SNAPSHOT", observation: workBasis },
      disclosure: "CURRENT",
    }),
  });
  navigate("/cases?view=ALL", true);
  render(<Dashboard />);
  const user = userEvent.setup();
  await waitFor(() => {
    expect(document.querySelector('.worklist[aria-busy="false"]')).not.toBeNull();
  });
  await user.click(screen.getByRole("button", { name: "Filters" }));
  const outer = await screen.findByRole("dialog");
  const trigger = screen.getByRole("button", { name: "More filters" });
  trigger.focus();
  await user.keyboard("{Enter}");
  await waitFor(() => {
    expect(document.querySelectorAll("[role=dialog]")).toHaveLength(2);
  });
  const [, panel] = document.querySelectorAll("[role=dialog]");
  const reads = getEndpointMock("case.list").mock.calls.length;
  clock.pass(12_500);
  await waitFor(
    () => {
      expect(getEndpointMock("case.list").mock.calls.length).toBeGreaterThan(reads);
    },
    { timeout: 2_000 },
  );
  clock.pass(3_000);
  await new Promise((resolve) => {
    setTimeout(resolve, 1_200);
  });
  expect(outer.isConnected).toBe(true);
  expect(panel?.isConnected).toBe(true);
  await user.keyboard("{Escape}");
  await waitFor(() => {
    expect(document.querySelectorAll("[role=dialog]")).toHaveLength(1);
  });
  expect(outer.isConnected).toBe(true);
  await waitFor(() => {
    expect(trigger).toHaveFocus();
  });
});
