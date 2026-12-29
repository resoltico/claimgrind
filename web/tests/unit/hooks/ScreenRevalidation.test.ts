import { expect, it } from "vitest";
import type { ApiResult, EndpointOutcome } from "../../../src/protocol/types";
import { localNotice } from "../../../src/protocol/notices";
import { EndpointCache } from "../../../src/hooks/endpointCache";

it("masks the old display and discards a reply held across reauthorization", async () => {
  const cache = new EndpointCache();
  const display = cache.display();
  const oldReply: ApiResult<EndpointOutcome> = {
    kind: "deliveryFailure",
    notice: localNotice("downloadFailed"),
  };
  const key = "held";
  const request = Promise.withResolvers<ApiResult<EndpointOutcome>>();
  const cached = cache.fetch(key, () => request.promise);
  cache.changeDisplay(false);
  expect(cache.admitsDisplay(display)).toBe(false);
  expect(cache.snapshot(key).previous).toBeNull();
  cache.changeDisplay(true);
  request.resolve(oldReply);
  expect((await cached).result).not.toEqual(oldReply);
  expect(cache.snapshot(key).result).toBeNull();
});
