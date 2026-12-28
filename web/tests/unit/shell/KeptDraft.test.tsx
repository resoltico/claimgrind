import { act, fireEvent } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { SessionDraft, SessionDraftContext } from "../../../src/session/SessionDraft";
import { KeptDraft } from "../../../src/shell/KeptDraft";
import { render, screen } from "../../support/presentation-test-support";

const owner = {
  serviceOrigin: "https://service.example",
  installationId: "one",
  actorId: "writer",
};
const entry = {
  owner: { ...owner, sessionEpoch: 1 },
  key: "form",
  values: { "input:text": "Kept words" },
  omitted: [],
  dates: {},
};
const show = (store: SessionDraft, reader: typeof owner | null) =>
  render(
    <SessionDraftContext value={store}>
      <KeptDraft owner={reader} />
    </SessionDraftContext>,
  );
const wait = (milliseconds: number) => {
  act(() => {
    vi.advanceTimersByTime(milliseconds);
  });
};
const kept = () => {
  const store = new SessionDraft();
  store.record(entry);
  store.suspend(1);
  return store;
};

beforeEach(() => {
  vi.useFakeTimers();
});
afterEach(() => {
  vi.useRealTimers();
});

it("shows text that no form took back to its writer, who can discard it", () => {
  const store = kept();
  show(store, owner);
  wait(1_900);
  expect(screen.queryByText("Kept words")).toBeNull();
  wait(200);
  expect(screen.getByText("Kept words")).toBeVisible();
  fireEvent.click(screen.getByRole("button", { name: "Discard this text" }));
  expect(screen.queryByText("Kept words")).toBeNull();
  expect(store.keptDrafts()).toEqual([]);
});

it.each([null, { ...owner, actorId: "reader" }])("shows it to nobody else: %j", (reader) => {
  show(kept(), reader);
  wait(5_000);
  expect(document.body).not.toHaveTextContent("Kept words");
  expect(screen.queryByRole("button")).toBeNull();
});

it("shows nothing once the form has taken the text back", () => {
  const store = kept();
  show(store, owner);
  wait(500);
  act(() => {
    const reopened = { ...entry.owner, sessionEpoch: 2 };
    store.resume(reopened, entry.key);
    store.record({ ...entry, owner: reopened });
  });
  wait(5_000);
  expect(screen.queryByText("Kept words")).toBeNull();
});
