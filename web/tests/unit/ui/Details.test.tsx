import { act, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useLayoutEffect } from "react";
import { expect, it } from "vitest";
import { useEndpointCache } from "../../../src/hooks/EndpointProvider";
import type { PrivateView } from "../../../src/hooks/displayLease";
import { TechnicalDetails } from "../../../src/ui/TechnicalDetails";
import { render } from "../../support/presentation-test-support";

const opened = async (at = 0) => {
  await userEvent.click(screen.getAllByRole("button")[at]!);
  return screen.findByRole("dialog");
};

it("closes when its source leaves a page that waits for no answer", async () => {
  const view = render(<TechnicalDetails subject="operation">unknown</TechnicalDetails>);
  const dialog = await opened();
  expect(dialog).toHaveTextContent("unknown");
  view.rerender(<p>Recorded</p>);
  await waitFor(() => {
    expect(dialog.isConnected).toBe(false);
  });
});

it("waits for its source while a view has no answer, and closes when the answer lacks it", async () => {
  let answer: ReturnType<PrivateView["answer"]> = null;
  let answered = () => undefined as void;
  const Unanswered = () => {
    const cache = useEndpointCache()!;
    useLayoutEffect(() => {
      answered = () => {
        answer = { sent: { monotonic: performance.now(), wall: Date.now() }, facts: false };
        cache.viewsChanged();
      };
      return cache.registerView({
        key: "view",
        leads: false,
        answer: () => answer,
        refresh: () => Promise.resolve({ kind: "RENEWED" }),
      });
    }, [cache]);
    return null;
  };
  const source = <TechnicalDetails subject="operation">known</TechnicalDetails>;
  const view = render(source);
  const dialog = await opened();
  view.rerender(<Unanswered />);
  expect(dialog).toHaveTextContent("Loading…");
  view.rerender(
    <>
      <Unanswered />
      {source}
    </>,
  );
  expect(dialog).toHaveTextContent("known");
  view.rerender(<Unanswered />);
  expect(dialog).toHaveTextContent("Loading…");
  act(() => {
    answered();
  });
  await waitFor(() => {
    expect(dialog.isConnected).toBe(false);
  });
});

it.each([
  { place: 0, shows: "first", hides: "second" },
  { place: 1, shows: "second", hides: "first" },
])("shows only the $shows of two sources of the same details", async ({ place, shows, hides }) => {
  render(
    <>
      <TechnicalDetails subject="operation 1">first</TechnicalDetails>
      <TechnicalDetails subject="operation 1">second</TechnicalDetails>
    </>,
  );
  const dialog = await opened(place);
  expect(dialog).toHaveTextContent(shows);
  expect(dialog).not.toHaveTextContent(hides);
});
