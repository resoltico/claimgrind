import { attachmentTransport } from "@contracts/client";
import { expect, test, vi, afterEach } from "vitest";
import {
  attachmentCaptureBusy,
  captureAttachment,
  requestAttachment,
} from "../../../src/api/attachments";
import type { OwnerScope } from "../../../src/protocol/ownerScope";

const installation = "3a793959-acb6-4eba-905f-2426a4904637";
const owner: OwnerScope = {
  serviceOrigin: window.location.origin,
  installationId: installation,
  actorId: "80000000-0000-4000-8000-000000000001",
  sessionEpoch: 2,
};
const selector = {
  target: { kind: "ID", caseId: "90000000-0000-4000-8000-000000000001" },
  attachmentId: "a0000000-0000-4000-8000-000000000001",
} as const;
const independentlyHashed = Uint8Array.from([
  186, 120, 22, 191, 143, 1, 207, 234, 65, 65, 64, 222, 93, 174, 34, 35, 176, 3, 97, 163, 150, 23,
  122, 156, 180, 16, 255, 97, 242, 0, 21, 173,
]);
const response = (headers: Readonly<Record<string, string>> = {}, body = "abc") =>
  new Response(body, {
    headers: {
      "content-type": "application/octet-stream",
      "content-length": "3",
      "content-encoding": "identity",
      "content-disposition": "attachment; filename*=UTF-8''evidence.j%C5%9Bs",
      "ClaimGrind-Installation": installation,
      [attachmentTransport.requesterHeader]: owner.actorId,
      "ClaimGrind-Case": selector.target.caseId,
      "ClaimGrind-Attachment": selector.attachmentId,
      "cache-control": "no-store, no-transform",
      "Content-Digest": "sha-256=:ungWv48Bz+pBQUDeXa4iI7ADYaOWF3qctBD/YfIAFa0=:",
      ...headers,
    },
  });
const request = (signal = new AbortController().signal) =>
  requestAttachment(
    "DOWNLOAD",
    selector,
    {
      name: "evidence.jśs",
      length: 3,
      sha256: "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
    },
    "cookie-token",
    owner,
    signal,
  );
afterEach(() => {
  vi.unstubAllGlobals();
});

test("requires exact verified binary success before releasing download bytes", async () => {
  const digest = vi.fn(() => Promise.resolve(independentlyHashed.buffer));
  vi.stubGlobal("crypto", { subtle: { digest } });
  const send = vi.fn(() => Promise.resolve(response()));
  vi.stubGlobal("fetch", send);
  await expect(request()).resolves.toMatchObject({
    kind: "outcome",
    value: {
      kind: "RECEIVED",
      file: { bytes: Uint8Array.of(97, 98, 99), mediaType: "application/octet-stream" },
    },
  });
  expect(send).toHaveBeenCalledWith(
    "/api/attachment.download",
    expect.objectContaining({
      redirect: "error",
      method: "POST",
      body: JSON.stringify(selector),
    }),
  );
  expect(digest).toHaveBeenCalledTimes(1);
});
test.each([
  ["wrong case", { "ClaimGrind-Case": selector.attachmentId }, "abc"],
  ["wrong attachment", { "ClaimGrind-Attachment": selector.target.caseId }, "abc"],
  ["wrong installation", { "ClaimGrind-Installation": "wrong" }, "abc"],
  ["another person's reply", { [attachmentTransport.requesterHeader]: "wrong" }, "abc"],
  ["a reply for nobody", { [attachmentTransport.requesterHeader]: "" }, "abc"],
  ["malformed digest", { "Content-Digest": "sha-256=:not-an-hash:" }, "abc"],
  [
    "wrong digest",
    { "Content-Digest": "sha-256=:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=:" },
    "abc",
  ],
  ["truncation", {}, "ab"],
  ["long result", {}, "abcd"],
  ["unexpected encoding", { "Content-Encoding": "gzip" }, "abc"],
  [
    "different filename",
    { "Content-Disposition": "attachment; filename*=UTF-8''other.txt" },
    "abc",
  ],
  [
    "extra filename parameter",
    {
      "Content-Disposition":
        "attachment; filename=\"evidence.js\"; filename*=UTF-8''evidence.j%C5%9Bs",
    },
    "abc",
  ],
] as const)("rejects %s without delivering a document", async (_label, headers, body) => {
  vi.stubGlobal("crypto", {
    subtle: { digest: () => Promise.resolve(independentlyHashed.buffer) },
  });
  vi.stubGlobal("fetch", () => Promise.resolve(response(headers, body)));
  await expect(request()).resolves.toMatchObject({ kind: "deliveryFailure" });
});
test("drops data after hashing if its transfer ended", async () => {
  const hash = Promise.withResolvers<ArrayBuffer>();
  const digest = vi.fn(() => hash.promise);
  vi.stubGlobal("crypto", { subtle: { digest } });
  vi.stubGlobal("fetch", () => Promise.resolve(response()));
  const transfer = new AbortController();
  const read = request(transfer.signal);
  await vi.waitFor(() => {
    expect(digest).toHaveBeenCalledTimes(1);
  });
  transfer.abort();
  hash.resolve(independentlyHashed.buffer);
  await expect(read).resolves.toMatchObject({
    kind: "deliveryFailure",
    notice: { reason: "cancelled" },
  });
});

