import { selectRowAction } from "../support/workspace-actions";
import { operationAffordance } from "../support/affordances.fixtures";
import { chooseOption } from "../support/choice-entry";
import { humanReadReply } from "../support/human-read-reply.fixtures";
import { reviewConfirm, waitForReviewConfirm } from "../support/review-controls";
import { stubViewCounts } from "../support/dashboard-context.fixtures";
import userEvent from "@testing-library/user-event";
import { chooseRoleForReview } from "../support/people-input.fixtures";
import { beforeEach, expect, it, vi } from "vitest";
import { act, fireEvent } from "@testing-library/react";
import { render, screen, waitFor } from "../support/presentation-test-support";
import { navigate } from "../../src/routing/navigation";
import { PeoplePanel } from "../../src/features/people/PeoplePanel";
import { Dashboard } from "../../src/shell/Dashboard";
import { service, type ApiResult, type ServiceResponse } from "../../src/api/service";
import { getEndpointMock } from "../support/endpoint-mocks";
import {
  actorRoute,
  authorDifferentTarget,
  firstActor,
  firstPerson,
  secondActor,
  secondPerson,
  grantsFor,
  listRoute,
  openActor,
  setupActorTargets,
} from "../support/actor-target.fixtures";
beforeEach(() => {
  stubViewCounts();
});
const grantToSelected = async () => {
  fireEvent.click(await screen.findByRole("button", { name: "Grant role" }));
  await screen.findByRole("dialog", { name: "Discard these draft changes?" });
};
const expectBoundActor = async (subject = firstActor.principal.subject) => {
  if (screen.queryByRole("button", { name: "Review changes" }) === null) {
    const actions = await screen.findAllByRole("button", { name: /^(?:Grant|Revoke) role$/u });
    fireEvent.click(actions[0]!);
  }
  await screen.findByRole("button", { name: "Review changes" });
  expect(document.querySelector('[name="input:principal.subject"]')).toBeNull();
  expect(document.querySelector('[name="input:principal.issuer"]')).toBeNull();
  expect(screen.getAllByText(subject).length).toBeGreaterThan(0);
  expect(screen.queryByRole("option", { name: "Register actor" })).toBeNull();
};

