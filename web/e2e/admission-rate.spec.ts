import type { APIRequestContext } from "@playwright/test";
import { expect, test } from "./fixtures";

import { freshLoginWorkflowTimeout, loginAdmissionStatus } from "./admission-window";
import { expectAccessible, login, progress, seedSignedOut } from "./session-helpers";

test.use({ storageState: { cookies: [], origins: [] } });

const exhaustLoginBucket = async (request: APIRequestContext) => {
  // Pairs exercise the token bucket within the two active interactive permits.
  for (let batch = 0; batch < 45; batch += 1) {
    const responses = await Promise.all(
      Array.from({ length: 2 }, () =>
        request.get("/auth/login", { maxRedirects: 0, headers: { cookie: "" } }),
      ),
    );
    let bounded = false;
    for (const response of responses) {
      const status = loginAdmissionStatus(
        response.status(),
        response.headers(),
        response.status() === 429 ? await response.text() : "",
      );
      if (status === 429) {
        expect(response.headers()["cache-control"]).toContain("no-store");
        bounded = true;
      }
      await response.dispose();
    }
    if (bounded) {
      return;
    }
  }
  throw new Error("E2E_LOGIN_BUCKET_NOT_EXHAUSTED");
};

test("bounds repeated published login admission and recovers after a token refills", async ({
  page,
  request,
}) => {
  test.setTimeout(freshLoginWorkflowTimeout);
  await seedSignedOut(page);
  await page.goto("/", { waitUntil: "commit" });
  await expect(page.getByRole("link", { name: "Sign in again" })).toBeVisible();
  await progress("rate-probing");
  await exhaustLoginBucket(request);
  await progress("rate-refill-recovery-start");
  const challenges: number[] = [];
  page.on("response", (response) => {
    if (
      new URL(response.url()).pathname === "/auth/login" &&
      response.request().isNavigationRequest()
    ) {
      challenges.push(response.status());
    }
  });
  await login(page);
  expect(challenges.at(-1)).toBe(302);
  expect(challenges.filter((status) => status === 302)).toHaveLength(1);
  test.info().annotations.push({
    type: "browser-rate-refusals",
    description: String(challenges.filter((status) => status === 429).length),
  });
  await progress("rate-login-ready");
  await expect(page.getByRole("heading", { name: "Cases", level: 1 })).toBeVisible();
  await expectAccessible(page);
});
