import { withReviewContext } from "../../../support/review-context.fixtures";
import { act, fireEvent, within } from "@testing-library/react";
import { service } from "../../../../src/api/service";
import { operationAffordance } from "../../../support/affordances.fixtures";
import { closeReview, closeReceipt } from "../../../support/operation-documents.fixtures";
import { openedTimelineEntry, timelineDocument } from "../../../support/timeline-document.fixtures";
import { waitForReviewConfirm } from "../../../support/review-controls";
import userEvent from "@testing-library/user-event";
import type { HumanDocument, RegionRow, ResponseFor } from "@contracts/client";
import { afterEach, expect, test, vi } from "vitest";
import { useEndpointCache } from "../../../../src/hooks/EndpointProvider";
import { RequesterContext } from "../../../../src/hooks/useRequesterContext";
import { JournalContext } from "../../../../src/recovery/JournalContext";
import { RecoveryProvider } from "../../../../src/recovery/RecoveryContext";
import { ObservedReceipt } from "../../../../src/features/operation/ObservedReceipt";
import { recoveryRecord } from "../../../support/recovery.fixtures";
import type { EndpointCache } from "../../../../src/hooks/endpointCache";
import { CaseDetail } from "../../../../src/features/case/CaseDetail";
import { CaseAttachments } from "../../../../src/features/case/CaseAttachments";
import { mockEndpoint } from "../../../support/endpoint-mocks";
import { leaseClock } from "../../../support/lease-clock";
import { humanReadReply } from "../../../support/human-read-reply.fixtures";
import { current } from "../../../support/operation-form.fixtures";
import { activeRequester } from "../../../support/human-requester.fixtures";
import type { CurrentCase } from "../../../../src/protocol/types";
import { definition } from "../../../support/service-ui.fixtures";
import {
  render,
  screen,
  testWorkspaceIdentity,
  waitFor,
} from "../../../support/presentation-test-support";

const selected = { kind: "ID" as const, caseId: current.subject.caseId };
const filename = "private_disclosure_canary.png";
const attachmentId = "a0000000-0000-4000-8000-000000000001";
const caseWithAttachments = {
  ...current,
  links: [
    {
      rel: "ATTACHMENTS",
      labelId: "section.attachments.label",
      link: { endpoint: "case.attachments", input: { target: selected } },
    },
  ],
} as const;
const attachmentList = (actions: NonNullable<RegionRow["actions"]> = []): HumanDocument => ({
  ...current,
  subject: { kind: "LIST" },
  attachmentObservation: { caseId: selected.caseId, sequence: 3 },
  actions: [],
  screen: {
    regions: [
      {
        role: "ATTACHMENTS",
        titleId: "section.attachments.label",
        content: {
          kind: "TABLE",
          columns: [
            {
              key: "attachmentName",
              labelId: "field.attachmentName.label",
              prominence: "PRIMARY",
              joins: null,
              isMoney: false,
            },
            {
              key: "attachmentLength",
              labelId: "field.attachmentLength.label",
              prominence: "SECONDARY",
              joins: null,
              isMoney: false,
            },
          ],
          rows: [
            {
              key: attachmentId,
              actions,
              values: [
                { kind: "NARRATIVE", value: filename },
                { kind: "COUNT", value: 3 },
              ],
              transfers: [
                {
                  kind: "DOWNLOAD",
                  labelId: "endpoint.attachment.download.label",
                  request: { target: selected, attachmentId },
                  delivery: {
                    name: filename,
                    length: 3,
                    sha256: "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
                  },
                },
                {
                  kind: "PREVIEW",
                  labelId: "endpoint.attachment.preview.label",
                  request: { target: selected, attachmentId },
                  delivery: {
                    name: filename,
                    length: 3,
                    sha256: "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
                  },
                },
              ],
            },
          ],
        },
      },
    ],
  },
});
const admitted = attachmentList();

const CacheDriver = ({ capture }: { capture: (value: EndpointCache) => void }) => {
  const cache = useEndpointCache()!;
  capture(cache);
  return null;
};
const setup = async (actions: HumanDocument["actions"] = []) => {
  const added = vi.fn();
  const scope = new Array<EndpointCache>();
  const changed = vi.fn();
  const list = mockEndpoint("case.attachments");
  list.mockResolvedValueOnce({
    kind: "outcome",
    status: 200,
    value: humanReadReply("case.attachments", { ...admitted, actions }),
  });
  const pendingList = Promise.withResolvers<Awaited<ReturnType<typeof list>>>();
  list.mockReturnValue(pendingList.promise);
  const workspace = (
    available: boolean,
    selectedCase: CurrentCase | null = caseWithAttachments,
    requester = activeRequester,
  ) => (
    <RequesterContext value={requester}>
      <CacheDriver
        capture={(value) => {
          scope[0] = value;
        }}
      />
      <CaseAttachments
        caseId={selectedCase?.subject.caseId ?? selected.caseId}
        current={selectedCase}
        editing={false}
        disclosureAvailable={available}
        authoringAvailable
        onAdd={added}
        onWithdraw={vi.fn()}
        onDisclosureChanged={changed}
      />
    </RequesterContext>
  );
  const { rerender } = render(workspace(true));
  expect(await screen.findByText(filename)).toBeVisible();
  return {
    added,
    changed,
    list,
    cache: scope[0]!,
    /** The case is asked for again, while its attachments may already be back. */
    checkCase: (checking: boolean) => {
      rerender(workspace(true, checking ? null : caseWithAttachments));
    },
    leave: () => {
      rerender(<p>Another place</p>);
    },
    setAvailable: (available: boolean) => {
      rerender(workspace(available));
    },
    changeSelection: () => {
      rerender(
        workspace(true, {
          ...caseWithAttachments,
          subject: { ...current.subject, caseId: "b0000000-0000-4000-8000-000000000042" },
        }),
      );
    },
    changeOwner: () => {
      rerender(
        workspace(true, caseWithAttachments, {
          ...activeRequester,
          subject: {
            ...activeRequester.subject,
            actorId: "a0000000-0000-4000-8000-000000000042",
          },
        }),
      );
    },
  };
};

const headers = {
  "content-type": "application/json",
  "ClaimGrind-Installation": testWorkspaceIdentity.installationId,
  "ClaimGrind-Case": selected.caseId,
  "ClaimGrind-Attachment": attachmentId,
};
const rowMenu = () => screen.getByRole("button", { name: /^Actions for /u });
const chooseAttachmentAction = async (name: string | RegExp, user = userEvent.setup()) => {
  await user.click(await screen.findByRole("button", { name: /^Actions for /u }));
  await user.click(screen.getByRole("menuitem", { name }));
};
const download = () => chooseAttachmentAction("Download");

const resourceUnavailable = {
  outcome: {
    kind: "REJECTED",
    rejection: {
      kind: "REFUSED",
      advice: {
        message: { messageId: "diagnostic.RESOURCE_UNAVAILABLE", arguments: [] },
        action: "ASK_FOR_ACCESS",
      },
    },
  },
} as const;
const sessionRejected = { hostFailure: { code: "SESSION_REJECTED", phase: "NOT_STARTED" } };

afterEach(() => {
  vi.unstubAllGlobals();
  Reflect.deleteProperty(HTMLImageElement.prototype, "decode");
});