it("prefills a deep-linked actor from disclosed identity rather than a stale list row and previews GRANT", async () => {
  const preview = setupActorTargets();
  actorRoute();
  render(<Dashboard />);
  await expectBoundActor();
  chooseRoleForReview();
  fireEvent.click(screen.getByRole("button", { name: "Review changes" }));
  await waitFor(() => {
    expect(preview).toHaveBeenCalledOnce();
  });
  expect(preview.mock.calls[0]![0].input).toMatchObject({
    task: "people.grant",
    binding: { kind: "PEOPLE", expectedRevision: 1, actorId: firstActor.actor.actorId },
  });
});
it("uses an offered alternative instead of inventing GRANT on actor detail", async () => {
  const preview = setupActorTargets(["people.register", "people.revoke"]);
  actorRoute();
  render(<Dashboard />);
  await expectBoundActor();
  chooseRoleForReview();
  fireEvent.click(screen.getByRole("button", { name: "Review changes" }));
  await waitFor(() => {
    expect(preview).toHaveBeenCalledOnce();
  });
  expect(preview.mock.calls[0]![0].input.task).toBe("people.revoke");
});
it("does not offer REGISTER or manufacture mutation inputs for an actor with no offered existing-actor act", async () => {
  const preview = setupActorTargets(["people.register"]);
  actorRoute();
  render(<Dashboard />);
  await screen.findAllByText(firstActor.principal.subject);
  expect(screen.queryByRole("button", { name: "Review changes" })).toBeNull();
  expect(screen.queryByRole("option", { name: "Register actor" })).toBeNull();
  expect(preview).not.toHaveBeenCalled();
});
it("declining retarget consent retains the authored principal and returns to its request", async () => {
  const preview = setupActorTargets();
  listRoute();
  render(<Dashboard />);
  await authorDifferentTarget();
  await openActor();
  await grantToSelected();
  fireEvent.click(screen.getByRole("button", { name: "Keep editing" }));
  expect(screen.getByRole("dialog", { name: "Add from access request" })).toBeVisible();
  expect(document.querySelector('[name="input:principal.subject"]')).toHaveValue("authored-other");
  chooseRoleForReview();
  fireEvent.click(screen.getByRole("button", { name: "Review changes" }));
  await waitFor(() => {
    expect(preview).toHaveBeenCalledOnce();
  });
  expect(preview.mock.calls[0]![0].input).toMatchObject({
    inputs: { "input:principal.subject": "authored-other" },
  });
});
it("explicit retarget consent creates a fresh request for the disclosed actor", async () => {
  const preview = setupActorTargets();
  listRoute();
  render(<Dashboard />);
  await authorDifferentTarget();
  chooseRoleForReview();
  fireEvent.click(screen.getByRole("button", { name: "Review changes" }));
  await waitForReviewConfirm();
  const [previous] = preview.mock.calls[0]!;
  fireEvent.click(screen.getByRole("button", { name: "Return to editing" }));
  await openActor();
  await grantToSelected();
  fireEvent.click(screen.getByRole("button", { name: "Discard and change action" }));
  await expectBoundActor();
  chooseRoleForReview();
  fireEvent.click(screen.getByRole("button", { name: "Review changes" }));
  await waitFor(() => {
    expect(preview).toHaveBeenCalledTimes(2);
  });
  const [next] = preview.mock.calls[1]!;
  expect(next.input).toMatchObject({
    task: "people.grant",
    binding: { kind: "PEOPLE", expectedRevision: 1, actorId: firstActor.actor.actorId },
  });
  expect(next.input.operationId).not.toBe(previous.input.operationId);
});
it("declining an uncertain request retarget preserves the exact request and retry identity", async () => {
  const preview = setupActorTargets();
  const execute = vi.spyOn(service, "execute").mockResolvedValue({
    kind: "deliveryFailure",
    notice: { kind: "local", reason: "unreachable" },
  });
  listRoute();
  render(<Dashboard />);
  await authorDifferentTarget();
  chooseRoleForReview();
  fireEvent.click(screen.getByRole("button", { name: "Review changes" }));
  await waitForReviewConfirm();
  fireEvent.change(screen.getByRole("textbox", { name: "Enter the exact sign-in ID." }), {
    target: { value: "authored-other" },
  });
  fireEvent.click(reviewConfirm());
  await screen.findByRole("button", { name: "Send again" });
  const [original] = execute.mock.calls[0]!;
  await openActor();
  await grantToSelected();
  expect(screen.getByText(/may already be recorded/u)).toBeVisible();
  fireEvent.click(screen.getByRole("button", { name: "Keep editing" }));
  fireEvent.click(screen.getByRole("button", { name: "Send again" }));
  await waitFor(() => {
    expect(execute).toHaveBeenCalledTimes(2);
  });
  expect(execute.mock.calls[1]![0]).toBe(original);
  expect(execute.mock.calls[1]![0].bytes).toBe(original.bytes);
  expect(original.input).toMatchObject({ inputs: { "input:principal.subject": "authored-other" } });
  expect(preview).toHaveBeenCalledOnce();
});
it("changing acts retains the bound actor identity after discard consent", async () => {
  const preview = setupActorTargets();
  actorRoute();
  render(<Dashboard />);
  await expectBoundActor();
  chooseRoleForReview();
  fireEvent.click(screen.getByRole("button", { name: "Review changes" }));
  await waitForReviewConfirm();
  fireEvent.click(screen.getByRole("button", { name: "Return to editing" }));
  await chooseOption(
    userEvent.setup(),
    screen.getByRole("combobox", { name: "Access change" }),
    "people.disable",
  );
  fireEvent.click(await screen.findByRole("button", { name: "Discard and change action" }));
  await expectBoundActor();
  chooseRoleForReview();
  fireEvent.click(screen.getByRole("button", { name: "Review changes" }));
  await waitFor(() => {
    expect(preview).toHaveBeenCalledTimes(2);
  });
  expect(preview.mock.calls[1]![0].input).toMatchObject({
    task: "people.disable",
    binding: { kind: "PEOPLE", expectedRevision: 1, actorId: firstActor.actor.actorId },
  });
});
it("ignores a late actor disclosure when a different actor is selected", async () => {
  const preview = setupActorTargets();
  let release!: (reply: ApiResult<ServiceResponse<"people.grants">>) => void;
  const pending = new Promise<ApiResult<ServiceResponse<"people.grants">>>((resolve) => {
    release = resolve;
  });
  getEndpointMock("people.grants")
    .mockReturnValueOnce(pending)
    .mockResolvedValue(grantsFor(secondPerson));
  listRoute();
  render(<Dashboard />);
  await screen.findAllByText("stale-list-first");
  await openActor();
  await openActor(secondActor.actor.actorId);
  await expectBoundActor(secondActor.principal.subject);
  await act(async () => {
    release(grantsFor());
    await pending;
  });
  chooseRoleForReview();
  fireEvent.click(screen.getByRole("button", { name: "Review changes" }));
  await waitFor(() => {
    expect(preview).toHaveBeenCalledOnce();
  });
  expect(preview.mock.calls[0]![0].input).toMatchObject({
    binding: { kind: "PEOPLE", expectedRevision: 1, actorId: secondActor.actor.actorId },
  });
});
it("waits for fresh actor disclosure after availability loss and never restores refused prefills", async () => {
  setupActorTargets();
  actorRoute();
  const onLockChange = vi.fn();
  const view = render(<PeoplePanel onLockChange={onLockChange} disclosureAvailable />);
  await expectBoundActor();
  view.rerender(<PeoplePanel onLockChange={onLockChange} disclosureAvailable={false} />);
  expect(document.querySelector('[name="input:principal.subject"]')).toBeNull();
  let release!: (reply: ApiResult<ServiceResponse<"people.grants">>) => void;
  const pending = new Promise<ApiResult<ServiceResponse<"people.grants">>>((resolve) => {
    release = resolve;
  });
  getEndpointMock("people.grants").mockReturnValueOnce(pending);
  view.rerender(<PeoplePanel onLockChange={onLockChange} disclosureAvailable />);
  await waitFor(() => {
    expect(getEndpointMock("people.grants")).toHaveBeenCalledTimes(2);
  });
  expect(document.querySelector('[name="input:principal.subject"]')).toBeNull();
  await act(async () => {
    release({
      kind: "outcome",
      status: 200,
      value: {
        representation: "HUMAN",
        outcome: {
          kind: "REJECTED",
          rejection: {
            kind: "REFUSED",
            advice: {
              message: { messageId: "diagnostic.RESOURCE_UNAVAILABLE", arguments: [] },
              action: "ASK_FOR_ACCESS",
            },
          },
        },
      },
    });
    await pending;
  });
  expect(screen.queryByDisplayValue(firstActor.principal.subject)).toBeNull();
  expect(screen.queryByText(firstActor.principal.subject)).toBeNull();
});

