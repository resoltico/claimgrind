import { act, renderHook } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { useOperation } from "../../../src/operation/useOperation";
import { normalizeAmountValues } from "../../../src/presentation/amountEntry";
import { current } from "../../support/operation-form.fixtures";
import { TestProviders } from "../../support/presentation-test-support";
import { recoveryOptions } from "../../support/recovery.fixtures";

beforeEach(() => vi.stubGlobal("fetch", vi.fn()));
afterEach(() => vi.unstubAllGlobals());

it("neither asks for a review nor reports entries while the case is not confirmed", async () => {
  const { result, rerender } = renderHook(
    ({ observedCase }: { observedCase: typeof current | null }) =>
      useOperation({
        ...recoveryOptions,
        subject: "CASE",
        kind: "case.amendRegistration",
        prefill: {
          "field:claimedAmount": { kind: "LOCALIZED_AMOUNT", text: "twelve", locale: "en-US" },
        },
        normalizeValues: normalizeAmountValues,
        current,
        observedCase,
        credential: "token",
        onLockChange: vi.fn(),
      }),
    { wrapper: TestProviders, initialProps: { observedCase: null as typeof current | null } },
  );
  await act(() => result.current.preview());
  rerender({ observedCase: current });
  expect(result.current.notice).toBeNull();
  expect(fetch).not.toHaveBeenCalled();
  // The same amount is not a number, which the person learns once the case is confirmed.
  await act(() => result.current.preview());
  expect(result.current.notice).toEqual({ kind: "local", reason: "invalidAmountFormat" });
  expect(fetch).not.toHaveBeenCalled();
});
