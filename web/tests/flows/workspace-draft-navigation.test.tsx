import { workspaceSignOut } from "../support/workspace-actions";
import { operationAffordance } from "../support/affordances.fixtures";
import { humanReadReply } from "../support/human-read-reply.fixtures";
import { workBasis } from "../support/inputs";
import { stubDashboardContext } from "../support/dashboard-context.fixtures";
import userEvent from "@testing-library/user-event";
import { expect, it, vi } from "vitest";
import { render, screen, TestSession } from "../support/presentation-test-support";
import { mockEndpoint } from "../support/endpoint-mocks";
import { fillRegistrationInputs } from "../support/registration-inputs.fixtures";
import { Dashboard } from "../../src/shell/Dashboard";
import { service } from "../../src/api/service";
it("keeps an idle authored draft until explicit consent for navigation and sign out", async () => {
  stubDashboardContext();
  mockEndpoint("case.list").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: {
      ...humanReadReply("case.list", {
        screen: { regions: [] },
        subject: { kind: "LIST" },
        actions: [
          operationAffordance(
            "case.open",
            { kind: "CASE", expectedRevision: 0 },
            {},
            undefined,
            {},
          ),
        ],
        links: [],
        history: null,
        nextCursor: null,
        basis: { kind: "SNAPSHOT", observation: workBasis },
        disclosure: "CURRENT",
      }),
    },
  });
  const preview = vi.spyOn(service, "preview");
  const execute = vi.spyOn(service, "execute");
  const logout = vi.fn().mockResolvedValue(undefined);
  const user = userEvent.setup();
  render(
    <TestSession logout={logout}>
      <Dashboard />
    </TestSession>,
  );
  await user.click(await screen.findByRole("link", { name: "Open a case" }));
  await screen.findByRole("textbox", { name: "Policy number" });
  fillRegistrationInputs({ caseReference: "CC-6DD5-Y0KP-KGM3-Q9WG-55" });
  const name = screen.getByRole("textbox", { name: "Policy number" });
  const authored = name.getAttribute("value");
  await user.click(screen.getByRole("button", { name: "Settings" }));
  await screen.findByRole("heading", { name: "Settings", level: 1 });
  expect(screen.queryByRole("dialog")).toBeNull();
  await user.click(screen.getByRole("link", { name: "Accounts and access" }));
  expect(screen.getByRole("dialog")).toBeVisible();
  expect(logout).not.toHaveBeenCalled();
  await user.click(screen.getByRole("button", { name: "Keep editing" }));
  expect(document.querySelector('input[data-field-name="policyNumber"]')).toBeNull();
  expect(screen.queryByRole("dialog")).toBeNull();
  await user.click(screen.getByRole("button", { name: "Close" }));
  expect(await screen.findByRole("textbox", { name: "Policy number" })).toHaveValue(authored);
  await user.click(screen.getByRole("button", { name: "Settings" }));
  await screen.findByRole("heading", { name: "Settings", level: 1 });
  await user.click(await workspaceSignOut(user));
  expect(screen.getByRole("dialog")).toBeVisible();
  expect(logout).not.toHaveBeenCalled();
  await user.click(screen.getByRole("button", { name: "Discard and leave" }));
  expect(logout).toHaveBeenCalledOnce();
  expect(preview).not.toHaveBeenCalled();
  expect(execute).not.toHaveBeenCalled();
});