test.each([
  [
    200,
    {
      outcome: {
        kind: "REJECTED",
        rejection: {
          diagnostic: { code: "RESOURCE_UNAVAILABLE", action: "ASK_FOR_ACCESS" },
          advice: resourceUnavailable.outcome.rejection.advice,
        },
      },
    },
  ],
  [401, sessionRejected],
])(
  "masks stale attachment rows and preserves feedback after a disclosure refusal with status %i",
  async (status, body) => {
    vi.stubGlobal("fetch", () =>
      Promise.resolve(new Response(JSON.stringify(body), { status, headers })),
    );
    const { changed, list } = await setup();
    await download();
    await waitFor(() => {
      expect(changed).toHaveBeenCalledTimes(1);
    });
    expect(list).toHaveBeenCalledTimes(2);
    expect(screen.queryByText(filename)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /^Actions for /u })).not.toBeInTheDocument();
    expect(await screen.findByRole("alert")).toBeVisible();
  },
);

test("keeps download focused and retries by keyboard after a typed store fault", async () => {
  const failure = () =>
    new Response(
      JSON.stringify({
        outcome: {
          kind: "FAILED",
          fault: {
            code: "CORE_STORE_UNAVAILABLE",
            action: "RETRY_SAFE",
            messageId: "fault.CORE_STORE_UNAVAILABLE",
          },
        },
      }),
      { headers, status: 503 },
    );
  const held = Promise.withResolvers<Response>();
  const fetch = vi
    .fn()
    .mockReturnValueOnce(held.promise)
    .mockImplementation(() => Promise.resolve(failure()));
  vi.stubGlobal("fetch", fetch);
  const { changed, list } = await setup();
  const button = rowMenu();
  const user = userEvent.setup();
  act(() => {
    button.focus();
  });
  await user.keyboard("{Enter}");
  await user.keyboard("{Enter}");
  await waitFor(() => {
    expect(button).toHaveAttribute("aria-disabled", "true");
  });
  expect(button).toHaveFocus();
  expect(fetch).toHaveBeenCalledTimes(1);
  await user.keyboard("{Enter}");
  expect(fetch).toHaveBeenCalledTimes(1);

  await act(async () => {
    held.resolve(failure());
    await held.promise;
  });
  expect(await screen.findByRole("alert")).toHaveTextContent("ClaimGrind storage is unavailable.");
  expect(changed).not.toHaveBeenCalled();
  expect(list).toHaveBeenCalledTimes(1);
  expect(screen.getByText(filename)).toBeVisible();
  expect(button).toBeEnabled();
  expect(button).toHaveFocus();
  await chooseAttachmentAction("Download", user);
  await waitFor(() => {
    expect(fetch).toHaveBeenCalledTimes(2);
  });
});

const mockPreview = (digest: () => Promise<ArrayBuffer>, url: string, mediaType = "image/png") => {
  vi.stubGlobal("crypto", { subtle: { digest } });
  vi.stubGlobal("fetch", () =>
    Promise.resolve(
      new Response("abc", {
        headers: {
          "content-type": mediaType,
          "content-length": "3",
          "content-encoding": "identity",
          "ClaimGrind-Installation": testWorkspaceIdentity.installationId,
          "ClaimGrind-Requester": testWorkspaceIdentity.actorId,
          "ClaimGrind-Case": selected.caseId,
          "ClaimGrind-Attachment": attachmentId,
          "cache-control": "no-store, no-transform",
          "Content-Digest": "sha-256=:ungWv48Bz+pBQUDeXa4iI7ADYaOWF3qctBD/YfIAFa0=:",
        },
      }),
    ),
  );
  const create = vi.fn(() => url);
  const revoke = vi.fn();
  const OriginalUrl = URL;
  vi.stubGlobal(
    "URL",
    class extends OriginalUrl {
      static override createObjectURL = create;
      static override revokeObjectURL = revoke;
    },
  );
  return { create, revoke };
};

test("opening the same PDF again always replaces the viewer frame", async () => {
  const hash = Uint8Array.from(atob("ungWv48Bz+pBQUDeXa4iI7ADYaOWF3qctBD/YfIAFa0="), (byte) =>
    byte.charCodeAt(0),
  ).buffer;
  const digest = vi.fn(() => Promise.resolve(hash));
  mockPreview(digest, "blob:unexpected", "application/pdf");
  await setup();
  await chooseAttachmentAction("Try preview");
  const previous = await screen.findByTitle("Try preview");
  await chooseAttachmentAction("Try preview");
  await waitFor(() => {
    expect(digest).toHaveBeenCalledTimes(2);
    expect(screen.getByTitle("Try preview")).not.toBe(previous);
  });
  expect(previous).not.toBeInTheDocument();
});

test.each(["selection", "owner", "withdrawal", "erasure", "access refusal"] as const)(
  "removes a PDF frame with a pending page after %s and ignores its late reply",
  async (cause) => {
    const hash = Uint8Array.from(atob("ungWv48Bz+pBQUDeXa4iI7ADYaOWF3qctBD/YfIAFa0="), (byte) =>
      byte.charCodeAt(0),
    ).buffer;
    const { create } = mockPreview(
      () => Promise.resolve(hash),
      "blob:unexpected",
      "application/pdf",
    );
    const port: {
      onmessage: ((event: MessageEvent<unknown>) => void) | null;
      close: () => void;
      postMessage: (message: unknown) => void;
    } = { onmessage: null, close: vi.fn(), postMessage: vi.fn() };
    function channel() {
      return { port1: port, port2: {} };
    }
    vi.stubGlobal("MessageChannel", channel);
    const { cache, list, changed, changeOwner, changeSelection } = await setup();
    const user = userEvent.setup();
    await chooseAttachmentAction("Try preview", user);
    const frame = await screen.findByTitle("Try preview");
    if (!(frame instanceof HTMLIFrameElement) || frame.contentWindow === null) {
      throw new Error("Expected an admitted PDF frame.");
    }
    vi.spyOn(frame.contentWindow, "postMessage").mockReturnValue(undefined);
    fireEvent.load(frame);
    const reply = port.onmessage;
    if (reply === null) {
      throw new Error("Expected a connection to the PDF frame.");
    }
    const rendered = (requestId: number, page: number) => {
      act(() => {
        reply(new MessageEvent("message", { data: { requestId, page, pageCount: 2 } }));
      });
    };
    rendered(1, 1);
    expect(screen.getByText("Page 1 of 2")).toBeVisible();
    await user.click(screen.getByRole("button", { name: "Next page" }));
    expect(port.postMessage).toHaveBeenCalledWith({ requestId: 2, page: 2 });

    switch (cause) {
      case "selection":
        changeSelection();
        break;
      case "owner":
        changeOwner();
        break;
      case "withdrawal":
        act(() => {
          cache.confirmAttachmentChange(selected.caseId, 4);
        });
        break;
      case "erasure":
        act(() => {
          cache.observeAttachmentErasure(selected.caseId);
        });
        break;
      case "access refusal":
        list.mockResolvedValue({
          kind: "outcome",
          status: 200,
          value: { representation: "HUMAN", ...resourceUnavailable },
        });
        act(() => {
          cache.invalidate();
        });
        await waitFor(() => {
          expect(changed).toHaveBeenCalledTimes(1);
        });
        break;
    }
    expect(port.close).toHaveBeenCalledTimes(1);
    expect(frame).not.toBeInTheDocument();
    rendered(2, 2);
    expect(screen.queryByText("Page 2 of 2")).not.toBeInTheDocument();
    expect(create).not.toHaveBeenCalled();
  },
);

