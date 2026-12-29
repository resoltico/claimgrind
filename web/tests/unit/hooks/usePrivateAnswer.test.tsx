import { act, renderHook, waitFor } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import { useAskPrivately, useKeptAnswer, useViewNotice } from "../../../src/hooks/usePrivateAnswer";
import { useEndpointCache } from "../../../src/hooks/EndpointProvider";
import type { ApiResult, ServiceResponse } from "../../../src/api/service";
import { leaseClock } from "../../support/lease-clock";
import { TestProviders } from "../../support/presentation-test-support";

type Reply = ApiResult<ServiceResponse<"case.get">>;
const mount = () => {
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof globalThis.fetch>().mockRejectedValue(new TypeError("offline")),
  );
  return renderHook(
    () => ({
      ask: useAskPrivately(),
      cache: useEndpointCache()!,
      kept: useKeptAnswer<Reply>(),
    }),
    { wrapper: TestProviders },
  );
};
const question = {
  target: { kind: "REFERENCE", caseReference: "cc-55kw-ssj4-8hms-g1bh-73" },
} as const;
const askAndKeep = async ({ result }: ReturnType<typeof mount>) => {
  await act(async () => {
    result.current.kept.keep(
      await result.current.ask("case.get", question, new AbortController().signal),
    );
  });
  expect(result.current.kept.value).not.toBeNull();
};
afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

it("removes a kept answer 15 seconds after it was asked for", async () => {
  const clock = leaseClock();
  const hook = mount();
  await askAndKeep(hook);
  clock.pass(14_000);
  await new Promise((resolve) => {
    setTimeout(resolve, 100);
  });
  expect(hook.result.current.kept.value).not.toBeNull();
  clock.pass(1_000);
  await waitFor(
    () => {
      expect(hook.result.current.kept.value).toBeNull();
    },
    { timeout: 3_000 },
  );
});

it("shows no answer that was asked for before a mask", async () => {
  const hook = mount();
  await askAndKeep(hook);
  const earlier = hook.result.current.kept.answer!;
  act(() => {
    hook.result.current.cache.maskDisplay();
  });
  expect(hook.result.current.kept.value).toBeNull();
  act(() => {
    hook.result.current.kept.keep(earlier);
  });
  expect(hook.result.current.kept.value).toBeNull();
});

it("counts from the question, not from its reply", async () => {
  const clock = leaseClock();
  const hook = mount();
  vi.stubGlobal(
    "fetch",
    vi.fn<typeof globalThis.fetch>(() => {
      clock.pass(15_000);
      return Promise.reject(new TypeError("offline"));
    }),
  );
  const { result } = hook;
  await act(async () => {
    result.current.kept.keep(
      await result.current.ask("case.get", question, new AbortController().signal),
    );
  });
  expect(result.current.kept.answer).toBeNull();
});

it("dates an answer joined with an earlier one by the earlier one", async () => {
  const clock = leaseClock();
  const { result } = mount();
  const { signal } = new AbortController();
  let first!: Awaited<ReturnType<typeof result.current.ask>>;
  let second!: typeof first;
  await act(async () => {
    first = await result.current.ask("case.get", question, signal);
    clock.pass(9_000);
    second = await result.current.ask("case.get", question, signal);
  });
  expect(second.derive((reply) => reply, first).sent).toEqual(first.sent);
  expect(second.derive((reply) => reply).sent).toEqual(second.sent);
});

it("shows nothing joined with an answer from before a mask", async () => {
  const hook = mount();
  await askAndKeep(hook);
  const earlier = hook.result.current.kept.answer!;
  act(() => {
    hook.result.current.cache.maskDisplay();
  });
  await askAndKeep(hook);
  const later = hook.result.current.kept.answer!;
  act(() => {
    hook.result.current.kept.keep(later.derive((reply) => reply, earlier));
  });
  expect(hook.result.current.kept.value).toBeNull();
});

it("keeps its functions when the answer changes, so that no caller reads its list again", async () => {
  const hook = mount();
  const { keep, drop } = hook.result.current.kept;
  await askAndKeep(hook);
  expect(hook.result.current.kept.keep).toBe(keep);
  expect(hook.result.current.kept.drop).toBe(drop);
});

it("forgets why a command was refused once another read on the page is refused", async () => {
  // On its own, because the hook renders again after a mask, which another hook must do itself.
  const { result } = renderHook(
    () => ({ cache: useEndpointCache()!, reason: useViewNotice(true) }),
    { wrapper: TestProviders },
  );
  const reason = { kind: "local", reason: "incomplete" } as const;
  act(() => {
    result.current.reason.keep(reason);
  });
  expect(result.current.reason.value).toBe(reason);
  await act(async () => {
    await result.current.cache.fetch("another view", () =>
      Promise.resolve({
        kind: "hostFailure",
        status: 401,
        failure: { code: "SESSION_REJECTED", phase: "NOT_STARTED" },
      }),
    );
  });
  expect(result.current.reason.value).toBeNull();
});
