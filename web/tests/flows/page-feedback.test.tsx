import { mockEndpoint } from "../support/endpoint-mocks";
import { CaseTimeline } from "../../src/features/case/CaseTimeline";
import { afterEach, expect, it, vi } from "vitest";
import { render, screen } from "../support/presentation-test-support";
afterEach(() => {
  vi.restoreAllMocks();
});
it("a failed history read stops loading without inventing a successful empty page", async () => {
  mockEndpoint("case.timeline").mockResolvedValue({
    kind: "deliveryFailure",
    notice: {
      kind: "local",
      reason: "unreachable",
    },
    dispatched: false,
  });
  render(<CaseTimeline target={{ kind: "REFERENCE", caseReference: "SYNTHETIC" }} />);
  expect(await screen.findByRole("alert")).toBeVisible();
  expect(screen.queryByRole("status")).toBeNull();
  expect(screen.queryByText("No activity to show.")).toBeNull();
  expect(screen.queryByText("All results shown.")).toBeNull();
});
