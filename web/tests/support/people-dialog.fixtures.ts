import { useLayoutEffect } from "react";
import { useEndpointCache } from "../../src/hooks/EndpointProvider";
import userEvent from "@testing-library/user-event";
import { screen, waitFor, within } from "@testing-library/react";

/** Enter through the offered People action; no operation editor exists before this consent. */
export const openPersonEditor = async () => {
  const user = userEvent.setup();
  await waitFor(() => {
    if (screen.queryByRole("dialog", { hidden: true }) !== null) {
      throw new Error(
        "The previous dialog must release the directory before opening account actions.",
      );
    }
  });
  const trigger = await screen.findByRole<HTMLButtonElement>("button", { name: "Add account" });
  await waitFor(() => {
    if (trigger.disabled) {
      throw new Error("The directory must admit account actions before opening the menu.");
    }
  });
  await user.click(trigger);
  await user.click(await screen.findByRole("menuitem", { name: "Add from access request" }));
  return screen.findByRole("dialog", { name: "Add from access request" });
};

export const chooseAdmissionRole = async () => {
  const user = userEvent.setup();
  await user.click(screen.getByRole("radio", { name: "Case reader" }));
  await user.click(screen.getByRole("radio", { name: "All cases" }));
};

/** The person dialog has both a header and footer Close action. */
export const closePersonDetails = async () => {
  const user = userEvent.setup();
  const dialog = screen.getByRole("dialog");
  const close = within(dialog).getAllByRole("button", { name: "Close" })[0]!;
  close.focus();
  await user.click(close);
  await waitFor(() => {
    if (screen.queryByRole("dialog") !== null) {
      throw new Error("Person details must close before returning to the directory.");
    }
  });
};

/** Exercise external cache invalidation without clicking the inert directory behind a dialog. */
export const DisclosureRefreshDriver = ({
  capture,
}: {
  capture: (invalidate: () => void) => void;
}) => {
  const cache = useEndpointCache();
  useLayoutEffect(() => {
    if (cache === null) {
      throw new Error("Disclosure refresh requires the real endpoint provider.");
    }
    capture(cache.invalidate);
  }, [cache, capture]);
  return null;
};