test("discards a valid preview whose digest completes after a newer attachment disclosure", async () => {
  const pendingHash = Promise.withResolvers<ArrayBuffer>();
  const hash = vi.fn(() => pendingHash.promise);
  const { create } = mockPreview(hash, "blob:late-preview");
  const { cache } = await setup();
  await chooseAttachmentAction("Try preview");
  await waitFor(() => {
    expect(hash).toHaveBeenCalledTimes(1);
  });
  act(() => {
    cache.observeAttachmentDisclosure(selected.caseId, 4);
  });
  expect(screen.queryByText(filename)).not.toBeInTheDocument();
  await act(async () => {
    pendingHash.resolve(
      Uint8Array.from(atob("ungWv48Bz+pBQUDeXa4iI7ADYaOWF3qctBD/YfIAFa0="), (byte) =>
        byte.charCodeAt(0),
      ).buffer,
    );
    await pendingHash.promise;
  });
  expect(create).not.toHaveBeenCalled();
  expect(screen.queryByRole("img", { name: filename })).not.toBeInTheDocument();
});

const listed = (sequence = 3, sha256?: string) => {
  const document = structuredClone(admitted);
  const [region] = document.screen.regions;
  if (sha256 !== undefined && region?.content.kind === "TABLE") {
    for (const { transfers } of region.content.rows) {
      for (const { delivery } of transfers ?? []) {
        Object.assign(delivery, { sha256 });
      }
    }
  }
  return {
    kind: "outcome" as const,
    status: 200,
    value: humanReadReply("case.attachments", {
      ...document,
      attachmentObservation: { caseId: selected.caseId, sequence },
    }),
  };
};
const abcHash = () =>
  Promise.resolve(
    Uint8Array.from(atob("ungWv48Bz+pBQUDeXa4iI7ADYaOWF3qctBD/YfIAFa0="), (byte) =>
      byte.charCodeAt(0),
    ).buffer,
  );
const pageEvent = (name: "offline" | "online") => {
  act(() => {
    window.dispatchEvent(new Event(name));
  });
};
const decodes = () => {
  Object.defineProperty(HTMLImageElement.prototype, "decode", {
    configurable: true,
    value: () => Promise.resolve(),
  });
};

test("an open preview stays through refreshes and returns after a mask, without another transfer", async () => {
  decodes();
  const { create, revoke } = mockPreview(abcHash, "blob:preview");
  const { cache, list } = await setup();
  list.mockResolvedValue(listed());
  await chooseAttachmentAction("Try preview");
  const picture = await screen.findByRole("img", { name: filename });
  const close = screen.getByRole("button", { name: "Close" });
  await waitFor(() => {
    expect(close).toHaveFocus();
  });
  for (const _ of [1, 2, 3]) {
    await act(() => cache.refreshes.revalidate());
  }
  expect(list).toHaveBeenCalledTimes(4);
  expect(picture).toBeVisible();
  expect(close).toHaveFocus();

  const pending = Promise.withResolvers<ReturnType<typeof listed>>();
  list.mockReturnValue(pending.promise);
  pageEvent("offline");
  expect(screen.queryByRole("img", { name: filename })).toBeNull();
  pageEvent("online");
  expect(screen.queryByRole("img", { name: filename })).toBeNull();
  await act(async () => {
    pending.resolve(listed());
    await pending.promise;
  });
  expect(await screen.findByRole("img", { name: filename })).toBeVisible();
  expect(create).toHaveBeenCalledTimes(1);
  expect(revoke).not.toHaveBeenCalled();

  await userEvent.setup().click(screen.getByRole("button", { name: "Close" }));
  expect(revoke).toHaveBeenCalledTimes(1);
  expect(rowMenu()).toHaveFocus();
});

test.each([
  ["another sequence", 4, undefined],
  ["another file under the same name", 3, "b".repeat(64)],
])(
  "a refresh that brings %s closes the preview, drops the file and says why",
  async (_, sequence, digest) => {
    decodes();
    const { revoke } = mockPreview(abcHash, "blob:preview");
    const { cache, list } = await setup();
    list.mockResolvedValue(listed(sequence, digest));
    await chooseAttachmentAction("Try preview");
    await screen.findByRole("img", { name: filename });
    await act(() => cache.refreshes.revalidate());
    expect(await screen.findByRole("alert")).toHaveTextContent(
      "The preview closed because the attachments changed.",
    );
    expect(screen.queryByRole("img", { name: filename })).toBeNull();
    expect(revoke).toHaveBeenCalledTimes(1);
    expect(rowMenu()).toHaveFocus();
  },
);

test("a refresh that brings another sequence keeps the list and the focus in it", async () => {
  const { cache, list } = await setup();
  list.mockClear();
  list.mockResolvedValue(listed(4));
  const menu = rowMenu();
  act(() => {
    menu.focus();
  });
  await act(() => cache.refreshes.revalidate());
  expect(cache.attachmentDisclosure(selected.caseId)).toBe(4);
  expect(rowMenu()).toBe(menu);
  expect(menu).toHaveFocus();
  expect(list).toHaveBeenCalledTimes(1);
});

test("why a download failed is announced once, and only shown again after a mask", async () => {
  vi.stubGlobal("fetch", vi.fn().mockRejectedValue(new Error("unreachable")));
  const { cache, list } = await setup();
  list.mockImplementation(() => Promise.resolve(listed()));
  await download();
  const reason = (await screen.findByRole("alert")).textContent;
  act(() => {
    cache.maskDisplay();
  });
  expect(screen.queryByText(reason)).toBeNull();
  expect(await screen.findByText(reason)).toBeVisible();
  expect(screen.queryByRole("alert")).toBeNull();
  // Another failure for the same reason is news.
  await download();
  await waitFor(() => {
    expect(screen.getByRole("alert")).toHaveTextContent(reason);
  });
});

test("a document returns after a mask on the page that was on show", async () => {
  mockPreview(abcHash, "blob:unexpected", "application/pdf");
  const { list } = await setup();
  list.mockResolvedValue(listed());
  const asked: unknown[] = [];
  const given: number[] = [];
  const ports: { onmessage: ((event: MessageEvent<unknown>) => void) | null }[] = [];
  function channel() {
    const port = {
      onmessage: null,
      close: vi.fn(),
      postMessage: (message: unknown, transfer: Transferable[] = []) => {
        for (const memory of transfer) {
          given.push(memory instanceof ArrayBuffer ? memory.byteLength : 0);
        }
        asked.push(structuredClone(message, { transfer }));
      },
    };
    ports.push(port);
    return { port1: port, port2: {} };
  }
  vi.stubGlobal("MessageChannel", channel);
  await chooseAttachmentAction("Try preview");
  const loaded = async (requestId: number, page: number) => {
    const frame = await screen.findByTitle<HTMLIFrameElement>("Try preview");
    vi.spyOn(frame.contentWindow!, "postMessage").mockReturnValue(undefined);
    fireEvent.load(frame);
    act(() => {
      ports.at(-1)!.onmessage!(
        new MessageEvent("message", { data: { requestId, page, pageCount: 3 } }),
      );
    });
  };
  await loaded(1, 1);
  await userEvent.setup().click(screen.getByRole("button", { name: "Next page" }));
  pageEvent("offline");
  expect(screen.queryByTitle("Try preview")).toBeNull();
  pageEvent("online");
  await loaded(1, 2);
  expect(asked.at(-1)).toEqual({ requestId: 1, page: 2 });
  expect(screen.getByText("Page 2 of 3")).toBeVisible();
  expect(given).toEqual([3, 3]);
});

