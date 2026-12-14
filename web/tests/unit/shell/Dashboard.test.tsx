import {
  installationActions,
  requesterLinks,
  activeRequester,
  viewRefusal,
} from "../../support/human-requester.fixtures";
import { navigate } from "../../../src/routing/navigation";
import { stubWorklistSummary } from "../../support/worklist-summary.fixtures";

import { mockEndpoint } from "../../support/endpoint-mocks";
import { wireReply } from "../../support/reply.fixtures";
import { stubDashboardContext } from "../../support/dashboard-context.fixtures";
import { fillRegistrationInputs } from "../../support/registration-inputs.fixtures";
import { render, screen, waitFor } from "../../support/presentation-test-support";
import userEvent from "@testing-library/user-event";
import { beforeEach, expect, it, vi } from "vitest";
import { Dashboard } from "../../../src/shell/Dashboard";
import { endpointResponse } from "../../support/transport-response.fixtures";
import { act } from "@testing-library/react";
import type { ActiveRequester } from "../../../src/hooks/useRequesterContext";

beforeEach(() => {
  vi.stubGlobal("fetch", vi.fn());
  stubDashboardContext();
});

it("renders public product metadata while an authorized case read is pending", async () => {
  vi.mocked(globalThis.fetch).mockReturnValueOnce(
    new Promise<Response>(() => {
      /* never settles */
    }),
  );
  render(<Dashboard />);
  expect(screen.queryByText("Loading application…")).toBeNull();
  await waitFor(() => {
    expect(globalThis.fetch).toHaveBeenCalledWith("/api/case.list", expect.anything());
  });
  expect(screen.getByRole("link", { name: "ClaimGrind" })).toBeVisible();
});

it("locks navigation and logout while a reviewed mutation is dispatched", async () => {
  const user = userEvent.setup();
  const fetch = vi.mocked(globalThis.fetch);
  fetch.mockResolvedValueOnce(endpointResponse("case.list", wireReply("case.list")));
  fetch.mockReturnValueOnce(
    new Promise<Response>(() => {
      /* never settles */
    }),
  );
  render(<Dashboard />);
  await user.click(await screen.findByRole("link", { name: "Open a case" }));
  await waitFor(() => {
    expect(location.pathname).toBe("/cases/new");
  });
  await screen.findByRole("button", { name: "Review changes" });
  fillRegistrationInputs({
    caseReference: "CC-ZP97-3S50-SWQR-7D0E-16",
    incidentDate: "2026-09-09",
  });
  await user.click(screen.getByRole("button", { name: "Review changes" }));
  await waitFor(() => {
    expect(document.querySelector('.workspace-sidebar a[href="/cases"]')).toHaveAttribute(
      "aria-disabled",
      "true",
    );
  });
  expect(screen.queryByRole("button", { name: "Sign out" })).toBeNull();
  expect(document.querySelector(".account-menu")?.closest('[aria-hidden="true"]')).not.toBeNull();
  for (const close of screen.getAllByRole("button", { name: "Close" })) {
    expect(close).toBeDisabled();
  }
});

it("chooses an advertised workspace only for the default entry route", async () => {
  navigate("/", true);
  mockEndpoint("context").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: {
      representation: "HUMAN",
      outcome: {
        kind: "SUCCEEDED",
        document: {
          ...activeRequester,
          actions: installationActions([
            "people.register",
            "people.grant",
            "people.revoke",
            "people.enable",
            "people.disable",
          ]),
          links: requesterLinks(
            ["PEOPLE", "OPERATIONS"],
            ["people.register", "people.grant", "people.revoke", "people.enable", "people.disable"],
          ),
        },
      },
    },
  });
  mockEndpoint("people.list").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: wireReply("people.list"),
  });
  mockEndpoint("people.requests").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: wireReply("people.requests"),
  });
  render(<Dashboard />);
  expect(
    await screen.findByRole("heading", { name: "Accounts and access", level: 1 }),
  ).toBeVisible();
  expect(window.location.pathname).toBe("/people");
  expect(screen.queryByRole("heading", { name: "Cases", level: 1 })).toBeNull();
  expect(globalThis.fetch).not.toHaveBeenCalled();
});

beforeEach(() => {
  stubWorklistSummary();
});

it("preserves explicit unavailable deep links and discloses no alternative resource", async () => {
  navigate("/cases?view=recent", true);
  mockEndpoint("context").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: {
      representation: "HUMAN",
      outcome: {
        kind: "SUCCEEDED",
        document: {
          ...activeRequester,
          subject: {
            ...activeRequester.subject,
            viewRefusals: [viewRefusal("case.list", "CASE_READER")],
          },
          actions: installationActions(["people.list"]),
          links: requesterLinks(["PEOPLE"], ["people.list"]),
        },
      },
    },
  });
  render(<Dashboard />);
  expect(await screen.findByRole("alert")).toHaveTextContent(
    "You need the Case reader role to use this feature. Ask an owner for access.",
  );
  expect(window.location.pathname + window.location.search).toBe("/cases?view=recent");
  expect(globalThis.fetch).not.toHaveBeenCalled();
});

