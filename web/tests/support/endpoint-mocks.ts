import { afterEach, vi, type Mock } from "vitest";
import type { EndpointId, Representation, RequestByEndpoint } from "@contracts/client";
import type { ApiResult, EndpointOutcome, ServiceResponse } from "../../src/api/service";
import * as api from "../../src/api/service";
type Handler = (
  credential: string,
  input: RequestByEndpoint[EndpointId],
  signal?: AbortSignal,
) => Promise<ApiResult<EndpointOutcome>>;
type EndpointFunction<K extends EndpointId> = (
  credential: string,
  input: RequestByEndpoint[K],
  signal?: AbortSignal,
) => Promise<ApiResult<ServiceResponse<K>>>;
const mocks = new Map<EndpointId, unknown>();
export const getEndpointMock = <K extends EndpointId>(endpoint: K): Mock<EndpointFunction<K>> => {
  const mock = mocks.get(endpoint);
  if (mock === undefined) {
    throw new Error(`No endpoint mock for ${endpoint}.`);
  }
  return mock as Mock<EndpointFunction<K>>;
};
const handlers = new Map<string, Handler>();
afterEach(() => {
  handlers.clear();
  mocks.clear();
  vi.restoreAllMocks();
});
export const mockEndpoint = <K extends EndpointId, R extends Representation = "HUMAN">(
  endpoint: K,
  representation?: R,
) => {
  const mock =
    vi.fn<
      (
        credential: string,
        input: RequestByEndpoint[K],
        signal?: AbortSignal,
      ) => Promise<ApiResult<ServiceResponse<K, R>>>
    >();
  if (!vi.isMockFunction(api.requestEndpoint)) {
    handlers.clear();
    const original = api.requestEndpoint;
    vi.spyOn(api, "requestEndpoint").mockImplementation(
      (id, credential, input, signal, installationId, format: Representation = "HUMAN") => {
        const handler = handlers.get(`${id}:${format}`);
        return handler === undefined
          ? original(id, credential, input, signal, installationId, format)
          : handler(credential, input, signal);
      },
    );
  }
  handlers.set(`${endpoint}:${representation ?? "HUMAN"}`, (credential, input, signal) => {
    const endpointRequest = input as RequestByEndpoint[typeof endpoint];
    return mock(credential, endpointRequest, signal);
  });
  mocks.set(endpoint, mock);
  return mock;
};