/** A download whose reply waits until the test lets it go. */
const heldDownload = () => {
  const reply = Promise.withResolvers<Response>();
  const signals: (AbortSignal | null | undefined)[] = [];
  const { create } = mockPreview(abcHash, "blob:download");
  vi.stubGlobal("fetch", (_: unknown, init?: RequestInit) => {
    signals.push(init?.signal);
    return reply.promise;
  });
  const saved = vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(() => undefined);
  saved.mockClear();
  return {
    saved,
    create,
    signals,
    answer: async (override: Record<string, string> = {}) => {
      await act(async () => {
        reply.resolve(
          new Response("abc", {
            headers: {
              "content-type": "application/octet-stream",
              "content-length": "3",
              "content-encoding": "identity",
              "content-disposition": `attachment; filename*=UTF-8''${filename}`,
              "ClaimGrind-Installation": testWorkspaceIdentity.installationId,
              "ClaimGrind-Requester": testWorkspaceIdentity.actorId,
              "ClaimGrind-Case": selected.caseId,
              "ClaimGrind-Attachment": attachmentId,
              "cache-control": "no-store, no-transform",
              "Content-Digest": "sha-256=:ungWv48Bz+pBQUDeXa4iI7ADYaOWF3qctBD/YfIAFa0=:",
              ...override,
            },
          }),
        );
        await reply.promise;
      });
    },
  };
};

test("a download goes on through masks and refreshes and is saved once, also while masked", async () => {
  const clock = leaseClock();
  const { saved, answer, signals } = heldDownload();
  const { cache, list } = await setup();
  list.mockResolvedValue(listed());
  await download();
  await screen.findByText("Attachment transfer in progress.");
  for (const _ of [1, 2, 3]) {
    clock.pass(13_000);
    await act(() => cache.refreshes.revalidate());
  }
  act(() => {
    cache.invalidate();
  });
  expect(await screen.findByText("Attachment transfer in progress.")).toBeVisible();
  pageEvent("offline");
  expect(screen.queryByText("Attachment transfer in progress.")).toBeNull();
  await answer();
  await waitFor(() => {
    expect(saved).toHaveBeenCalledTimes(1);
  });
  expect(signals.map((signal) => signal?.aborted)).toEqual([false]);
  pageEvent("online");
  await screen.findByText(filename);
  expect(screen.queryByText("Attachment transfer in progress.")).toBeNull();
  expect(screen.queryByRole("alert")).toBeNull();
  expect(saved).toHaveBeenCalledTimes(1);
});

test("another person's file that arrives while the page is masked is dropped, and the page says so", async () => {
  const { saved, create, answer } = heldDownload();
  const { list } = await setup();
  list.mockResolvedValue(listed());
  await download();
  await screen.findByText("Attachment transfer in progress.");
  pageEvent("offline");
  await answer({ "ClaimGrind-Requester": "a0000000-0000-4000-8000-000000000042" });
  expect(create).not.toHaveBeenCalled();
  pageEvent("online");
  expect(await screen.findByRole("alert")).toBeVisible();
  expect(rowMenu()).toBeEnabled();
  expect(saved).not.toHaveBeenCalled();
});

test.each(["cancel", "refusal", "erasure", "another person", "leaving the case"] as const)(
  "%s ends a download, and nothing is saved",
  async (cause) => {
    const { saved, create, answer, signals } = heldDownload();
    const { cache, list, changeOwner, leave } = await setup();
    list.mockResolvedValue(listed());
    await download();
    await screen.findByText("Attachment transfer in progress.");
    switch (cause) {
      case "cancel":
        await userEvent.setup().click(screen.getByRole("button", { name: "Cancel transfer" }));
        expect(rowMenu()).toHaveFocus();
        break;
      case "refusal":
        act(() => {
          cache.observeOperationRefusal();
        });
        break;
      case "erasure":
        act(() => {
          cache.observeAttachmentErasure(selected.caseId);
        });
        break;
      case "another person":
        changeOwner();
        break;
      case "leaving the case":
        leave();
        break;
    }
    expect(signals.map((signal) => signal?.aborted)).toEqual([true]);
    await answer();
    expect(create).not.toHaveBeenCalled();
    expect(saved).not.toHaveBeenCalled();
    if (cause === "refusal") {
      expect(await screen.findByRole("alert")).toBeVisible();
      expect(rowMenu()).toBeEnabled();
    }
  },
);

test("a chosen file that was read during a mask reaches its form once the case is back", async () => {
  vi.stubGlobal("crypto", { subtle: { digest: abcHash } });
  const add = operationAffordance("attachment.add", { kind: "ATTACHMENT", target: selected });
  const { added, list, checkCase } = await setup([add]);
  list.mockResolvedValue({
    ...listed(),
    value: humanReadReply("case.attachments", { ...admitted, actions: [add] }),
  });
  const read = Promise.withResolvers<ArrayBuffer>();
  const file = new File(["abc"], "chosen.txt");
  Object.defineProperty(file, "arrayBuffer", { value: () => read.promise });
  await userEvent
    .setup()
    .upload(document.querySelector<HTMLInputElement>("input[type=file]")!, file);
  pageEvent("offline");
  await act(async () => {
    read.resolve(Uint8Array.of(97, 98, 99).buffer);
    await read.promise;
  });
  checkCase(true);
  pageEvent("online");
  await screen.findByText(filename);
  expect(added).not.toHaveBeenCalled();
  checkCase(false);
  await waitFor(() => {
    expect(added).toHaveBeenCalledTimes(1);
  });
  expect(added.mock.calls[0]?.[1]).toMatchObject({ file: { name: "chosen.txt" } });
});

test("revalidates the case once and masks private facts after the attachment list rejects the session", async () => {
  const fact = "PRIVATE-POLICY-CANARY";
  const caseReply = mockEndpoint("case.get");
  caseReply
    .mockResolvedValueOnce({
      kind: "outcome",
      status: 200,
      value: humanReadReply("case.get", {
        ...caseWithAttachments,
        history: "NONE",
        screen: {
          regions: [
            {
              role: "FACTS",
              content: {
                kind: "ENTRIES",
                entries: [
                  {
                    key: "policyNumber",
                    labelId: "field.policyNumber.label",
                    prominence: "PRIMARY",
                    value: { kind: "TEXT", value: fact },
                  },
                ],
              },
            },
          ],
        },
      }),
    })
    .mockResolvedValue({
      kind: "hostFailure",
      status: 401,
      failure: { code: "SESSION_REJECTED", phase: "NOT_STARTED" },
    });
  const list = mockEndpoint("case.attachments");
  const observed = Promise.withResolvers<Awaited<ReturnType<typeof list>>>();
  list.mockReturnValue(observed.promise);

  render(
    <CaseDetail
      target={selected}
      definition={definition.catalog}
      reloadSignal={0}
      onBack={vi.fn()}
      onAct={vi.fn()}
    />,
  );
  expect(await screen.findByText(fact)).toBeVisible();
  await act(async () => {
    observed.resolve({
      kind: "hostFailure",
      status: 401,
      failure: { code: "SESSION_REJECTED", phase: "NOT_STARTED" },
    });
    await observed.promise;
  });

  expect(caseReply).toHaveBeenCalledTimes(2);
  expect(list).toHaveBeenCalledTimes(1);
  expect(screen.queryByText(fact)).not.toBeInTheDocument();
  expect(screen.getAllByText(/You are signed out/u)[0]).toBeVisible();
});

test("a store fault masks attachment names and controls before fresh authorization", async () => {
  const { cache, changed, list } = await setup();
  const fault = {
    representation: "HUMAN",
    outcome: {
      kind: "FAILED",
      fault: {
        code: "CORE_STORE_UNAVAILABLE",
        action: "RETRY_SAFE",
        messageId: "fault.CORE_STORE_UNAVAILABLE",
      },
    },
  } satisfies ResponseFor<"case.attachments", "HUMAN">;
  list.mockResolvedValue({ kind: "outcome", status: 200, value: fault });
  act(() => {
    cache.invalidate();
  });
  expect(await screen.findByRole("alert")).toBeVisible();
  expect(screen.queryByText(filename)).not.toBeInTheDocument();
  expect(screen.queryByRole("button", { name: /^Actions for /u })).not.toBeInTheDocument();
  expect(changed).not.toHaveBeenCalled();

  act(() => {
    cache.observeAttachmentDisclosure(selected.caseId, 4);
  });
  expect(await screen.findByRole("alert")).toBeVisible();
  expect(screen.queryByText(filename)).not.toBeInTheDocument();
  expect(screen.queryByRole("button", { name: /^Actions for /u })).not.toBeInTheDocument();
  expect(changed).not.toHaveBeenCalled();
});

