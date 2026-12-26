import { act } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useLayoutEffect } from "react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { csvExportTransport } from "@contracts/client";
import { CsvExportButton } from "../../src/components/CsvExportButton";
import type { EndpointCache } from "../../src/hooks/endpointCache";
import { EndpointProvider, useEndpointCache } from "../../src/hooks/EndpointProvider";
import { navigate } from "../../src/routing/navigation";
import { getButton, render, screen, waitFor } from "../support/presentation-test-support";
import { activeRequester } from "../support/human-requester.fixtures";

const payload = "caseReference\r\n";
const started = "CSV download started.";
let endpoints: EndpointCache;
let replies: PromiseWithResolvers<Response>[];
let signals: (AbortSignal | null | undefined)[];
const create = vi.fn(() => "blob:export");
const saved = vi.fn<() => void>();

const Place = ({ shown }: { shown: boolean }) => {
  const provided = useEndpointCache()!;
  useLayoutEffect(() => {
    endpoints = provided;
  }, [provided]);
  return shown ? (
    <CsvExportButton selection={{ query: "case.list", selection: { view: "ALL" } }} />
  ) : null;
};
const file = (requester: string = activeRequester.subject.actorId) =>
  new Response(payload, {
    headers: {
      "content-type": csvExportTransport.mediaType,
      "ClaimGrind-Export-Complete": "true",
      "content-length": String(payload.length),
      "content-encoding": "identity",
      "content-disposition": `attachment; filename="${csvExportTransport.filenames["case.list"]}"`,
      "ClaimGrind-Installation": activeRequester.subject.installationId,
      [csvExportTransport.requesterHeader]: requester,
    },
  });
const answer = async (reply: Response) => {
  await act(async () => {
    replies.at(-1)!.resolve(reply);
    await replies.at(-1)!.promise;
  });
};
const pageEvent = (name: "offline" | "online") => {
  act(() => {
    window.dispatchEvent(new Event(name));
  });
};
/** A list's mask takes its toolbar away with it. */
const open = async () => {
  const workspace = (shown: boolean, scope = "first") => (
    <EndpointProvider scope={scope}>
      <Place shown={shown} />
    </EndpointProvider>
  );
  const { rerender } = render(workspace(true));
  await userEvent.setup().click(getButton("Download CSV"));
  await waitFor(() => {
    expect(replies).toHaveLength(1);
  });
  return {
    show: (shown: boolean, scope?: string) => {
      rerender(workspace(shown, scope));
    },
  };
};

beforeEach(() => {
  navigate("/cases", true);
  replies = [];
  signals = [];
  create.mockClear();
  saved.mockReset();
  vi.stubGlobal("fetch", (_: unknown, init?: RequestInit) => {
    const reply = Promise.withResolvers<Response>();
    replies.push(reply);
    signals.push(init?.signal);
    return reply.promise;
  });
  const NativeUrl = URL;
  vi.stubGlobal(
    "URL",
    class extends NativeUrl {
      static override createObjectURL = create;
      static override revokeObjectURL = vi.fn();
    },
  );
  vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(saved);
});
afterEach(() => {
  vi.unstubAllGlobals();
});

it("saves a file once that finishes while the page is masked and its list is gone", async () => {
  const { show } = await open();
  expect(getButton("Download CSV")).toBeDisabled();
  pageEvent("offline");
  show(false);
  await answer(file());
  await waitFor(() => {
    expect(saved).toHaveBeenCalledTimes(1);
  });
  pageEvent("online");
  show(true);
  expect(screen.getByText(started)).toBeInTheDocument();
  expect(getButton("Download CSV")).toBeEnabled();
  expect(saved).toHaveBeenCalledTimes(1);
  expect(signals.map((signal) => signal?.aborted)).toEqual([false]);
});

it.each([
  ["another person's file", () => file("a0000000-0000-4000-8000-000000000042")],
  ["a file for nobody", () => file("")],
  ["a failure", () => new Response(null, { status: 503 })],
])("%s that arrives while masked saves nothing, and the list says so", async (_, reply) => {
  const { show } = await open();
  pageEvent("offline");
  show(false);
  await answer(reply());
  pageEvent("online");
  show(true);
  expect(await screen.findByRole("alert")).toBeVisible();
  expect(screen.queryByText(started)).toBeNull();
  expect(getButton("Download CSV")).toBeEnabled();
  expect(create).not.toHaveBeenCalled();
});

it.each(["leaving", "a refusal", "the end of the session"] as const)(
  "%s ends an export, and nothing is saved",
  async (cause) => {
    const { show } = await open();
    if (cause === "leaving") {
      act(() => {
        navigate("/settings");
      });
    } else if (cause === "a refusal") {
      act(() => {
        endpoints.observeOperationRefusal();
      });
    } else {
      show(true, "second");
    }
    expect(signals.map((signal) => signal?.aborted)).toEqual([true]);
    await answer(file());
    expect(create).not.toHaveBeenCalled();
    expect(getButton("Download CSV")).toBeEnabled();
    if (cause === "a refusal") {
      expect(screen.getByRole("alert")).toBeVisible();
    } else {
      expect(screen.queryByRole("alert")).toBeNull();
    }
  },
);

it("says that a download failed if the browser refuses the file", async () => {
  await open();
  saved.mockImplementation(() => {
    throw new Error("refused");
  });
  await answer(file());
  expect(await screen.findByRole("alert")).toBeVisible();
  expect(getButton("Download CSV")).toBeEnabled();
});
