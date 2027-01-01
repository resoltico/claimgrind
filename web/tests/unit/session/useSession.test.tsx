import { act, renderHook, waitFor } from "@testing-library/react";
import { beforeEach, expect, it, vi } from "vitest";
import { endpointResponse } from "../../support/transport-response.fixtures";
import { consumerContractIdentity } from "@contracts/client";
import { reportSessionDoubt, reportSessionLoss } from "../../../src/session/sessionLoss";
import { useSession } from "../../../src/session/useSession";

const session = ({ authenticated, ...data }: Record<string, unknown>) =>
  endpointResponse("session", {
    outcome: {
      kind: "SUCCEEDED",
      view: { regions: [] },
      data: {
        contractIdentity: consumerContractIdentity,
        authenticated,
        sessionName: authenticated === true ? "a".repeat(64) : null,
        ...data,
      },
    },
  });

beforeEach(() => {
  window.sessionStorage.clear();
  vi.stubGlobal("fetch", vi.fn());
});

const unsuccessful = [
  [
    "REJECTED",
    { code: "RESOURCE_UNAVAILABLE", action: "ASK_FOR_ACCESS" },
    { kind: "local", reason: "incomplete" },
  ],
  [
    "FAILED",
    {
      code: "CORE_STORE_UNAVAILABLE",
      action: "RETRY_SAFE",
      messageId: "fault.CORE_STORE_UNAVAILABLE",
    },
    {
      kind: "fault",
      fault: {
        code: "CORE_STORE_UNAVAILABLE",
        action: "RETRY_SAFE",
        messageId: "fault.CORE_STORE_UNAVAILABLE",
      },
    },
  ],
] as const;

it.each(unsuccessful)(
  "surfaces a valid %s session bootstrap outcome",
  async (tag, data, message) => {
    vi.mocked(fetch).mockResolvedValueOnce(
      endpointResponse("session", {
        outcome: { kind: tag, [tag === "REJECTED" ? "rejection" : "fault"]: data },
      }),
    );
    const { result } = renderHook(() => useSession());
    await waitFor(() => {
      expect(result.current.state).toMatchObject({
        kind: "failure",
        message,
      });
    });
  },
);

it.each(unsuccessful)(
  "surfaces a valid %s logout without claiming success",
  async (tag, data, message) => {
    vi.mocked(fetch).mockResolvedValueOnce(
      session({ authenticated: true, antiforgeryToken: "token" }),
    );
    const { result } = renderHook(() => useSession());
    await waitFor(() => {
      expect(result.current.state.kind).toBe("authenticated");
    });
    const previousEpoch = result.current.state.epoch;
    vi.mocked(fetch).mockResolvedValueOnce(
      endpointResponse("session.logout", {
        outcome: { kind: tag, [tag === "REJECTED" ? "rejection" : "fault"]: data },
      }),
    );
    await act(async () => {
      await result.current.logout();
    });
    expect(result.current.state).toMatchObject({
      kind: "signingOut",
      epoch: previousEpoch + 2,
      message,
    });
    expect("token" in result.current.state).toBe(false);
  },
);

it("fails a malformed authenticated session and leaves logout inert", async () => {
  const fetch = vi.mocked(globalThis.fetch);
  fetch.mockResolvedValueOnce(session({ authenticated: true, antiforgeryToken: null }));
  const { result } = renderHook(() => useSession());
  await waitFor(() => {
    expect(result.current.state.kind).toBe("failure");
  });
  await result.current.logout();
  expect(fetch).toHaveBeenCalledTimes(1);
});

it("refuses an invalid refresh and clears credentials after confirmed logout", async () => {
  const fetch = vi.mocked(globalThis.fetch);
  fetch.mockResolvedValueOnce(session({ authenticated: false, antiforgeryToken: "anonymous" }));
  const { result } = renderHook(() => useSession());
  await waitFor(() => {
    expect(result.current.state.kind).toBe("anonymous");
  });
  fetch.mockResolvedValueOnce(session({ authenticated: true, antiforgeryToken: null }));
  await result.current.refresh();
  await waitFor(() => {
    expect(result.current.state.kind).toBe("failure");
  });
  fetch.mockResolvedValueOnce(session({ authenticated: true, antiforgeryToken: "token" }));
  await result.current.refresh();
  await waitFor(() => {
    expect(result.current.state.kind).toBe("authenticated");
  });
  fetch.mockResolvedValueOnce(
    endpointResponse("session.logout", {
      outcome: {
        kind: "SUCCEEDED",
        data: { kind: "LOCAL_ONLY", reason: "NO_PROVIDER_SESSION" },
        view: { regions: [] },
      },
    }),
  );
  await result.current.logout();
  await waitFor(() => {
    expect(result.current.state).toMatchObject({ kind: "anonymous", token: null });
  });
});

