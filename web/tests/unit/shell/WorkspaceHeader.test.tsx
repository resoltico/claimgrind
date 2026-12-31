import userEvent from "@testing-library/user-event";
import {
  installationActions,
  requesterLinks,
  activeRequester,
} from "../../support/human-requester.fixtures";
import {
  type ActiveRequester,
  RequesterContext,
  useRequesterContext,
} from "../../../src/hooks/useRequesterContext";

import { RecoveryProvider } from "../../../src/recovery/RecoveryContext";
import type { ComponentProps } from "react";
import { afterEach, expect, it, vi } from "vitest";
import { render, screen, testWorkspaceIdentity } from "../../support/presentation-test-support";
import { actorRefInput, workBasis } from "../../support/inputs";

import { Shell as Header } from "../../../src/shell/Shell";

const compact = vi.hoisted(() => ({ value: false }));
vi.mock("../../../src/hooks/useCompact", () => ({ useCompact: () => compact.value }));
afterEach(() => {
  compact.value = false;
});

const Shell = (props: Omit<ComponentProps<typeof Header>, "presentation">) => {
  const requester = useRequesterContext();
  return (
    <RecoveryProvider identity={requester === null ? null : testWorkspaceIdentity}>
      <Header {...props} presentation={requester?.screen ?? null} />
    </RecoveryProvider>
  );
};

it("shows only supplied account identity and keeps navigation independent from raw assignments", () => {
  const requester: ActiveRequester = {
    ...activeRequester,
    basis: { kind: "SNAPSHOT" as const, observation: workBasis },
    screen: {
      regions: [
        {
          role: "IDENTITY" as const,
          content: {
            kind: "ENTRIES" as const,
            entries: [
              {
                key: "self",
                labelId: "label.account",
                prominence: "PRIMARY",
                value: {
                  kind: "ACTOR",
                  value: actorRefInput({
                    displayName: { kind: "NAMED", value: "Supplied account name" },
                  }),
                },
              },
              {
                key: "roles",
                labelId: "field.role.label",
                prominence: "PRIMARY" as const,
                value: { kind: "CODES" as const, vocabulary: "role", tokens: ["OWNER"] },
              },
            ],
          },
        },
      ],
    },
    actions: installationActions([]),
    links: requesterLinks([], []),
  };
  const header = (
    <Shell route={{ screen: "cases", query: "" }} active="cases" views={[]} locked={false} />
  );
  const view = render(<RequesterContext value={requester}>{header}</RequesterContext>);
  expect(screen.getByRole("button", { name: /^Account(?: · |$)/u })).toHaveTextContent(
    "Supplied account name",
  );
  expect(screen.queryByLabelText("Roles")).toBeNull();
  expect(screen.queryByRole("link", { name: "Accounts and access" })).toBeNull();
  expect(screen.queryByRole("link", { name: "People history" })).toBeNull();
  expect(document.body).not.toHaveTextContent("https://issuer.example/");
  expect(document.body).not.toHaveTextContent(requester.subject.actorId);
  view.rerender(<RequesterContext value={null}>{header}</RequesterContext>);
  expect(screen.queryByLabelText("Roles")).toBeNull();
  expect(document.body).not.toHaveTextContent("Supplied account name");
});

it("offers named global Find from other screens and respects the lock", async () => {
  const launchFind = vi.fn();
  const header = (locked: boolean) => (
    <Shell
      route={{ screen: "reminders", query: "" }}
      active="reminders"
      views={["case.list"]}
      locked={locked}
      onFind={launchFind}
    />
  );
  const view = render(header(false));
  const trigger = screen.getByRole("button", { name: /^Find a case/u });
  expect(trigger).toBeEnabled();
  await userEvent.click(trigger);
  expect(launchFind).toHaveBeenCalledWith(trigger.id);
  const modifier = /Mac|iPhone|iPad|iPod/u.test(navigator.platform) ? "Meta" : "Control";
  const shortcut = `{${modifier}>}k{/${modifier}}`;
  await userEvent.keyboard(shortcut);
  expect(launchFind).toHaveBeenLastCalledWith();
  view.rerender(header(true));
  expect(trigger).toBeDisabled();
  await userEvent.keyboard(shortcut);
  expect(launchFind).toHaveBeenCalledTimes(2);
});

it("keeps compact sidebar links named when their visual tooltip captions are hidden", () => {
  render(
    <Shell
      route={{ screen: "cases", query: "" }}
      active="cases"
      views={["case.list"]}
      locked={false}
    />,
  );
  const link = document.querySelector<HTMLAnchorElement>(
    '.workspace-sidebar nav a[href="/cases"]',
  )!;
  const caption = link.querySelector<HTMLElement>(".shell-link-label")!;
  expect(link).toHaveAccessibleName("Cases 0");
  caption.style.visibility = "hidden";
  expect(link).toHaveAccessibleName("Cases 0");
});

it("offers people history by the view that Core names for it", () => {
  const header = (views: ComponentProps<typeof Header>["views"]) => (
    <Shell route={{ screen: "cases", query: "" }} active="cases" views={views} locked={false} />
  );
  const view = render(header(["people.list"]));
  expect(document.querySelector('.workspace-sidebar a[href="/people-history"]')).toBeNull();
  view.rerender(header(["people.history"]));
  expect(document.querySelector('.workspace-sidebar a[href="/people-history"]')).not.toBeNull();
  expect(document.querySelector('.workspace-sidebar a[href="/people"]')).toBeNull();
});

it.each([
  [{ screen: "missing" }, "Page not found"],
  [{ screen: "settings" }, "Settings"],
  [{ screen: "reminders", query: "" }, "Reminders"],
] as const)("names the screen %o in the phone bar", (route, name) => {
  compact.value = true;
  render(<Shell route={route} active="cases" views={["case.list"]} locked={false} />);
  expect(document.querySelector(".phone-app-bar > span")).toHaveTextContent(name);
});