it("opens one named person panel and prefills profile edits only from its current disclosed profile", async () => {
  const preview = setupActorTargets(["people.setProfile"]);
  actorRoute();
  render(<Dashboard />);
  const person = await screen.findByRole("dialog", { name: "server-first" });
  expect(screen.getAllByRole("dialog")).toHaveLength(1);
  expect(person).not.toHaveTextContent("stale-list-first");
  expect(person.querySelector(".actor-record-details")).toBeNull();
  const user = userEvent.setup();
  await user.click(await screen.findByRole("button", { name: "Update profile" }));
  await waitFor(() => {
    expect(document.querySelector('[name="input:profile.displayName"]')).toHaveValue(
      "server-first",
    );
  });
  expect(screen.getByRole("textbox", { name: "Contact details" })).toBeVisible();
  expect(screen.queryByRole("checkbox")).toBeNull();
  expect(document.querySelector('[name="input:principal.subject"]')).toBeNull();
  expect(screen.getAllByRole("dialog")).toHaveLength(1);
  expect(getEndpointMock("people.grants")).toHaveBeenCalledOnce();
  const name = screen.getByRole("textbox", { name: "Name" });
  await user.clear(name);
  await user.type(name, "Updated first");
  await user.type(screen.getByRole("textbox", { name: "Contact details" }), "new@example.test");
  await user.clear(screen.getByRole("textbox", { name: "Contact details" }));
  await user.click(screen.getByRole("button", { name: "Review changes" }));
  await waitFor(() => {
    expect(preview).toHaveBeenCalledOnce();
  });
  expect(preview.mock.calls[0]![0].input).toMatchObject({
    task: "people.setProfile",
    binding: { kind: "PEOPLE", expectedRevision: 1, actorId: firstActor.actor.actorId },
    inputs: { "input:profile.displayName": "Updated first", "input:profile.contact": null },
  });
});

