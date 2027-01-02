import { act, fireEvent } from "@testing-library/react";
import { beforeEach, expect, it, vi } from "vitest";
import { navigate } from "../../src/routing/navigation";
import { Dashboard } from "../../src/shell/Dashboard";
import { stubDashboardContext } from "../support/dashboard-context.fixtures";
import { getEndpointMock } from "../support/endpoint-mocks";
import { activeRequester } from "../support/human-requester.fixtures";
import { workBasis } from "../support/inputs";
import { render, TestSession, waitFor } from "../support/presentation-test-support";
import { workViewsDocument } from "../support/view-counts.fixtures";

const access = (actorId = activeRequester.subject.actorId) =>
  ({
    kind: "outcome",
    status: 200,
    value: {
      representation: "HUMAN",
      outcome: {
        kind: "SUCCEEDED",
        document: {
          ...activeRequester,
          subject: { ...activeRequester.subject, actorId },
          basis: { kind: "SNAPSHOT", observation: workBasis },
        },
      },
    },
  }) as const;
const counts = () =>
  ({
    kind: "outcome",
    status: 200,
    value: {
      representation: "HUMAN",
      outcome: { kind: "SUCCEEDED", document: workViewsDocument() },
    },
  }) as const;

const address = () => location.pathname + location.search;
const close = () => document.querySelector<HTMLButtonElement>("[data-return-workspace]");
const settings = () => document.querySelector("#settings-page");
const accessKnown = () =>
  waitFor(() => {
    expect(document.querySelector('.workspace-sidebar a[href="/cases"]')).not.toBeNull();
  });
const openSettings = async () => {
  act(() => {
    navigate("/settings");
  });
  await waitFor(() => {
    expect(settings()).not.toBeNull();
  });
};
const session = (epoch: number) => (
  <TestSession epoch={epoch} credential={`session-${epoch}`}>
    <Dashboard />
  </TestSession>
);

beforeEach(() => {
  vi.stubGlobal(
    "fetch",
    vi.fn(
      () =>
        new Promise<Response>(() => {
          /* never settles */
        }),
    ),
  );
  stubDashboardContext();
});

it.each([
  { page: "/cases?view=ALL", returns: "/cases?view=ALL" },
  // The address without a view gets its default only once its page is shown again.
  { page: "/cases", returns: "/cases?view=NEEDS_ATTENTION" },
  { page: "/reminders", returns: "/reminders?view=PENDING" },
  { page: "/nowhere", returns: "/nowhere" },
  { page: "/cases/new", returns: "/cases/new" },
])(
  "leads back to $page from Settings opened before access was known",
  async ({ page, returns }) => {
    const requester = Promise.withResolvers<ReturnType<typeof access>>();
    const context = getEndpointMock("context").mockReturnValue(requester.promise);
    navigate(page, true);
    render(<Dashboard />);
    await waitFor(() => {
      expect(context).toHaveBeenCalled();
    });
    // No page offers anything to type in yet, so opening Settings now can lose no entry.
    expect(document.querySelector("main :is(input, textarea, select)")).toBeNull();
    await openSettings();
    const button = close();
    expect(button).toBeVisible();
    await act(async () => {
      requester.resolve(access());
      await requester.promise;
    });
    await accessKnown();
    expect(address()).toBe("/settings");
    expect(close()).toBe(button);
    fireEvent.click(close()!);
    await waitFor(() => {
      expect(address()).toBe(returns);
    });
    expect(settings()).toBeNull();
  },
);

it("leads back to an unknown address from Settings opened with access long known", async () => {
  navigate("/nowhere?keep=1", true);
  render(<Dashboard />);
  await accessKnown();
  await openSettings();
  expect(close()).toBeVisible();
  fireEvent.click(close()!);
  await waitFor(() => {
    expect(document.querySelector("#missing-page-title")).toBeVisible();
  });
  expect(address()).toBe("/nowhere?keep=1");
});

it("stays in Settings when the views of the reminders behind it arrive", async () => {
  const views = Promise.withResolvers<ReturnType<typeof counts>>();
  const reply = getEndpointMock("work.views").mockReturnValue(views.promise);
  navigate("/reminders", true);
  render(<Dashboard />);
  await accessKnown();
  await waitFor(() => {
    expect(reply).toHaveBeenCalled();
  });
  await openSettings();
  await act(async () => {
    views.resolve(counts());
    await views.promise;
  });
  await waitFor(() => {
    expect(document.querySelector(".workspace-sidebar")).toHaveTextContent("Reminders");
  });
  expect(address()).toBe("/settings");
  fireEvent.click(close()!);
  await waitFor(() => {
    expect(address()).toBe("/reminders?view=PENDING");
  });
});

it("keeps the way back when the same person signs in again behind Settings", async () => {
  navigate("/cases?view=ALL", true);
  const view = render(session(0));
  await accessKnown();
  await openSettings();
  view.rerender(session(1));
  await waitFor(() => {
    expect(getEndpointMock("context").mock.calls.at(-1)?.[0]).toBe("session-1");
  });
  await accessKnown();
  fireEvent.click(close()!);
  await waitFor(() => {
    expect(address()).toBe("/cases?view=ALL");
  });
});

it("never leads another person back to the page of the one before", async () => {
  navigate("/cases?view=ALL", true);
  const view = render(session(0));
  await accessKnown();
  await openSettings();
  expect(close()).toBeVisible();
  getEndpointMock("context").mockResolvedValue(access("10000000-0000-4000-8000-000000000002"));
  view.rerender(session(1));
  await waitFor(() => {
    expect(getEndpointMock("context").mock.calls.at(-1)?.[0]).toBe("session-1");
  });
  await accessKnown();
  await waitFor(() => {
    expect(close()).toBeNull();
  });
  expect(settings()).toBeVisible();
  expect(address()).toBe("/settings");
});

it("does not call a page refused that was opened from an unknown address before access was known", async () => {
  getEndpointMock("context").mockReturnValue(
    new Promise(() => {
      /* never settles */
    }),
  );
  navigate("/nowhere", true);
  render(<Dashboard />);
  await waitFor(() => {
    expect(document.querySelector("#missing-page-title")).toBeVisible();
  });
  act(() => {
    navigate("/cases?view=ALL");
  });
  await waitFor(() => {
    expect(document.querySelector("#missing-page-title")).toBeNull();
  });
  expect(document.querySelector("#case-list-title")).toBeNull();
  expect(document.querySelector("#workspace-unavailable-title")).toBeNull();
});
