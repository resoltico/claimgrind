// @vitest-environment node
import { expect, it } from "vitest";
import {
  loginAdmissionStatus,
  loginAdmissionAttempt,
  readLoginAdmission,
  waitForLoginPermit,
} from "../../e2e/admission-window";

const clock = () => {
  let elapsed = 0;
  const pauses: number[] = [];
  return {
    now: () => elapsed,
    pauses,
    pause: (milliseconds: number) => {
      pauses.push(milliseconds);
      elapsed += milliseconds;
      return Promise.resolve();
    },
    advance: (milliseconds: number) => {
      elapsed += milliseconds;
    },
  };
};

it("continues as soon as the token bucket admits a request", async () => {
  const time = clock();
  let calls = 0;
  await waitForLoginPermit(() => Promise.resolve(++calls === 3 ? 302 : 429), time.pause, time.now);
  expect(calls).toBe(3);
  expect(time.pauses).toEqual([1_000, 1_000]);
});

it("refuses an unrecovered limiter after 61 seconds", async () => {
  const time = clock();
  let calls = 0;
  await expect(
    waitForLoginPermit(
      () => {
        calls += 1;
        return Promise.resolve(429);
      },
      time.pause,
      time.now,
    ),
  ).rejects.toThrow("E2E_RATE_RECOVERY_TIMEOUT");
  expect(calls).toBe(61);
  expect(time.now()).toBe(61_000);
});

it("counts response latency against the bound and caps its final pause", async () => {
  const time = clock();
  await expect(
    waitForLoginPermit(
      () => {
        time.advance(60_500);
        return Promise.resolve(429);
      },
      time.pause,
      time.now,
    ),
  ).rejects.toThrow("E2E_RATE_RECOVERY_TIMEOUT");
  expect(time.pauses).toEqual([500]);
});

it("rejects a success delivered after its deadline", async () => {
  const time = clock();
  await expect(
    waitForLoginPermit(
      (remaining) => {
        expect(remaining).toBe(61_000);
        time.advance(61_001);
        return Promise.resolve(302);
      },
      time.pause,
      time.now,
    ),
  ).rejects.toThrow("E2E_RATE_RECOVERY_TIMEOUT");
  expect(time.pauses).toEqual([]);
});

it("fails immediately on unexpected status or transport failure", async () => {
  for (const status of [200, 401, 403, 500, 503]) {
    const time = clock();
    await expect(
      waitForLoginPermit(() => Promise.resolve(status), time.pause, time.now),
    ).rejects.toThrow(`E2E_RATE_RECOVERY_STATUS_${status}`);
    expect(time.pauses).toEqual([]);
  }
  const time = clock();
  await expect(
    waitForLoginPermit(() => Promise.reject(new Error("transport")), time.pause, time.now),
  ).rejects.toThrow("transport");
  expect(time.pauses).toEqual([]);
});

it("never gives the HTTP client a zero or negative timeout at the deadline", async () => {
  const readings = [0, 60_999, 61_000];
  let calls = 0;
  await expect(
    waitForLoginPermit(
      (remaining) => {
        calls += 1;
        expect(remaining).toBe(1);
        return Promise.resolve(429);
      },
      () => Promise.resolve(),
      () => readings.shift() ?? 61_000,
    ),
  ).rejects.toThrow("E2E_RATE_RECOVERY_TIMEOUT");
  expect(calls).toBe(1);
});

const recovery = '<h1 id="sign-in-incomplete" data-sign-in-rate-limited>ClaimGrind is busy.</h1>';
const htmlHeaders = { "content-type": "text/html; charset=utf-8", "retry-after": "1" };
it("accepts a real redirect or the marked sign-in recovery document", () => {
  expect(loginAdmissionStatus(302, { location: "https://issuer.example/authorize" }, "")).toBe(302);
  expect(loginAdmissionStatus(429, htmlHeaders, recovery)).toBe(429);
  expect(() => loginAdmissionStatus(429, htmlHeaders, "<h1>Other page</h1>")).toThrow(
    "E2E_LOGIN_ADMISSION_429",
  );
  for (const delay of ["", "0", "NaN", "-1", "1.5"]) {
    expect(() =>
      loginAdmissionStatus(429, { ...htmlHeaders, "retry-after": delay }, recovery),
    ).toThrow("E2E_LOGIN_ADMISSION_429");
  }
});
it("rejects unrelated statuses, media types and a redirect with no location", () => {
  for (const status of [200, 301, 303, 307, 308, 400, 401, 403, 404, 500, 503]) {
    expect(() => loginAdmissionStatus(status, htmlHeaders, recovery)).toThrow(
      `E2E_LOGIN_ADMISSION_${status}`,
    );
  }
  for (const media of ["", "application/json", "text/plain", "text/htmlp"]) {
    expect(() =>
      loginAdmissionStatus(429, { ...htmlHeaders, "content-type": media }, recovery),
    ).toThrow("E2E_LOGIN_ADMISSION_429");
  }
  expect(() => loginAdmissionStatus(302, {}, "")).toThrow("E2E_LOGIN_CHALLENGE_LOCATION_MISSING");
});
it("never retries unrelated HTML as if it were a limiter refusal", async () => {
  const time = clock();
  let calls = 0;
  await expect(
    waitForLoginPermit(
      () => {
        calls++;
        return Promise.resolve(loginAdmissionStatus(429, htmlHeaders, "<h1>Other page</h1>"));
      },
      time.pause,
      time.now,
    ),
  ).rejects.toThrow("E2E_LOGIN_ADMISSION_429");
  expect(calls).toBe(1);
  expect(time.pauses).toEqual([]);
});

it("admits a late permitted challenge before awaiting its normal provider navigation", async () => {
  const time = clock();
  let finish!: () => void;
  const navigation = new Promise<void>((resolve) => {
    finish = resolve;
  });
  const response = {
    status: () => 302,
    headers: () => ({ location: "https://issuer.example/authorize" }),
    body: () => Promise.resolve(Buffer.alloc(0)),
  };
  const controller = new AbortController();
  await waitForLoginPermit(
    async () => {
      time.advance(60_000);
      const result = await loginAdmissionAttempt(
        Promise.resolve(response),
        navigation,
        controller,
        1_000,
      );
      return result.status;
    },
    time.pause,
    time.now,
  );
  time.advance(2_000);
  finish();
  await navigation;
  expect(time.now()).toBe(62_000);
  expect(controller.signal.aborted).toBe(false);
  expect(time.pauses).toEqual([]);
});
it("propagates navigation failure and bounds an unfinished refusal body", async () => {
  const pendingResponse = Promise.withResolvers<never>().promise;
  const expired = Promise.withResolvers<never>().promise;
  await expect(
    readLoginAdmission(pendingResponse, Promise.reject(new Error("navigation")), expired),
  ).rejects.toThrow("navigation");
  let expire!: (reason: Error) => void;
  const deadline = new Promise<never>((_resolve, reject) => {
    expire = reject;
  });
  const response = {
    status: () => 429,
    headers: () => htmlHeaders,
    body: () => Promise.withResolvers<never>().promise,
  };
  const read = readLoginAdmission(Promise.resolve(response), Promise.resolve(), deadline);
  expire(new Error("deadline"));
  await expect(read).rejects.toThrow("deadline");
});