it("opens a row revocation with the exact supplied principal, role and case handle without another grant read", async () => {
  const preview = setupActorTargets(["people.revoke"]);
  const reply = grantsFor();
  if (reply.kind !== "outcome" || reply.value.outcome.kind !== "SUCCEEDED") {
    throw new Error("Grant page fixture required");
  }
  getEndpointMock("people.grants").mockResolvedValue({
    ...reply,
    value: {
      ...humanReadReply("people.grants", {
        ...firstPerson,
        actions: firstPerson.actions.filter((action) =>
          new Set<string>(["people.revoke"]).has(action.task),
        ),
        screen: {
          regions: [
            ...firstPerson.screen.regions,
            {
              role: "ACCESS",
              content: {
                kind: "TABLE",
                columns: [
                  {
                    key: "role",
                    labelId: "field.role.label",
                    prominence: "PRIMARY",
                    joins: null,
                    isMoney: false,
                  },
                  {
                    key: "scope",
                    labelId: "field.caseReference.label",
                    prominence: "PRIMARY",
                    joins: null,
                    isMoney: false,
                  },
                ],
                rows: [
                  {
                    key: "grant-row",
                    actions: [
                      operationAffordance(
                        "people.revoke",
                        { kind: "PEOPLE", expectedRevision: 1, actorId: firstActor.actor.actorId },
                        {
                          "input:role": "CASE_READER",
                          "input:scope": "CASE",
                          "field:caseReference": "CC-NBCN-BQZH-AZX2-0H3Q-75",
                        },
                        [],
                      ),
                    ],
                    values: [
                      { kind: "CODE", vocabulary: "role", token: "CASE_READER" },
                      { kind: "REFERENCE", value: "CC-NBCN-BQZH-AZX2-0H3Q-75" },
                    ],
                  },
                ],
              },
            },
          ],
        },
      }),
    },
  });
  actorRoute();
  render(<Dashboard />);
  const user = userEvent.setup();
  await selectRowAction(
    user,
    await screen.findByRole("row", { name: /CC-NBCN-BQZH-AZX2-0H3Q-75/u }),
    "Revoke role",
  );
  expect(document.querySelector('[name="field:caseReference"]')).toBeNull();
  await user.click(screen.getByRole("button", { name: "Review changes" }));
  await waitFor(() => {
    expect(preview).toHaveBeenCalledOnce();
  });
  expect(preview.mock.calls[0]![0].input).toMatchObject({
    task: "people.revoke",
    binding: { kind: "PEOPLE", expectedRevision: 1, actorId: firstActor.actor.actorId },
    inputs: {
      "input:role": "CASE_READER",
      "input:scope": {
        kind: "CASE",
        target: { kind: "REFERENCE", caseReference: "CC-NBCN-BQZH-AZX2-0H3Q-75" },
      },
    },
  });
  expect(getEndpointMock("people.grants")).toHaveBeenCalledOnce();
});
it("asks again only once the chosen account is shown, and then opens that account's form", async () => {
  setupActorTargets(["people.grant", "people.disable"]);
  actorRoute();
  const lock = vi.fn();
  const view = render(<PeoplePanel onLockChange={lock} disclosureAvailable />);
  await expectBoundActor();
  chooseRoleForReview();
  await openActor(secondActor.actor.actorId);
  await waitFor(() => {
    expect(screen.getAllByText(secondActor.principal.subject).length).toBeGreaterThan(0);
  });
  await grantToSelected();
  view.rerender(<PeoplePanel onLockChange={lock} disclosureAvailable={false} />);
  const start = screen.getByRole("button", { name: "Discard and change action" });
  expect(start).toHaveAttribute("aria-disabled", "true");
  fireEvent.click(start);
  expect(screen.getByRole("dialog", { name: "Discard these draft changes?" })).toBeVisible();
  view.rerender(<PeoplePanel onLockChange={lock} disclosureAvailable />);
  await waitFor(() => {
    expect(start).not.toHaveAttribute("aria-disabled");
  });
  fireEvent.click(start);
  const form = await screen.findByRole("dialog", { name: "Grant role" });
  expect(form).toHaveTextContent("server-second");
  expect(form).not.toHaveTextContent("server-first");
});
it("goes on with an unfinished form on the page of its account, with its name and control", async () => {
  const preview = setupActorTargets(["people.grant", "people.disable"]);
  actorRoute();
  render(<PeoplePanel onLockChange={vi.fn()} disclosureAvailable />);
  await expectBoundActor();
  chooseRoleForReview();
  act(() => {
    navigate("/people");
  });
  fireEvent.click(await screen.findByRole("button", { name: "Continue current request" }));
  expect(location.pathname).toBe(`/people/${firstActor.actor.actorId}`);
  const form = await screen.findByRole("dialog", { name: "Grant role" });
  await waitFor(() => {
    expect(form).toHaveTextContent("server-first");
  });
  expect(form.querySelector('[value="CASE_READER"]')).toBeChecked();
  fireEvent.click(screen.getByRole("button", { name: "Review changes" }));
  await waitFor(() => {
    expect(preview).toHaveBeenCalledOnce();
  });
  expect(preview.mock.calls[0]![0].input).toMatchObject({
    task: "people.grant",
    binding: { kind: "PEOPLE", expectedRevision: 1, actorId: firstActor.actor.actorId },
  });
});