test("reports one list access refusal across a parent revalidation", async () => {
  const { cache, changed, list, setAvailable } = await setup();
  list.mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: { representation: "HUMAN", ...resourceUnavailable },
  });
  act(() => {
    cache.invalidate();
  });
  expect(await screen.findByRole("alert")).toBeVisible();
  expect(changed).toHaveBeenCalledTimes(1);
  expect(screen.queryByText(filename)).not.toBeInTheDocument();
  expect(screen.queryByRole("button", { name: /^Actions for /u })).not.toBeInTheDocument();

  setAvailable(false);
  setAvailable(true);
  expect(screen.getByRole("alert")).toBeVisible();
  expect(changed).toHaveBeenCalledTimes(1);
  expect(list).toHaveBeenCalledTimes(2);
});

const attachmentObservation = (sequence: number) => ({ caseId: selected.caseId, sequence });
const receiptCaseLink = {
  rel: "OPEN_CASE",
  labelId: "label.openCase",
  link: { endpoint: "case.get", input: { target: selected } },
} as const;
const inspectTimelineDetails = async (text: string) => {
  const user = userEvent.setup();
  await user.click(await screen.findByRole("button", { name: "View details" }));
  expect(await screen.findByText(text)).toBeVisible();
  await user.keyboard("{Escape}");
};

const historyWithAttachment = () => {
  const historical = "private history filename";
  const old = timelineDocument([
    {
      ...openedTimelineEntry,
      highlights: [
        {
          titleId: "section.attachments.label",
          entries: [
            {
              key: "attachmentName",
              labelId: "field.attachmentName.label",
              prominence: "PRIMARY",
              value: { kind: "NARRATIVE", value: historical },
            },
          ],
        },
      ],
    },
  ]);
  return {
    historical,
    document: { ...old, attachmentObservation: attachmentObservation(3) },
  };
};
const withdrawalAction = operationAffordance(
  "attachment.withdraw",
  { kind: "ATTACHMENT", target: selected, attachmentId },
  {},
  [],
);
const withdrawable = attachmentList([withdrawalAction]);
const withdrawalReceipt = (operationId: string): HumanDocument => ({
  ...closeReceipt,
  attachmentObservation: attachmentObservation(5),
  subject: { kind: "RECEIPT", operationId },
  links: [],
});
const mockWithdrawalReview = () =>
  vi.spyOn(service, "preview").mockImplementation((prepared) =>
    Promise.resolve({
      kind: "outcome",
      status: 200,
      value: {
        representation: "HUMAN",
        operationId: prepared.input.operationId,
        outcome: {
          kind: "REVIEWED",
          review: withReviewContext({
            ...closeReview,
            document: {
              ...closeReview.document,
              subject: {
                ...closeReview.document.subject,
                kind: "REVIEW",
                consequence: "STEWARDSHIP",
                confirmation: { kind: "ACKNOWLEDGEMENT" },
              },
              actions: [withdrawalAction],
            },
          }),
        },
      },
    }),
  );
const mountWithdrawableCase = () =>
  render(
    <CaseDetail
      target={selected}
      reloadSignal={0}
      definition={definition.catalog}
      onBack={vi.fn()}
      onAct={vi.fn()}
    />,
  );

test("confirmed withdrawal masks old attachments and history through a list fault and a delayed old timeline", async () => {
  mockEndpoint("case.get").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: humanReadReply("case.get", caseWithAttachments),
  });
  const list = mockEndpoint("case.attachments");
  list
    .mockResolvedValueOnce({
      kind: "outcome",
      status: 200,
      value: humanReadReply("case.attachments", withdrawable),
    })
    .mockResolvedValue({
      kind: "outcome",
      status: 200,
      value: {
        representation: "HUMAN",
        outcome: {
          kind: "FAILED",
          fault: {
            code: "CORE_STORE_UNAVAILABLE",
            action: "RETRY_SAFE",
            messageId: "fault.CORE_STORE_UNAVAILABLE",
          },
        },
      },
    });
  const old = historyWithAttachment();
  const timeline = mockEndpoint("case.timeline");
  const stale = Promise.withResolvers<Awaited<ReturnType<typeof timeline>>>();
  const oldPage = {
    kind: "outcome",
    status: 200,
    value: humanReadReply("case.timeline", old.document),
  } as const;
  timeline.mockResolvedValueOnce(oldPage).mockReturnValue(stale.promise);
  const lookup = mockEndpoint("operation.get");
  lookup.mockReturnValue(Promise.withResolvers<Awaited<ReturnType<typeof lookup>>>().promise);
  mockWithdrawalReview();
  const execute = vi.spyOn(service, "execute").mockImplementation((prepared) =>
    Promise.resolve({
      kind: "outcome",
      status: 200,
      value: {
        representation: "HUMAN",
        operationId: prepared.input.operationId,
        outcome: { kind: "ACCEPTED", document: withdrawalReceipt(prepared.input.operationId) },
      },
    }),
  );
  mountWithdrawableCase();
  expect(await screen.findByText(filename)).toBeVisible();
  await inspectTimelineDetails(old.historical);
  const user = userEvent.setup();
  await chooseAttachmentAction("Withdraw attachment", user);
  const confirm = await waitForReviewConfirm();
  expect(confirm).toBeEnabled();
  await user.click(confirm);

  const panel = within(screen.getByRole("region", { name: /^Attachments$/u }));
  expect(await panel.findByRole("alert")).toBeVisible();
  expect(execute).toHaveBeenCalledTimes(1);
  expect(list.mock.calls.length).toBeGreaterThan(1);
  expect(timeline.mock.calls.length).toBeGreaterThan(1);
  expect(panel.queryByText(filename)).not.toBeInTheDocument();
  expect(panel.queryByRole("button", { name: /^Actions for /u })).not.toBeInTheDocument();
  expect(screen.queryByText(old.historical)).not.toBeInTheDocument();

  await act(async () => {
    stale.resolve(oldPage);
    await stale.promise;
  });
  expect(panel.queryByText(filename)).not.toBeInTheDocument();
  expect(screen.queryByText(old.historical)).not.toBeInTheDocument();
});

const staleReceiptId = "10000000-0000-7000-8000-000000000095";
const receiptName = "private attachment receipt filename";
const staleReceipt: HumanDocument = {
  ...closeReceipt,
  subject: { kind: "RECEIPT", operationId: staleReceiptId },
  disclosure: "CURRENT",
  attachmentObservation: attachmentObservation(3),
  screen: {
    regions: [
      {
        role: "FACTS",
        content: {
          kind: "ENTRIES",
          entries: [
            {
              key: "attachmentName",
              labelId: "field.attachmentName.label",
              prominence: "PRIMARY",
              value: { kind: "NARRATIVE", value: receiptName },
            },
          ],
        },
      },
    ],
  },
};

const mockAcceptedReceipt = (document: HumanDocument, operationId: string) => ({
  kind: "outcome" as const,
  status: 200,
  value: {
    representation: "HUMAN" as const,
    operationId,
    outcome: { kind: "ACCEPTED" as const, byRequester: true, document },
  },
});