it("does not send a credential from an anonymous session", async () => {
  const fetch = vi.mocked(globalThis.fetch);
  fetch.mockResolvedValueOnce(session({ authenticated: false, antiforgeryToken: "anonymous" }));
  const { result } = renderHook(() => useSession());
  await waitFor(() => {
    expect(result.current.state.kind).toBe("anonymous");
  });
  expect(fetch).toHaveBeenCalledTimes(1);
  fetch.mockResolvedValueOnce(session({ authenticated: true, antiforgeryToken: "new" }));
  await result.current.refresh();
  await waitFor(() => {
    expect(result.current.state).toMatchObject({ kind: "authenticated", token: "new" });
  });
});

it("withholds the authenticated workspace until a retried logout is confirmed", async () => {
  const fetch = vi.mocked(globalThis.fetch);
  fetch.mockResolvedValueOnce(session({ authenticated: true, antiforgeryToken: "token" }));
  const { result, unmount } = renderHook(() => useSession());
  await waitFor(() => {
    expect(result.current.state.kind).toBe("authenticated");
  });
  fetch.mockRejectedValueOnce(new Error("Synthetic delivery loss"));
  await act(() => result.current.logout());
  const message = {
    kind: "diagnostic",
    diagnostic: { code: "LOGOUT_UNCONFIRMED", phase: null },
  };
  expect(result.current.state).toMatchObject({ kind: "signingOut", message });
  expect("token" in result.current.state).toBe(false);

  unmount();
  fetch.mockResolvedValueOnce(session({ authenticated: true, antiforgeryToken: "fresh" }));
  const resumed = renderHook(() => useSession());
  await waitFor(() => {
    expect(resumed.result.current.state).toMatchObject({ kind: "signingOut", message });
  });

  fetch.mockResolvedValueOnce(
    endpointResponse("session.logout", {
      outcome: {
        kind: "SUCCEEDED",
        data: { kind: "LOCAL_ONLY", reason: "NO_PROVIDER_SESSION" },
        view: { regions: [] },
      },
    }),
  );
  await act(() => resumed.result.current.logout());
  expect(resumed.result.current.state).toMatchObject({
    kind: "anonymous",
    token: null,
    message: null,
  });
});

it("confirmed session termination advances privacy state without a second deletion and cannot clear a replacement epoch", async () => {
  const fetch = vi.mocked(globalThis.fetch);
  fetch.mockResolvedValueOnce(session({ authenticated: true, antiforgeryToken: "first" }));
  const { result } = renderHook(() => useSession());
  await waitFor(() => {
    expect(result.current.state.kind).toBe("authenticated");
  });
  const original = result.current.state.epoch;
  fetch.mockResolvedValueOnce(session({ authenticated: true, antiforgeryToken: "replacement" }));
  await act(() => result.current.refresh());
  const replacement = result.current.state.epoch;
  act(() => {
    result.current.refreshAfterTermination(original);
  });
  expect(result.current.state).toMatchObject({
    kind: "authenticated",
    token: "replacement",
    epoch: replacement,
  });
  fetch.mockResolvedValueOnce(session({ authenticated: true, antiforgeryToken: "same-current" }));
  act(() => {
    result.current.refreshAfterTermination(replacement);
  });
  await waitFor(() => {
    expect(result.current.state).toMatchObject({
      kind: "authenticated",
      token: "same-current",
      epoch: replacement + 1,
    });
  });
  expect(fetch).toHaveBeenCalledTimes(3);
});

it("keeps a confirmed self termination ended when an old workspace request also loses admission", async () => {
  const clearDraft = vi.fn();
  const suspendDraft = vi.fn();
  const fetch = vi.mocked(globalThis.fetch);
  fetch.mockResolvedValueOnce(session({ authenticated: true, antiforgeryToken: "owned" }));
  const { result } = renderHook(() => useSession(clearDraft, suspendDraft));
  await waitFor(() => {
    expect(result.current.state).toEqual({ kind: "authenticated", token: "owned", epoch: 1 });
  });
  const reply = Promise.withResolvers<Response>();
  fetch.mockReturnValueOnce(reply.promise);
  act(() => {
    result.current.refreshAfterTermination(1);
    reportSessionLoss("owned");
  });
  expect(result.current.state).toEqual({ kind: "ended", epoch: 1 });
  expect(clearDraft).toHaveBeenCalledOnce();
  expect(suspendDraft).not.toHaveBeenCalled();
  await act(async () => {
    reply.resolve(session({ authenticated: false, antiforgeryToken: null }));
    await reply.promise;
  });
  expect(result.current.state).toEqual({ kind: "ended", epoch: 2 });
});