it("keeps a Case Reader on the known creation route and displays Core advice", async () => {
  navigate("/cases/new", true);
  vi.mocked(globalThis.fetch).mockResolvedValue(
    endpointResponse("case.list", wireReply("case.list")),
  );
  mockEndpoint("context").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: {
      representation: "HUMAN",
      outcome: {
        kind: "SUCCEEDED",
        document: {
          ...activeRequester,
          subject: {
            ...activeRequester.subject,
            caseOpenRefusal: viewRefusal("case.list", "CASE_REGISTRAR").advice,
          },
          actions: [],
          links: requesterLinks(["CASES"], ["case.list"]),
        },
      },
    },
  });
  render(<Dashboard />);
  expect(await screen.findByRole("alert")).toHaveTextContent(
    "You need the Case registrar role to use this feature. Ask an owner for access.",
  );
  expect(window.location.pathname).toBe("/cases/new");
  expect(screen.queryByText("Page not found")).not.toBeInTheDocument();
  expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  expect(globalThis.fetch).not.toHaveBeenCalledWith(
    expect.stringMatching(/\/api\/operation\.(preview|execute)$/u),
    expect.anything(),
  );
});

const maintenance = { messageId: "diagnostic.REGISTER_MAINTENANCE", arguments: [] } as const;
const maintenanceRequester: ActiveRequester = {
  ...activeRequester,
  screen: {
    regions: [
      {
        role: "NOTICE",
        content: { kind: "NOTICE", notices: [{ ...maintenance, tone: "WARNING" }] },
      },
    ],
  },
  subject: {
    ...activeRequester.subject,
    caseOpenRefusal: { message: maintenance, action: "READ_CURRENT" },
  },
  actions: [],
};
const observeRequester = (document: ActiveRequester) =>
  mockEndpoint("context").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: { representation: "HUMAN", outcome: { kind: "SUCCEEDED", document } },
  });
const refreshRequester = () => {
  act(() => {
    window.dispatchEvent(new Event("focus"));
  });
};

it.each(["during maintenance", "before maintenance"] as const)(
  "announces maintenance once for a creation route opened %s",
  async (entry) => {
    navigate("/cases/new", true);
    vi.mocked(globalThis.fetch).mockResolvedValue(
      endpointResponse("case.list", wireReply("case.list")),
    );
    const opening = entry === "before maintenance";
    observeRequester(opening ? activeRequester : maintenanceRequester);
    render(<Dashboard />);
    if (opening) {
      await screen.findByRole("dialog", { name: "Open a case" });
      observeRequester(maintenanceRequester);
      refreshRequester();
    }

    const warning = /Changes are paused for maintenance/u;
    const notices = await screen.findAllByText(warning);
    expect(notices).toHaveLength(1);
    expect(notices[0]?.closest('[role="status"]')).not.toBeNull();
    expect(screen.queryByRole("button", { name: "Review changes" })).not.toBeInTheDocument();
    expect(screen.queryByText("Page not found")).not.toBeInTheDocument();
    expect(location.pathname).toBe("/cases/new");
    expect(globalThis.fetch).not.toHaveBeenCalledWith(
      expect.stringMatching(/\/api\/operation\.(preview|execute)$/u),
      expect.anything(),
    );

    observeRequester(activeRequester);
    refreshRequester();
    expect(await screen.findByRole("dialog", { name: "Open a case" })).toBeVisible();
    expect(screen.queryByText(warning)).not.toBeInTheDocument();
  },
);

it("keeps distinct creation role advice visible during workspace maintenance", async () => {
  navigate("/cases/new", true);
  vi.mocked(globalThis.fetch).mockResolvedValue(
    endpointResponse("case.list", wireReply("case.list")),
  );
  observeRequester({
    ...maintenanceRequester,
    subject: {
      ...maintenanceRequester.subject,
      caseOpenRefusal: viewRefusal("case.list", "CASE_REGISTRAR").advice,
    },
  });
  render(<Dashboard />);
  expect(await screen.findByRole("alert")).toHaveTextContent(
    "You need the Case registrar role to use this feature. Ask an owner for access.",
  );
  expect(await screen.findAllByText(/Changes are paused for maintenance/u)).toHaveLength(1);
  expect(screen.queryByRole("button", { name: "Review changes" })).not.toBeInTheDocument();
  expect(globalThis.fetch).not.toHaveBeenCalledWith(
    expect.stringMatching(/\/api\/operation\.(preview|execute)$/u),
    expect.anything(),
  );
});
