import { markSignedOut } from "../../src/routing/signInAttempt";
import { localNotice } from "../../src/protocol/notices";
import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, expect, it, vi } from "vitest";
import type { SessionState } from "../../src/session/useSession";

afterEach(() => vi.resetModules());

const renderState = async (state: SessionState) => {
  vi.resetModules();
  vi.doMock("../../src/session/useSession", () => ({
    useSession: () => ({
      state,
      logout: vi.fn(),
      refreshAfterTermination: vi.fn(),
      refresh: vi.fn(),
      end: { phase: { kind: "OPEN" }, confirm: vi.fn() },
    }),
  }));
  const { stubDashboardContext } = await import("../support/dashboard-context.fixtures");
  stubDashboardContext();
  const { installLanguage } = await import("../../src/presentation/languageCatalog");
  const { coreCatalogs, chromeCatalogs } = await import("../support/authored-catalogs");
  installLanguage("en", coreCatalogs.en, chromeCatalogs.en);
  const { App } = await import("../../src/shell/App");
  const { PresentationProvider } = await import("../../src/presentation/PresentationProvider");
  return render(
    <PresentationProvider>
      <App />
    </PresentationProvider>,
  );
};

it("renders loading and refreshable session failures", async () => {
  const loading = await renderState({ kind: "loading", epoch: 0 });
  expect(await screen.findByText("Loading session…")).toBeVisible();
  loading.unmount();
  await renderState({ kind: "failure", message: localNotice("unreachable"), epoch: 1 });
  expect(await screen.findByRole("alert")).toHaveTextContent(
    "ClaimGrind could not be reached. Check your connection.",
  );
  await userEvent.setup().click(screen.getByRole("button", { name: "Try again" }));
});

it("renders signed-out, rejected and authenticated dashboard paths", async () => {
  markSignedOut();
  const anonymous = await renderState({ kind: "anonymous", token: null, message: null, epoch: 2 });
  expect(await screen.findByRole("link", { name: "Sign in again" })).toHaveAttribute(
    "href",
    "/auth/login?language=en",
  );
  anonymous.unmount();
  window.sessionStorage.clear();
  const rejected = await renderState({
    kind: "anonymous",
    token: "anonymous",
    message: localNotice("invalidSession"),
    epoch: 3,
  });
  expect(await screen.findByRole("alert")).toHaveTextContent(
    "Your session could not be read. Sign in again.",
  );
  expect(await screen.findByRole("link", { name: "Sign in" })).toHaveAttribute(
    "href",
    "/auth/login?language=en",
  );
  rejected.unmount();
  await renderState({ kind: "authenticated", token: "token", epoch: 4 });
  expect(await screen.findByRole("heading", { name: "Cases" })).toBeVisible();
  expect(screen.queryByText("Loading application…")).toBeNull();
});