it("publishes authentication and session termination even when the storage getter throws", async () => {
  const storage = vi.spyOn(window, "sessionStorage", "get").mockImplementation(() => {
    throw new Error("Storage getter denied");
  });
  try {
    vi.mocked(fetch).mockResolvedValueOnce(
      session({ authenticated: true, antiforgeryToken: "owned" }),
    );
    const { result } = renderHook(() => useSession());
    await waitFor(() => {
      expect(result.current.state).toEqual({ kind: "authenticated", token: "owned", epoch: 1 });
    });
    vi.mocked(fetch).mockResolvedValueOnce(
      session({ authenticated: false, antiforgeryToken: null }),
    );
    act(() => {
      result.current.refreshAfterTermination(1);
    });
    await waitFor(() => {
      expect(result.current.state).toMatchObject({ kind: "ended", epoch: 2 });
    });
  } finally {
    storage.mockRestore();
  }
});

const openPage = async () => {
  const clearDraft = vi.fn();
  const suspendDraft = vi.fn();
  const fetch = vi.mocked(globalThis.fetch);
  fetch.mockResolvedValueOnce(session({ authenticated: true, antiforgeryToken: "first" }));
  const { result } = renderHook(() => useSession(clearDraft, suspendDraft));
  await waitFor(() => {
    expect(result.current.state).toEqual({ kind: "authenticated", token: "first", epoch: 1 });
  });
  return { clearDraft, suspendDraft, fetch, result };
};
const replacement = { authenticated: true, sessionName: "b".repeat(64) };

it("tells its own session from another one that lives in the browser", async () => {
  const { fetch, suspendDraft, clearDraft, result } = await openPage();
  // Each answer brings another token, so only the name can tell.
  fetch.mockResolvedValueOnce(session({ authenticated: true, antiforgeryToken: "later" }));
  await expect(act(() => result.current.end.confirm())).resolves.toBe("OPEN");
  expect(result.current.state).toEqual({ kind: "authenticated", token: "first", epoch: 1 });
  expect(suspendDraft).not.toHaveBeenCalled();

  const next = Promise.withResolvers<Response>();
  fetch
    .mockResolvedValueOnce(session({ ...replacement, antiforgeryToken: "asked" }))
    .mockReturnValueOnce(next.promise);
  await expect(act(() => result.current.end.confirm())).resolves.toBe("ENDED");
  expect(result.current.state).toEqual({ kind: "ended", epoch: 2 });
  expect(suspendDraft).toHaveBeenCalledExactlyOnceWith(1);
  await act(async () => {
    next.resolve(session({ ...replacement, antiforgeryToken: "second" }));
    await next.promise;
  });
  await waitFor(() => {
    expect(result.current.state).toMatchObject({ kind: "authenticated", token: "second" });
  });
  expect(suspendDraft).toHaveBeenCalledOnce();
  expect(clearDraft).not.toHaveBeenCalled();
});

it("replaces a refused credential and keeps the page when its session lives", async () => {
  const { fetch, suspendDraft, result } = await openPage();
  fetch.mockResolvedValueOnce(session({ authenticated: true, antiforgeryToken: "later" }));
  await act(async () => {
    reportSessionDoubt("first");
    reportSessionDoubt("another page's");
    await Promise.resolve();
  });
  await waitFor(() => {
    expect(result.current.state).toEqual({ kind: "authenticated", token: "later", epoch: 1 });
  });
  expect(fetch).toHaveBeenCalledTimes(2);
  expect(suspendDraft).not.toHaveBeenCalled();
});

it("replaces a credential once for several refusals of it", async () => {
  const { fetch, result } = await openPage();
  const reply = Promise.withResolvers<Response>();
  fetch.mockReturnValueOnce(reply.promise);
  await act(async () => {
    reportSessionDoubt("first");
    reportSessionDoubt("first");
    reply.resolve(session({ authenticated: true, antiforgeryToken: "later" }));
    await reply.promise;
  });
  await waitFor(() => {
    expect(result.current.state).toMatchObject({ token: "later", epoch: 1 });
  });
  act(() => {
    reportSessionDoubt("first");
  });
  await act(() => Promise.resolve());
  expect(fetch).toHaveBeenCalledTimes(2);
  expect(result.current.state).toMatchObject({ token: "later", epoch: 1 });
});

