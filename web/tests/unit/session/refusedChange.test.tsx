import { act, render, screen, waitFor } from "@testing-library/react";
import { useContext, useEffect } from "react";
import { beforeEach, expect, it, vi } from "vitest";
import { consumerContractIdentity } from "@contracts/client";
import { endpointResponse } from "../../support/transport-response.fixtures";
import { useSessionContext } from "../../../src/session/SessionContext";
import { SessionDraftContext, type SessionDraft } from "../../../src/session/SessionDraft";
import {
  reportChange,
  reportSessionDoubt,
  reportSessionLoss,
} from "../../../src/session/sessionLoss";
import { SessionProvider } from "../../../src/session/SessionProvider";

const owner = { serviceOrigin: "origin", installationId: "one", actorId: "writer" };
const draft = {
  owner: { ...owner, sessionEpoch: 1 },
  key: "form",
  values: { "input:text": "Typed" },
  omitted: [],
  dates: {},
  operationId: "change",
};
const session = (name: string, token: string) =>
  endpointResponse("session", {
    outcome: {
      kind: "SUCCEEDED",
      view: { regions: [] },
      data: {
        contractIdentity: consumerContractIdentity,
        authenticated: true,
        sessionName: name.repeat(64),
        antiforgeryToken: token,
      },
    },
  });

let store: SessionDraft;
let refresh: () => Promise<void>;
const Page = () => {
  const context = useSessionContext();
  const drafts = useContext(SessionDraftContext)!;
  useEffect(() => {
    store = drafts;
    ({ refresh } = context);
  });
  return (
    <output>
      {context.state.kind === "authenticated" ? context.state.token : context.state.kind}
    </output>
  );
};
const shows = (state: string) =>
  waitFor(() => {
    expect(screen.getByRole("status")).toHaveTextContent(state);
  });
const open = async () => {
  const fetch = vi.mocked(globalThis.fetch);
  fetch.mockResolvedValueOnce(session("a", "first"));
  render(
    <SessionProvider>
      <Page />
    </SessionProvider>,
  );
  await shows("first");
  store.record(draft);
  store.learn("change", "SENT");
  return fetch;
};
const expectOffered = () => {
  expect(store.resume({ ...owner, sessionEpoch: 9 }, "form")?.values).toEqual(draft.values);
};

beforeEach(() => {
  window.sessionStorage.clear();
  vi.stubGlobal("fetch", vi.fn());
});

it("offers the text although a read learnt of the session's end first", async () => {
  await open();
  act(() => {
    reportSessionLoss("first");
  });
  expect(store.resume({ ...owner, sessionEpoch: 9 }, "form")).toBeNull();
  act(() => {
    reportChange("change", "NOT_RECORDED");
    reportSessionLoss("first");
  });
  expectOffered();
});

it("offers the text although a refresh found the other session first", async () => {
  const fetch = await open();
  const answers = [Promise.withResolvers<Response>(), Promise.withResolvers<Response>()] as const;
  fetch.mockReturnValueOnce(answers[0].promise).mockReturnValueOnce(answers[1].promise);
  await act(async () => {
    const refreshed = refresh();
    reportChange("change", "NOT_RECORDED");
    reportSessionDoubt("first");
    answers[0].resolve(session("b", "second"));
    await refreshed;
    answers[1].resolve(session("b", "third"));
    await answers[1].promise;
  });
  await shows("second");
  expectOffered();
});

it("offers the text although the first question about the session failed", async () => {
  const fetch = await open();
  fetch.mockRejectedValueOnce(new TypeError("offline"));
  await act(async () => {
    reportChange("change", "NOT_RECORDED");
    reportSessionDoubt("first");
    await Promise.resolve();
  });
  await shows("first");
  fetch.mockImplementation(() => Promise.resolve(session("b", "second")));
  await waitFor(() => {
    reportSessionDoubt("first");
    expect(screen.getByRole("status")).toHaveTextContent("second");
  });
  expectOffered();
});

it("offers the text although another change was refused before", async () => {
  const fetch = await open();
  fetch.mockImplementation(() => Promise.resolve(session("b", "second")));
  act(() => {
    reportChange("another change", "NOT_RECORDED");
    reportSessionDoubt("first");
    reportChange("change", "NOT_RECORDED");
    reportSessionDoubt("first");
  });
  await shows("second");
  expectOffered();
});
