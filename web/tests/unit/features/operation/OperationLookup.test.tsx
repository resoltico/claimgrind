import userEvent from "@testing-library/user-event";
import { act } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import { OperationLookup } from "../../../../src/features/recovery/OperationLookup";
import { pendingLookup } from "../../../support/operation-lookup.fixtures";
import { render, screen, waitFor } from "../../../support/presentation-test-support";
import { definition, operationId } from "../../../support/service-ui.fixtures";
import { endpointResponse } from "../../../support/transport-response.fixtures";

const finalAt = "2026-11-07T10:10:00.000000Z";
afterEach(() => vi.unstubAllGlobals());

it("shows until when a pending operation may still be recorded, while access is confirmed", async () => {
  vi.stubGlobal(
    "fetch",
    vi.fn(() =>
      Promise.resolve(endpointResponse("operation.get", pendingLookup(operationId, finalAt).value)),
    ),
  );
  render(<OperationLookup definition={definition} />);
  // The region is on the page before its text, so that a screen reader announces the text.
  const region = screen.getByRole("status");
  expect(region.childNodes).toHaveLength(0);
  await userEvent.type(screen.getByRole("textbox"), operationId);
  await userEvent.click(screen.getByRole("button"));
  await waitFor(() => {
    expect(region.querySelector("time")).toHaveAttribute("datetime", finalAt);
  });
  expect(screen.getByRole("status")).toBe(region);
  // It is an answer, not an error.
  expect(screen.queryByRole("alert")).toBeNull();
  act(() => {
    window.dispatchEvent(new Event("offline"));
  });
  expect(document.querySelector(`time[datetime="${finalAt}"]`)).toBeNull();
});