test("cancels a response body with a malformed extended filename", async () => {
  const malformed = response({
    "content-disposition": "attachment; filename*=UTF-8''bad%ZZ",
  });
  const cancel = vi.spyOn(malformed.body!, "cancel");
  vi.stubGlobal("fetch", () => Promise.resolve(malformed));
  await expect(request()).resolves.toMatchObject({ kind: "deliveryFailure" });
  expect(cancel).toHaveBeenCalledTimes(1);
});

test("rejects same-name same-size bytes with a response digest authenticating the substitute", async () => {
  const substituteDigest = "Ngi8oeROpsTSaOttsCJgJpiSwLQrhrvx53pvoWw8koI=";
  const rawHash = Uint8Array.from(atob(substituteDigest), (byte) => byte.charCodeAt(0));
  const digest = vi.fn(() => Promise.resolve(rawHash.buffer));
  vi.stubGlobal("crypto", { subtle: { digest } });
  vi.stubGlobal("fetch", () =>
    Promise.resolve(response({ "Content-Digest": `sha-256=:${substituteDigest}:` }, "xyz")),
  );
  await expect(request()).resolves.toMatchObject({ kind: "deliveryFailure" });
  expect(digest).toHaveBeenCalledWith("SHA-256", Uint8Array.of(120, 121, 122));
});

test("an admitted upload reply wins over a cancellation in the same turn", async () => {
  const { withinResponseDeadline } = await import("../../../src/api/responseDeadline");
  const cancellation = new AbortController();
  const reply = { kind: "outcome", status: 200, value: "accepted" } as const;
  const result = await withinResponseDeadline(async (signal, admit) => {
    admit(reply);
    cancellation.abort();
    expect(signal.aborted).toBe(false);
    await Promise.resolve();
    return reply;
  }, cancellation.signal);
  expect(result).toBe(reply);
});

test("cancelled capture holds the lease until the read ends and skips hashing its bytes", async () => {
  const read = Promise.withResolvers<ArrayBuffer>();
  const file = new File(["abc"], "held.txt");
  const arrayBuffer = vi.fn(() => read.promise);
  Object.defineProperty(file, "arrayBuffer", { value: arrayBuffer });
  const digest = vi.fn(() => Promise.resolve(independentlyHashed.buffer));
  vi.stubGlobal("crypto", { subtle: { digest } });

  const controller = new AbortController();
  const pending = captureAttachment(() => file, controller.signal);
  await vi.waitFor(() => {
    expect(arrayBuffer).toHaveBeenCalledTimes(1);
  });
  controller.abort();
  const select = vi.fn(() => file);
  expect(attachmentCaptureBusy()).toBe(true);
  expect(await captureAttachment(select, new AbortController().signal)).toEqual({
    kind: "inactive",
  });
  expect(select).not.toHaveBeenCalled();
  read.resolve(Uint8Array.of(97, 98, 99).buffer);
  expect(await pending).toEqual({ kind: "inactive" });
  expect(digest).not.toHaveBeenCalled();
  expect(attachmentCaptureBusy()).toBe(false);
  expect(await captureAttachment(select, new AbortController().signal)).toMatchObject({
    kind: "captured",
    value: { digest: "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad" },
  });
});

test.each([
  ['Application/JSON; charset="UTF-8"', false, "outcome"],
  ["application/json", true, "deliveryFailure"],
  ["application/json; charset=utf-8; charset=utf-8", false, "deliveryFailure"],
] as const)(
  "checks JSON bytes and media on an attachment refusal (%s, duplicate=%s)",
  async (media, duplicate, expected) => {
    const rejection = {
      diagnostic: { code: "RESOURCE_UNAVAILABLE", action: "ASK_FOR_ACCESS" },
      advice: {
        message: { messageId: "diagnostic.RESOURCE_UNAVAILABLE", arguments: [] },
        action: "ASK_FOR_ACCESS",
      },
    };
    const body = JSON.stringify({ outcome: { kind: "REJECTED", rejection } });
    const wire = duplicate ? `{"outcome":null,${body.slice(1)}` : body;
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue(
        new Response(wire, {
          headers: { "Content-Type": media, "ClaimGrind-Installation": installation },
        }),
      ),
    );
    expect((await request()).kind).toBe(expected);
  },
);
