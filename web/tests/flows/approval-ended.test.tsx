import { afterEach, expect, it, vi } from "vitest";
import { approvalWindowEnded } from "../../src/operation/approvalWindow";
import { chromeCatalogs, coreCatalogs } from "../support/authored-catalogs";
import { render, screen } from "../support/presentation-test-support";

const operationId = "10000000-0000-7000-8000-000000000001";
const open = async (address: string) => {
  window.history.replaceState(null, "", address);
  const close = vi.spyOn(window, "close").mockReturnValue(undefined);
  render(
    <main>
      <h1 id="approval-ended">Static text</h1>
    </main>,
  );
  vi.resetModules();
  const { installLanguage } = await import("../../src/presentation/languageCatalog");
  installLanguage("en", coreCatalogs.en, chromeCatalogs.en);
  await import("../../src/approvalEnded");
  return close;
};
afterEach(() => {
  window.history.replaceState(null, "", "/");
  vi.restoreAllMocks();
});

it("tells the waiting page which window came back, and closes itself", async () => {
  const waiting = approvalWindowEnded(operationId, new AbortController().signal);
  const close = await open(`/approval-ended.html#${operationId}`);
  expect(await waiting).toBe(true);
  expect(close).toHaveBeenCalledOnce();
  expect(await screen.findByText("Close this window and return to ClaimGrind.")).toBeVisible();
});

it("stays open and says so when the sign-in belongs to no change", async () => {
  const close = await open("/approval-ended.html");
  expect(await screen.findByText(/belongs to no waiting request/u)).toBeVisible();
  expect(close).not.toHaveBeenCalled();
});
