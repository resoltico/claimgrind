import { workBasis } from "../../support/inputs";
import { act, renderHook, waitFor } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import * as api from "../../../src/api/service";
import type { ApiResult, ServiceResponse } from "../../../src/api/service";
import { useEndpoint } from "../../../src/hooks/useEndpoint";
import { useEndpointPage } from "../../../src/hooks/useEndpointPage";
import { TestProviders } from "../../support/presentation-test-support";
type ListResponse = ServiceResponse<"case.list">;
const result = (reference: string, nextCursor: string | null = null): ApiResult<ListResponse> => ({
  kind: "outcome",
  status: 200,
  value: {
    representation: "HUMAN",
    outcome: {
      kind: "SUCCEEDED",
      document: {
        screen: {
          regions: [
            {
              role: "RESULTS",
              content: {
                kind: "TABLE",
                columns: [
                  {
                    key: "reference",
                    labelId: "field.caseReference.label",
                    prominence: "PRIMARY",
                    joins: null,
                    isMoney: false,
                  },
                ],
                rows: [
                  {
                    key: "20000000-0000-4000-8000-000000000001",
                    link: {
                      endpoint: "case.get",
                      input: {
                        target: { kind: "ID", caseId: "20000000-0000-4000-8000-000000000001" },
                      },
                    },
                    values: [{ kind: "REFERENCE", value: reference }],
                  },
                ],
                sections: [],
              },
            },
          ],
        },
        subject: { kind: "LIST" },
        actions: [],
        links: [],
        history: null,
        nextCursor,
        basis: { kind: "SNAPSHOT", observation: workBasis },
        disclosure: "CURRENT",
      },
    },
  },
});
const selectPage = (response: ListResponse) => {
  if (response.outcome.kind !== "SUCCEEDED") {
    return null;
  }
  const { document } = response.outcome;
  if (document.basis.kind !== "SNAPSHOT") {
    return null;
  }
  return {
    basis: document.basis.observation,
    screen: document.screen,
    disclosure: document.disclosure,
    items: document.screen.regions.flatMap((region) =>
      region.content.kind === "TABLE"
        ? region.content.rows.flatMap((row) =>
            row.values.flatMap((value) => (value.kind === "REFERENCE" ? [value.value] : [])),
          )
        : [],
    ),
    nextCursor: document.nextCursor,
  };
};
const pageInput = (cursor: string | null) => ({
  limit: 50,
  ...(cursor === null ? {} : { cursor }),
});
const connect = (
  request: (cursor: string | null, signal: AbortSignal) => Promise<ApiResult<ListResponse>>,
) =>
  vi
    .spyOn(api, "requestEndpoint")
    .mockImplementation((_endpoint, _credential, body, signal) =>
      request("cursor" in body ? (body.cursor ?? null) : null, signal!),
    );