const mountCaseWithPendingRecovery = (actId: "attachment.withdraw" | "attachment.add") => {
  const { sessionEpoch, ...scope } = testWorkspaceIdentity;
  const record = { ...recoveryRecord(), ...scope, subject: "ATTACHMENT" as const, act: actId };
  const pending = Promise.withResolvers<Awaited<ReturnType<typeof service.operationGet>>>();
  const lookup = vi.spyOn(service, "operationGet").mockReturnValue(pending.promise);
  const remove = vi.fn().mockResolvedValue(undefined);
  const journal = {
    list: vi
      .fn()
      .mockImplementation(() => Promise.resolve(remove.mock.calls.length === 0 ? [record] : [])),
    put: vi.fn().mockResolvedValue("inserted"),
    remove,
  };
  const caches: EndpointCache[] = [];
  render(
    <>
      <CacheDriver
        capture={(value) => {
          caches[0] = value;
        }}
      />
      <JournalContext value={journal}>
        <RecoveryProvider identity={{ ...scope, sessionEpoch }}>
          <CaseDetail
            target={selected}
            reloadSignal={0}
            definition={definition.catalog}
            onBack={vi.fn()}
            onAct={vi.fn()}
          />
          <ObservedReceipt operationId={staleReceiptId} />
        </RecoveryProvider>
      </JournalContext>
    </>,
  );
  return { cache: caches[0]!, pending, lookup, record, remove };
};

const mockCaseWithPrivateAttachment = () => {
  const old = historyWithAttachment();
  const caseGet = mockEndpoint("case.get").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: humanReadReply("case.get", caseWithAttachments),
  });
  const list = mockEndpoint("case.attachments");
  const oldList = {
    kind: "outcome",
    status: 200,
    value: humanReadReply("case.attachments", admitted),
  } as const;
  list.mockResolvedValue(oldList);
  const timeline = mockEndpoint("case.timeline");
  const oldPage = {
    kind: "outcome",
    status: 200,
    value: humanReadReply("case.timeline", old.document),
  } as const;
  timeline.mockResolvedValue(oldPage);
  const receipt = mockEndpoint("operation.get").mockResolvedValue(
    mockAcceptedReceipt(staleReceipt, staleReceiptId),
  );
  return { caseGet, list, oldList, timeline, oldPage, historical: old.historical, receipt };
};

const mockLivePreview = () => {
  Object.defineProperty(HTMLImageElement.prototype, "decode", {
    configurable: true,
    value: () => Promise.resolve(),
  });
  const encoded = "ungWv48Bz+pBQUDeXa4iI7ADYaOWF3qctBD/YfIAFa0=";
  const hash = Uint8Array.from(atob(encoded), (byte) => byte.charCodeAt(0)).buffer;
  return mockPreview(() => Promise.resolve(hash), "blob:active-attachment").revoke;
};

test.each([
  ["attachment.withdraw", 2],
  ["attachment.add", undefined],
] as const)(
  "an erased %s receipt masks newer attachment views and rejects delayed live readbacks",
  async (actId, sequence) => {
    const { caseGet, list, oldList, timeline, oldPage, historical, receipt } =
      mockCaseWithPrivateAttachment();
    const { cache, pending, lookup, record, remove } = mountCaseWithPendingRecovery(actId);
    expect(await screen.findByText(filename)).toBeVisible();
    await waitFor(() => {
      expect(lookup).toHaveBeenCalledTimes(1);
    });
    act(() => {
      cache.confirmAttachmentChange(selected.caseId, 2);
    });
    expect(await screen.findByText(filename)).toBeVisible();
    await inspectTimelineDetails(historical);
    expect(await screen.findByText(receiptName)).toBeVisible();
    expect(cache.attachmentDisclosure(selected.caseId)).toBe(3);
    const revoke = mockLivePreview();
    await chooseAttachmentAction("Try preview");
    expect(await screen.findByRole("img", { name: filename })).toBeVisible();

    caseGet.mockReturnValue(Promise.withResolvers<Awaited<ReturnType<typeof caseGet>>>().promise);
    const staleList = Promise.withResolvers<Awaited<ReturnType<typeof list>>>();
    const staleTimeline = Promise.withResolvers<Awaited<ReturnType<typeof timeline>>>();
    const staleLookup = Promise.withResolvers<Awaited<ReturnType<typeof receipt>>>();
    list.mockReturnValue(staleList.promise);
    timeline.mockReturnValue(staleTimeline.promise);
    receipt.mockReturnValue(staleLookup.promise);

    const before = cache.invalidation();
    const erased = {
      ...closeReceipt,
      disclosure: "ERASED",
      subject: { kind: "RECEIPT", operationId: record.operationId },
      links: [receiptCaseLink],
      ...(sequence === undefined ? {} : { attachmentObservation: attachmentObservation(sequence) }),
    } as const satisfies HumanDocument;
    await act(async () => {
      pending.resolve(mockAcceptedReceipt(erased, record.operationId));
      await pending.promise;
    });
    await waitFor(() => {
      expect(remove).toHaveBeenCalledWith(record);
    });
    expect(screen.queryByRole("img", { name: filename })).not.toBeInTheDocument();
    expect(revoke).toHaveBeenCalledWith("blob:active-attachment");
    expect(cache.invalidation()).toBe(before + 1);
    expect(screen.queryByText(filename)).not.toBeInTheDocument();
    expect(screen.queryByText(historical)).not.toBeInTheDocument();
    expect(screen.queryByText(receiptName)).not.toBeInTheDocument();

    await act(async () => {
      staleList.resolve(oldList);
      staleTimeline.resolve(oldPage);
      staleLookup.resolve(mockAcceptedReceipt(staleReceipt, staleReceiptId));
      await Promise.all([staleList.promise, staleTimeline.promise, staleLookup.promise]);
      cache.observeAttachmentReceipt(erased);
    });
    expect(cache.invalidation()).toBe(before + 1);
    expect(screen.queryByText(filename)).not.toBeInTheDocument();
    expect(screen.queryByText(historical)).not.toBeInTheDocument();
    expect(screen.queryByText(receiptName)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /^Actions for /u })).not.toBeInTheDocument();
  },
);

const mountTimelineWorkspace = () => {
  const caches: EndpointCache[] = [];
  const view = (reloadSignal: number) => (
    <>
      <CacheDriver
        capture={(value) => {
          caches[0] = value;
        }}
      />
      <CaseDetail
        target={selected}
        reloadSignal={reloadSignal}
        definition={definition.catalog}
        onBack={vi.fn()}
        onAct={vi.fn()}
      />
      <ObservedReceipt operationId={staleReceiptId} />
    </>
  );
  const { rerender } = render(view(0));
  return {
    cache: caches[0]!,
    reload: () => {
      rerender(view(1));
    },
  };
};

const erasedHistory = () => {
  const structural = "Structural erasure event";
  const page = timelineDocument(
    [
      {
        ...openedTimelineEntry,
        highlights: [
          {
            titleId: "label.technicalDetails",
            entries: [
              {
                key: "recordedChange",
                labelId: "label.recordedChange",
                prominence: "PRIMARY",
                value: { kind: "TEXT", value: structural },
              },
            ],
          },
        ],
      },
    ],
    null,
    "ERASED",
  );
  return {
    structural,
    reply: humanReadReply("case.timeline", {
      ...page,
      attachmentObservation: attachmentObservation(9),
    }),
  };
};