it("asks about a replacement that is refused as well, but replaces it only after a pause", async () => {
  const { fetch, result } = await openPage();
  let answers = 0;
  fetch.mockImplementation(() => {
    answers += 1;
    return Promise.resolve(session({ authenticated: true, antiforgeryToken: `answer ${answers}` }));
  });
  const clock = vi.spyOn(performance, "now").mockReturnValue(1_000_000);
  const refuse = async (credential: string, asked: number) => {
    act(() => {
      reportSessionDoubt(credential);
    });
    await waitFor(() => {
      expect(answers).toBe(asked);
    });
    // The question is over once the page would ask about another refusal.
    await act(() => result.current.end.confirm());
  };
  try {
    await refuse("first", 1);
    const [adopted] = [result.current.state];
    expect(adopted).toMatchObject({ token: "answer 1", epoch: 1 });
    const before = answers;
    await refuse("answer 1", before + 1);
    expect(result.current.state).toBe(adopted);
    clock.mockReturnValue(1_015_000);
    const later = answers + 1;
    await refuse("answer 1", later);
    expect(result.current.state).toMatchObject({ token: `answer ${later}`, epoch: 1 });
  } finally {
    clock.mockRestore();
  }
});

it("keeps its credential when the answer comes from another version of the server", async () => {
  const { fetch, result } = await openPage();
  fetch.mockResolvedValueOnce(
    session({ authenticated: true, antiforgeryToken: "later", contractIdentity: "another" }),
  );
  await act(async () => {
    reportSessionDoubt("first");
    await result.current.end.confirm();
  });
  expect(result.current.state).toEqual({ kind: "authenticated", token: "first", epoch: 1 });
});

it("asks again about a refusal that came while an earlier answer was on its way", async () => {
  const { fetch, suspendDraft, result } = await openPage();
  const earlier = Promise.withResolvers<Response>();
  fetch.mockReturnValueOnce(earlier.promise);
  fetch.mockImplementation(() =>
    Promise.resolve(session({ ...replacement, antiforgeryToken: "second" })),
  );
  await act(async () => {
    const check = result.current.end.confirm();
    // Another tab replaces the session after the server answered and before the answer is here.
    reportSessionDoubt("first");
    earlier.resolve(session({ authenticated: true, antiforgeryToken: "later" }));
    await expect(check).resolves.toBe("OPEN");
  });
  await waitFor(() => {
    expect(result.current.state).toMatchObject({ kind: "authenticated", token: "second" });
  });
  expect(suspendDraft).toHaveBeenCalledExactlyOnceWith(1);
  // The page opened, the earlier question, the one about the refusal, and the new session.
  expect(fetch).toHaveBeenCalledTimes(4);
});

it("asks about a refusal of the credential that a refresh brought during an earlier question", async () => {
  const { fetch, result } = await openPage();
  const earlier = Promise.withResolvers<Response>();
  fetch
    .mockReturnValueOnce(earlier.promise)
    .mockResolvedValueOnce(session({ authenticated: true, antiforgeryToken: "renewed" }));
  fetch.mockImplementation(() =>
    Promise.resolve(session({ ...replacement, antiforgeryToken: "second" })),
  );
  act(() => {
    void result.current.end.confirm();
  });
  await act(() => result.current.refresh());
  expect(result.current.state).toMatchObject({ kind: "authenticated", token: "renewed" });
  await act(async () => {
    reportSessionDoubt("renewed");
    earlier.resolve(session({ authenticated: true, antiforgeryToken: "later" }));
    await earlier.promise;
  });
  await waitFor(() => {
    expect(result.current.state).toMatchObject({ kind: "authenticated", token: "second" });
  });
});

it("keeps a page whose doubt cannot be settled, and asks again at the next refusal", async () => {
  const { fetch, suspendDraft, result } = await openPage();
  fetch.mockRejectedValueOnce(new TypeError("offline"));
  await act(async () => {
    reportSessionDoubt("first");
    await Promise.resolve();
  });
  await waitFor(() => {
    expect(fetch).toHaveBeenCalledTimes(2);
  });
  expect(result.current.state.kind).toBe("authenticated");
  fetch.mockImplementation(() =>
    Promise.resolve(session({ ...replacement, antiforgeryToken: "second" })),
  );
  await waitFor(() => {
    reportSessionDoubt("first");
    expect(suspendDraft).toHaveBeenCalledWith(1);
  });
  await waitFor(() => {
    expect(result.current.state).toMatchObject({ kind: "authenticated", token: "second" });
  });
  expect(suspendDraft).toHaveBeenCalledOnce();
});

it("puts the text of the earlier session away when a refresh finds another session", async () => {
  const { fetch, suspendDraft, result } = await openPage();
  fetch.mockResolvedValueOnce(session({ ...replacement, antiforgeryToken: "second" }));
  await act(() => result.current.refresh());
  expect(result.current.state).toMatchObject({ kind: "authenticated", token: "second" });
  expect(suspendDraft).toHaveBeenCalledExactlyOnceWith(1);
});