afterEach(() => vi.restoreAllMocks());
it("discards an aborted keyed read instead of replacing its newer response", async () => {
  let finish: (value: ApiResult<ListResponse>) => void = () => undefined;
  const first = new Promise<ApiResult<ListResponse>>((resolve) => {
    finish = resolve;
  });
  connect(
    vi
      .fn<(cursor: string | null, signal: AbortSignal) => Promise<ApiResult<ListResponse>>>()
      .mockReturnValueOnce(first)
      .mockResolvedValueOnce(result("new")),
  );
  const view = renderHook(({ cursor }) => useEndpoint("case.list", { limit: 50, cursor }), {
    initialProps: { cursor: "first" },
    wrapper: TestProviders,
  });
  view.rerender({ cursor: "second" });
  finish(result("old"));
  await waitFor(() => {
    expect(
      view.result.current.value?.outcome.kind === "SUCCEEDED"
        ? selectPage(view.result.current.value)?.items
        : null,
    ).toEqual(["new"]);
  });
});
it("aborts a page still under way when the person returns to the first one", async () => {
  let finish: (value: ApiResult<ListResponse>) => void = () => undefined;
  const first = new Promise<ApiResult<ListResponse>>((resolve) => {
    finish = resolve;
  });
  const request = vi
    .fn<(cursor: string | null, signal: AbortSignal) => Promise<ApiResult<ListResponse>>>()
    .mockResolvedValueOnce(result("first", "next"))
    .mockReturnValueOnce(first)
    .mockResolvedValueOnce(result("new"));
  connect(request);
  const view = renderHook(
    () =>
      useEndpointPage<"case.list", string, NonNullable<ReturnType<typeof selectPage>>>(
        "case.list",
        pageInput,
        selectPage,
      ),
    { wrapper: TestProviders },
  );
  await waitFor(() => {
    expect(view.result.current.items).toEqual(["first"]);
  });
  act(() => {
    view.result.current.moves.next!();
  });
  act(() => {
    view.result.current.moves.first();
  });
  finish(result("old"));
  await waitFor(() => {
    expect(view.result.current.items).toEqual(["new"]);
  });
});
it("coalesces duplicate page loads for one in-flight cursor", async () => {
  let finish: (value: ApiResult<ListResponse>) => void = () => undefined;
  const pending = new Promise<ApiResult<ListResponse>>((resolve) => {
    finish = resolve;
  });
  const request = vi.fn(() => pending);
  connect(request);
  const view = renderHook(
    () =>
      useEndpointPage<"case.list", string, NonNullable<ReturnType<typeof selectPage>>>(
        "case.list",
        pageInput,
        selectPage,
      ),
    { wrapper: TestProviders },
  );
  await waitFor(() => {
    expect(request).toHaveBeenCalledOnce();
  });
  act(() => {
    view.result.current.retry();
    view.result.current.retry();
  });
  expect(request).toHaveBeenCalledOnce();
  await act(async () => {
    finish(result("same"));
    await pending;
  });
  expect(view.result.current.items).toEqual(["same"]);
});
it("starts a changed read input at the same cursor while its cancelled predecessor is pending", async () => {
  let finish: (value: ApiResult<ListResponse>) => void = () => undefined;
  const first = new Promise<ApiResult<ListResponse>>((resolve) => {
    finish = resolve;
  });
  const request = vi
    .fn<(cursor: string | null, signal: AbortSignal) => Promise<ApiResult<ListResponse>>>()
    .mockReturnValueOnce(first)
    .mockResolvedValueOnce(result("full"));
  connect(request);
  const initial = (cursor: string | null) => ({ ...pageInput(cursor), limit: 50 });
  const changed = (cursor: string | null) => ({ ...pageInput(cursor), limit: 25 });
  const view = renderHook(
    ({ input }) =>
      useEndpointPage<"case.list", string, NonNullable<ReturnType<typeof selectPage>>>(
        "case.list",
        input,
        selectPage,
      ),
    { initialProps: { input: initial }, wrapper: TestProviders },
  );
  await waitFor(() => {
    expect(request).toHaveBeenCalledOnce();
  });
  view.rerender({ input: changed });
  await waitFor(() => {
    expect(view.result.current.items).toEqual(["full"]);
  });
  expect(request.mock.calls[0]?.[1].aborted).toBe(true);
  await act(async () => {
    finish(result("obsolete"));
    await first;
  });
  expect(view.result.current.items).toEqual(["full"]);
});
it("does not start a scheduled initial page read after its owner unmounts", async () => {
  const request = vi.fn((_cursor: string | null, _signal: AbortSignal) =>
    Promise.resolve(result("fresh")),
  );
  connect(request);
  const usePage = () =>
    useEndpointPage<"case.list", string, NonNullable<ReturnType<typeof selectPage>>>(
      "case.list",
      pageInput,
      selectPage,
    );
  const removed = renderHook(usePage, { wrapper: TestProviders });
  removed.unmount();
  await act(() => Promise.resolve());
  expect(request).not.toHaveBeenCalled();
  const mounted = renderHook(usePage, { wrapper: TestProviders });
  await waitFor(() => {
    expect(mounted.result.current.items).toHaveLength(1);
  });
  mounted.unmount();
  expect(request.mock.calls[0]?.[1].aborted).toBe(true);
});