test("an authoritative first erased timeline page removes attachment disclosure and stays visible during readback", async () => {
  const { caseGet, list, oldList, timeline, receipt } = mockCaseWithPrivateAttachment();
  const first = Promise.withResolvers<Awaited<ReturnType<typeof timeline>>>();
  const readback = Promise.withResolvers<Awaited<ReturnType<typeof timeline>>>();
  timeline.mockReturnValueOnce(first.promise).mockReturnValue(readback.promise);
  const { cache } = mountTimelineWorkspace();
  expect(await screen.findByText(filename)).toBeVisible();
  expect(await screen.findByText(receiptName)).toBeVisible();
  const revoke = mockLivePreview();
  await chooseAttachmentAction("Try preview");
  expect(await screen.findByRole("img", { name: filename })).toBeVisible();
  expect(timeline).toHaveBeenCalledTimes(1);

  caseGet.mockReturnValue(Promise.withResolvers<Awaited<ReturnType<typeof caseGet>>>().promise);
  const staleList = Promise.withResolvers<Awaited<ReturnType<typeof list>>>();
  const staleLookup = Promise.withResolvers<Awaited<ReturnType<typeof receipt>>>();
  list.mockReturnValue(staleList.promise);
  receipt.mockReturnValue(staleLookup.promise);

  const { structural, reply } = erasedHistory();
  const erased = { kind: "outcome", status: 200, value: reply } as const;
  const before = cache.invalidation();
  const caseReads = caseGet.mock.calls.length;
  await act(async () => {
    first.resolve(erased);
    await first.promise;
  });
  expect(screen.queryByText(filename)).not.toBeInTheDocument();
  expect(cache.invalidation()).toBe(before + 1);
  expect(caseGet).toHaveBeenCalledTimes(caseReads + 1);
  expect(timeline).toHaveBeenCalledTimes(2);
  await inspectTimelineDetails(structural);
  expect(screen.queryByText(receiptName)).not.toBeInTheDocument();
  expect(screen.queryByRole("img", { name: filename })).not.toBeInTheDocument();
  expect(revoke).toHaveBeenCalledWith("blob:active-attachment");

  await act(async () => {
    staleList.resolve(oldList);
    staleLookup.resolve(mockAcceptedReceipt(staleReceipt, staleReceiptId));
    readback.resolve(erased);
    await Promise.all([staleList.promise, staleLookup.promise, readback.promise]);
  });

  expect(cache.invalidation()).toBe(before + 1);
  expect(timeline).toHaveBeenCalledTimes(2);
  await inspectTimelineDetails(structural);
  expect(screen.queryByText(filename)).not.toBeInTheDocument();
  expect(screen.queryByText(receiptName)).not.toBeInTheDocument();
  expect(screen.queryByRole("button", { name: /^Actions for /u })).not.toBeInTheDocument();
});

test("an admitted erased case read masks private data before a delayed live timeline responds", async () => {
  const { caseGet, timeline, oldPage, historical } = mockCaseWithPrivateAttachment();
  const stale = Promise.withResolvers<Awaited<ReturnType<typeof timeline>>>();
  timeline.mockReturnValue(stale.promise);
  const { cache, reload } = mountTimelineWorkspace();
  expect(await screen.findByText(filename)).toBeVisible();
  const before = cache.invalidation();
  expect(timeline).toHaveBeenCalledTimes(1);

  caseGet.mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: humanReadReply("case.get", {
      ...caseWithAttachments,
      disclosure: "ERASED",
      history: "FULL",
      actions: [],
      links: [],
      screen: { regions: [] },
    }),
  });
  reload();
  await waitFor(() => {
    expect(cache.attachmentsErased(selected.caseId)).toBe(true);
  });
  expect(cache.invalidation()).toBe(before + 1);
  expect(screen.queryByText(filename)).not.toBeInTheDocument();

  await act(async () => {
    stale.resolve(oldPage);
    await stale.promise;
  });
  expect(screen.queryByText(historical)).not.toBeInTheDocument();
  expect(screen.queryByText(receiptName)).not.toBeInTheDocument();
  expect(cache.invalidation()).toBe(before + 1);
});

test.each([
  { name: "name", delivery: { name: "another.png" } },
  { name: "length", delivery: { length: 4 } },
  { name: "digest", delivery: { sha256: "0".repeat(64) } },
])("withholds attachment actions with inconsistent $name metadata", async ({ delivery }) => {
  const { cache, list } = await setup();
  const region = admitted.screen.regions[0]!;
  if (region.role !== "ATTACHMENTS") {
    throw new Error("Expected the attachment table.");
  }
  const row = region.content.rows[0]!;
  const [downloadControl, preview] = row.transfers!;
  const inconsistent = {
    ...admitted,
    screen: {
      regions: [
        {
          ...region,
          content: {
            ...region.content,
            rows: [
              {
                ...row,
                transfers: [
                  downloadControl!,
                  { ...preview!, delivery: { ...preview!.delivery, ...delivery } },
                ],
              },
            ],
          },
        },
      ],
    },
  } satisfies HumanDocument;

  list.mockResolvedValueOnce({
    kind: "outcome",
    status: 200,
    value: humanReadReply("case.attachments", inconsistent),
  });
  const send = vi.fn();
  vi.stubGlobal("fetch", send);
  act(() => {
    cache.changeDisplay(true);
  });
  const panel = within(screen.getByRole("region", { name: /^Attachments$/u }));
  expect(await panel.findByRole("alert")).toBeVisible();
  expect(panel.queryByRole("button", { name: /^Actions for /u })).not.toBeInTheDocument();
  expect(send).not.toHaveBeenCalled();
});

const otherAttachment = "b0000000-0000-4000-8000-000000000009";
const otherCase = { kind: "ID", caseId: "b0000000-0000-4000-8000-000000000010" } as const;

const showAttachmentEditor = (content: HumanDocument) => {
  mockEndpoint("case.get").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: humanReadReply("case.get", caseWithAttachments),
  });
  mockEndpoint("case.attachments").mockResolvedValue({
    kind: "outcome",
    status: 200,
    value: humanReadReply("case.attachments", content),
  });
  return render(
    <CaseDetail
      target={selected}
      reloadSignal={0}
      definition={definition.catalog}
      onBack={vi.fn()}
      onAct={vi.fn()}
    />,
  );
};

const observeAttachmentReview = () =>
  vi.spyOn(service, "preview").mockResolvedValue({
    kind: "deliveryFailure",
    notice: { kind: "local", reason: "cancelled" },
  });

test.each([
  {
    name: "Add targeting another case",
    document: {
      ...admitted,
      actions: [operationAffordance("attachment.add", { kind: "ATTACHMENT", target: otherCase })],
    },
  },
  {
    name: "Add bound to an existing attachment",
    document: {
      ...admitted,
      actions: [
        operationAffordance("attachment.add", {
          kind: "ATTACHMENT",
          target: selected,
          attachmentId,
        }),
      ],
    },
  },
  {
    name: "Withdraw targeting another attachment",
    document: attachmentList([
      operationAffordance("attachment.withdraw", {
        kind: "ATTACHMENT",
        target: selected,
        attachmentId: otherAttachment,
      }),
    ]),
  },
  {
    name: "Withdraw targeting another case",
    document: attachmentList([
      operationAffordance("attachment.withdraw", {
        kind: "ATTACHMENT",
        target: otherCase,
        attachmentId,
      }),
    ]),
  },
  {
    name: "Withdraw advertised with the Add label",
    document: attachmentList([{ ...withdrawalAction, labelId: "task.attachment.add.label" }]),
  },
  {
    name: "Add advertised with the Withdraw label",
    document: {
      ...admitted,
      actions: [
        {
          ...operationAffordance("attachment.add", { kind: "ATTACHMENT", target: selected }),
          labelId: "task.attachment.withdraw.label",
        },
      ],
    },
  },
])("rejects $name before the CaseDetail editor can review", async ({ document }) => {
  const review = observeAttachmentReview();
  showAttachmentEditor(document);
  const panel = within(await screen.findByRole("region", { name: /^Attachments$/u }));
  expect(await panel.findByRole("alert")).toBeVisible();
  expect(panel.queryByRole("button", { name: "Choose a file" })).not.toBeInTheDocument();
  expect(panel.queryByRole("button", { name: /^Actions for /u })).not.toBeInTheDocument();
  expect(review).not.toHaveBeenCalled();
});

test.each(["ID column", "technical details"] as const)(
  "rejects a contradictory attachment ID in %s before download handoff",
  async (placement) => {
    const region = admitted.screen.regions[0]!;
    if (region.role !== "ATTACHMENTS") {
      throw new Error("Expected the attachment table.");
    }
    const row = region.content.rows[0]!;
    const identity = { key: "attachmentId", labelId: "field.attachmentId.label" };
    const value = { kind: "IDENTIFIER", value: otherAttachment } as const;
    const column = { ...identity, prominence: "SECONDARY", joins: null, isMoney: false } as const;
    const detail = {
      summary: null,
      highlights: [],
      sections: [
        {
          titleId: "label.technicalDetails",
          entries: [{ ...identity, prominence: "DETAIL", value }],
        },
      ],
    } as const;
    const table = {
      ...region.content,
      columns:
        placement === "ID column" ? [...region.content.columns, column] : region.content.columns,
      rows: [
        placement === "ID column" ? { ...row, values: [...row.values, value] } : { ...row, detail },
      ],
    };
    const send = vi.fn<typeof fetch>();
    vi.stubGlobal("fetch", send);
    const save = vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(() => undefined);
    showAttachmentEditor({ ...admitted, screen: { regions: [{ ...region, content: table }] } });
    const panel = within(await screen.findByRole("region", { name: /^Attachments$/u }));
    expect(await panel.findByRole("alert")).toBeVisible();
    expect(panel.queryByText(otherAttachment)).not.toBeInTheDocument();
    expect(panel.queryByRole("button", { name: /^Actions for /u })).not.toBeInTheDocument();
    expect(send.mock.calls.map(([request]) => request)).not.toContain("/api/attachment.download");
    expect(save).not.toHaveBeenCalled();
  },
);

test("the CaseDetail editor reviews Add for the selected case with a new attachment binding", async () => {
  const review = observeAttachmentReview();
  const { webcrypto } = await import("node:crypto");
  vi.stubGlobal("crypto", webcrypto);
  const binding = { kind: "ATTACHMENT", target: selected } as const;
  showAttachmentEditor({ ...admitted, actions: [operationAffordance("attachment.add", binding)] });

  await screen.findByRole("button", { name: "Choose a file" });
  const input = document.querySelector('input[type="file"]');
  expect(input).not.toBeNull();
  const file = new File(["abc"], "sample.txt");
  Object.defineProperty(file, "arrayBuffer", {
    value: () => Promise.resolve(Uint8Array.of(97, 98, 99).buffer),
  });
  fireEvent.change(input!, { target: { files: { length: 1, 0: file, item: () => file } } });
  await waitFor(() => {
    expect(review).toHaveBeenCalledOnce();
  });
  expect(review.mock.calls[0]![0].input.binding).toEqual(binding);
});

test("the CaseDetail editor reviews Withdraw for the containing attachment row", async () => {
  const review = observeAttachmentReview();
  showAttachmentEditor(withdrawable);
  await chooseAttachmentAction("Withdraw attachment");
  await waitFor(() => {
    expect(review).toHaveBeenCalledOnce();
  });
  expect(review.mock.calls[0]![0].input.binding).toEqual({
    kind: "ATTACHMENT",
    target: selected,
    attachmentId,
  });
});

test("offers Download alone on an authorized read-only row", async () => {
  const region = admitted.screen.regions[0]!;
  if (region.role !== "ATTACHMENTS") {
    throw new Error("Expected the attachment table.");
  }
  const row = region.content.rows[0]!;
  const table = {
    ...region.content,
    rows: [{ ...row, transfers: row.transfers?.filter(({ kind }) => kind === "DOWNLOAD") ?? [] }],
  };
  showAttachmentEditor({ ...admitted, screen: { regions: [{ ...region, content: table }] } });
  const panel = within(await screen.findByRole("region", { name: /^Attachments$/u }));
  await userEvent.click(await panel.findByRole("button", { name: /^Actions for /u }));
  expect(screen.getByRole("menuitem", { name: "Download" })).toBeEnabled();
  expect(screen.queryByRole("menuitem", { name: "Try preview" })).not.toBeInTheDocument();
  expect(panel.queryByRole("button", { name: /^Choose a file$/u })).not.toBeInTheDocument();
  expect(screen.queryByRole("menuitem", { name: "Withdraw attachment" })).not.toBeInTheDocument();
  expect(panel.queryByRole("alert")).not.toBeInTheDocument();
});

test.each(["one ID missing", "detail-only ID column"] as const)(
  "rejects colliding filenames with %s",
  async (variant) => {
    const region = admitted.screen.regions[0]!;
    if (region.role !== "ATTACHMENTS") {
      throw new Error("Expected the attachment table.");
    }
    const first = region.content.rows[0]!;
    const second = {
      ...first,
      key: otherAttachment,
      transfers: first.transfers!.map(({ kind, labelId, request, delivery }) => ({
        kind,
        labelId,
        request: { target: request.target, attachmentId: otherAttachment },
        delivery: {
          name: delivery.name,
          length: delivery.length,
          sha256: "cb8379ac2098aa165029e3938a51da0bcecfc008fd6795f401178647f96c5b34",
        },
      })),
    };
    const table = {
      ...region.content,
      columns: [
        ...region.content.columns,
        {
          key: "attachmentId",
          labelId: "field.attachmentId.label",
          prominence: variant === "one ID missing" ? "SECONDARY" : "DETAIL",
          joins: null,
          isMoney: false,
        },
      ],
      rows: [
        { ...first, values: [...first.values, { kind: "IDENTIFIER", value: first.key }] },
        {
          ...second,
          values: [
            ...second.values,
            variant === "one ID missing"
              ? { kind: "ABSENT", reasonId: "label.notRecorded" }
              : { kind: "IDENTIFIER", value: second.key },
          ],
        },
      ],
    } satisfies typeof region.content;
    showAttachmentEditor({ ...admitted, screen: { regions: [{ ...region, content: table }] } });
    const panel = within(await screen.findByRole("region", { name: /^Attachments$/u }));
    expect(await panel.findByRole("alert")).toBeVisible();
    expect(panel.queryByRole("button", { name: /^Actions for /u })).not.toBeInTheDocument();
  },
);

test.each([
  { name: "secondary", placement: { prominence: "SECONDARY" } },
  { name: "joined", placement: { joins: "attachmentLength" } },
] as const)("rejects a $name filename column before offering transfers", async ({ placement }) => {
  const region = admitted.screen.regions[0]!;
  if (region.role !== "ATTACHMENTS") {
    throw new Error("Expected the attachment table.");
  }
  const { columns } = region.content;
  const changePlacement = (column: (typeof columns)[number]) =>
    column.key === "attachmentName" ? { ...column, ...placement } : column;
  const table = { ...region.content, columns: columns.map(changePlacement) };
  showAttachmentEditor({ ...admitted, screen: { regions: [{ ...region, content: table }] } });
  const panel = within(await screen.findByRole("region", { name: /^Attachments$/u }));
  expect(await panel.findByRole("alert")).toBeVisible();
  expect(panel.queryByRole("button", { name: /^Actions for /u })).not.toBeInTheDocument();
});
