import { createHash, randomUUID } from "node:crypto";
import { readFile } from "node:fs/promises";
import { request } from "node:https";
import type { IncomingMessage } from "node:http";
import { consumerContractIdentity, strictByteProfile, type ResponseFor } from "@contracts/client";
import { operationId } from "../src/operation/operationId";
import { expect, test, type Page } from "./fixtures";
import { installationId, openAuthenticated, sessionToken } from "./session-helpers";
import { workRequest } from "./work-workflow";
import { casePath } from "../src/routing/routes";
import { downloadAttachment } from "./attachment-workflow";

const boundary = "claimgrind-synthetic-attachment-transport";
const multipart = `multipart/form-data; boundary=${boundary}`;
const maximum = 26_214_400;
const previousContract = "3d835c023f4d0fd69e0ebee77be22292f340baae6dfc29542f90095a0c3d3932";
const digest = (bytes: Buffer) => createHash("sha256").update(bytes).digest("hex");

const wire = async (page: Page) => {
  const publicOrigin = new URL(page.url()).origin;
  const backend = new URL(process.env["CLAIMGRIND_WEB_E2E_BACKEND_URL"]!);
  const caFile = process.env["CLAIMGRIND_WEB_E2E_BACKEND_CA_FILE"];
  // This test bypasses the synthetic relay to control the actual Kestrel socket.
  if (backend.protocol !== "https:" || backend.hostname !== "localhost" || caFile === undefined) {
    throw new Error("Expected the published loopback HTTPS fixture and its trust root.");
  }
  const ca = await readFile(caFile);
  const token = await sessionToken(page);
  const installation = await installationId(page, token);
  const cookies = await page.context().cookies(publicOrigin);
  const common = {
    Host: new URL(publicOrigin).host,
    Origin: publicOrigin,
    Cookie: cookies.map(({ name, value }) => `${name}=${value}`).join("; "),
    "ClaimGrind-Contract": consumerContractIdentity,
    "ClaimGrind-Installation": installation,
    "X-ClaimGrind-Antiforgery": token,
  };
  const start = (
    path: string,
    headers: Readonly<Record<string, string | number>> = {},
    timeout = 20_000,
  ) => {
    const reply = Promise.withResolvers<IncomingMessage>();
    const pending = request(
      new URL(path, backend),
      {
        method: "POST",
        headers: {
          ...common,
          ...(path === "/api/attachment.upload" ? { "ClaimGrind-Representation": "DATA" } : {}),
          ...headers,
        },
        ca,
        agent: false,
      },
      reply.resolve,
    );
    pending.on("error", reply.reject);
    pending.setTimeout(timeout, () => {
      pending.destroy(new Error("Synthetic Kestrel request timed out."));
    });
    return { pending, reply: reply.promise };
  };
  const holdUpload = (length: number, timeout?: number) => {
    const transfer = start(
      "/api/attachment.upload",
      { "Content-Type": multipart, "Content-Length": length, Expect: "100-continue" },
      timeout,
    );
    const bodyRequested = Promise.withResolvers<void>();
    transfer.pending.once("continue", bodyRequested.resolve);
    // Kestrel asks for the body when multipart reading starts, after transfer admission.
    const admitted = Promise.race([
      bodyRequested.promise,
      transfer.reply.then((response) => {
        response.resume();
        throw new Error(
          `Held upload returned HTTP ${response.statusCode} before requesting its body.`,
        );
      }),
    ]);
    transfer.pending.flushHeaders();
    return { ...transfer, admitted };
  };
  const complete = async (
    path: string,
    type: string,
    body: Buffer,
    { contract, ask = false }: { readonly contract?: string; readonly ask?: boolean } = {},
  ) => {
    const { pending, reply } = start(path, {
      "Content-Type": type,
      "Content-Length": body.byteLength,
      ...(contract === undefined ? {} : { "ClaimGrind-Contract": contract }),
      ...(ask ? { Expect: "100-continue" } : {}),
    });
    try {
      if (ask) {
        pending.once("continue", () => pending.end(body));
        pending.flushHeaders();
      } else {
        pending.end(body);
      }
      const response = await reply;
      const chunks: Buffer[] = [];
      for await (const chunk of response as AsyncIterable<Buffer>) {
        chunks.push(chunk);
      }
      return {
        status: response.statusCode,
        headers: response.headers,
        bytes: Buffer.concat(chunks),
      };
    } finally {
      pending.destroy();
    }
  };
  return { start, holdUpload, complete, access: { installationId: installation, token } };
};

const frame = (
  caseId: string,
  id: string,
  name: string,
  length: string,
  hash: string,
  bytes: Buffer,
) => {
  const manifest = JSON.stringify({
    operationId: id,
    task: "attachment.add",
    binding: { kind: "ATTACHMENT", target: { kind: "ID", caseId } },
    inputs: {
      "input:attachmentName": name,
      "input:attachmentLength": length,
      "input:attachmentDigest": hash,
    },
  });
  return Buffer.concat([
    Buffer.from(
      `--${boundary}\r\nContent-Disposition: form-data; name="manifest"; filename="manifest.json"\r\n` +
        `Content-Type: application/json\r\n\r\n${manifest}\r\n` +
        `--${boundary}\r\nContent-Disposition: form-data; name="file"; filename="payload.bin"\r\n` +
        "Content-Type: application/octet-stream\r\n\r\n",
    ),
    bytes,
    Buffer.from(`\r\n--${boundary}--\r\n`),
  ]);
};

test("published HTTPS qualifies attachment admission, contract refusal and transfer overlap", async ({
  page,
}) => {
  await openAuthenticated(page);
  const { start, holdUpload, complete, access } = await wire(page);
  const caseId = operationId();
  const opened = await workRequest(
    page,
    "operation.execute",
    {
      operationId: caseId,
      task: "case.open",
      binding: { kind: "CASE", expectedRevision: 0 },
      inputs: { "field:incidentDescription": `Synthetic transfer case ${randomUUID()}` },
    },
    access,
  );
  expect(opened.outcome.kind).toBe("ACCEPTED");
  const target = { kind: "ID", caseId } as const;
  const uploadPath = "/api/attachment.upload";
  const downloadPath = "/api/attachment.download";
  const bytes = Buffer.alloc(maximum, 132);
  bytes.write("start");
  bytes.write("end", maximum - 3);
  const hash = digest(bytes);
  const short = Buffer.from("abc");
  const empty = Buffer.alloc(0);
  const upload = (body: Buffer, options?: Parameters<typeof complete>[3]) =>
    complete(uploadPath, multipart, body, options);
  const selection = (attachmentId: string) => Buffer.from(JSON.stringify({ target, attachmentId }));

  const emptyId = operationId();
  const emptyUpload = await upload(
    frame(caseId, emptyId, "Re\u0301sume\u0301 !.txt", "0", digest(empty), empty),
  );
  expect(emptyUpload.status).toBe(200);
  expect(JSON.parse(emptyUpload.bytes.toString())).toMatchObject({ outcome: { kind: "ACCEPTED" } });

  const exactId = operationId();
  const completeFrame = frame(caseId, exactId, "maximum.bin", String(maximum), hash, bytes);
  const exact = await upload(completeFrame);
  expect(exact.status).toBe(200);
  expect(JSON.parse(exact.bytes.toString())).toMatchObject({ outcome: { kind: "ACCEPTED" } });

  const listing = await workRequest(page, "case.attachments", { target }, access);
  expect(listing).toMatchObject({
    outcome: {
      kind: "SUCCEEDED",
      data: {
        items: expect.arrayContaining([
          {
            attachmentId: emptyId,
            delivery: { name: "Résumé.txt", length: 0, sha256: digest(empty) },
            recordedAt: expect.any(String),
            recordedBy: expect.any(Object),
            canWithdraw: true,
            previewCandidate: false,
          },
          {
            attachmentId: exactId,
            delivery: { name: "maximum.bin", length: maximum, sha256: hash },
            recordedAt: expect.any(String),
            recordedBy: expect.any(Object),
            canWithdraw: true,
            previewCandidate: false,
          },
        ]),
      },
    },
  });
  const downloaded = await complete(downloadPath, "application/json", selection(exactId));
  expect(downloaded.status).toBe(200);
  expect(downloaded.headers["claimgrind-case"]).toBe(caseId);
  expect(downloaded.headers["claimgrind-attachment"]).toBe(exactId);
  expect(digest(downloaded.bytes)).toBe(hash);
  expect(downloaded.bytes.equals(bytes)).toBe(true);

  const excessive = Buffer.concat([bytes, Buffer.of(42)]);
  for (const [length, content, status] of [
    ["26214401", excessive, 413],
    ["26214400", excessive, 413],
    ["3", excessive, 413],
    ["3", bytes, 400],
    ["3", Buffer.from("abcd"), 400],
    ["12345678901234567890123456789", empty, 413],
    ["+3", short, 400],
    ["3.0", short, 400],
    ["3", short.subarray(0, 2), 400],
  ] as const) {
    const operation = operationId();
    const result = await upload(
      frame(caseId, operation, "inadmissible.bin", length, hash, content),
    );
    expect(result.status, `declared attachment length ${length}`).toBe(status);
    const lookup = await workRequest(page, "operation.get", { operationId: operation }, access);
    expect(lookup.outcome.kind).not.toBe("ACCEPTED");
  }
  const invalid = frame(caseId, operationId(), "truncated.bin", "3", digest(short), short);
  expect((await upload(invalid.subarray(0, invalid.length - 7))).status).toBe(400);
  // The declared length alone refuses this one, so an HTTP/1.1 client must ask before it sends.
  expect((await upload(Buffer.alloc(26_284_573), { ask: true })).status).toBe(413);
  const mismatchId = operationId();
  const mismatch = await upload(frame(caseId, mismatchId, "mismatch.bin", "3", hash, short));
  expect(mismatch.status).toBe(200);
  expect(mismatch.bytes.toString()).toContain("ATTACHMENT_PAYLOAD_MISMATCH");
  expect(
    (await workRequest(page, "operation.get", { operationId: mismatchId }, access)).outcome.kind,
  ).not.toBe("ACCEPTED");

  const incompatible = await upload(invalid, { contract: previousContract });
  expect(incompatible.status).toBe(409);
  expect(JSON.parse(incompatible.bytes.toString())).toMatchObject({
    hostFailure: { code: "CONTRACT_MISMATCH", phase: "NOT_STARTED" },
  });
  expect(incompatible.headers["claimgrind-host-contract"]).toBe(consumerContractIdentity);

  const contender = frame(caseId, operationId(), "competing.bin", "3", hash, short).subarray(0, 20);
  const competing = async () => (await upload(contender)).status;
  const ordinary = async (marker: string) => {
    for (let i = 0; i < 5; i++) {
      expect((await workRequest(page, "case.get", { target }, access)).outcome.kind).toBe(
        "SUCCEEDED",
      );
    }
    const recorded = await workRequest(
      page,
      "operation.execute",
      {
        operationId: operationId(),
        task: "note.add",
        binding: { kind: "NOTE", target },
        inputs: { "input:noteText": `Synthetic note during held ${marker}` },
      },
      access,
    );
    expect(recorded.outcome.kind).toBe("ACCEPTED");
    expect(await competing()).toBe(429);
  };

  const heldId = operationId();
  const held = frame(caseId, heldId, "held.bin", "26214400", hash, bytes);
  const ingress = holdUpload(held.length);
  try {
    await ingress.admitted;
    ingress.pending.write(held.subarray(0, 4096));
    await expect.poll(competing).toBe(429);
    await ordinary("ingress");
  } finally {
    ingress.pending.destroy();
  }
  await expect.poll(competing).toBe(400);
  expect(
    (await workRequest(page, "operation.get", { operationId: heldId }, access)).outcome.kind,
  ).not.toBe("ACCEPTED");

  const body = selection(exactId);
  const egress = start(downloadPath, {
    "Content-Type": "application/json",
    "Content-Length": body.length,
  });
  try {
    egress.pending.end(body);
    const response = await egress.reply;
    expect(response.statusCode).toBe(200);
    const first = await new Promise<Buffer>((resolve, reject) => {
      response.once("error", reject);
      response.once("data", (chunk: Buffer) => {
        response.pause();
        resolve(chunk);
      });
    });
    expect(first.length).toBeLessThan(maximum);
    expect(response.complete).toBe(false);
    await expect.poll(competing).toBe(429);
    await ordinary("egress");
    expect(response.complete).toBe(false);
  } finally {
    egress.pending.destroy();
  }
  await expect.poll(competing).toBe(400);
});

test("expires a connected upload at the production transfer deadline", async ({ page }) => {
  test.setTimeout(225_000);
  await openAuthenticated(page);
  const { holdUpload, complete, access } = await wire(page);
  const caseId = operationId();
  const opened = await workRequest(
    page,
    "operation.execute",
    {
      operationId: caseId,
      task: "case.open",
      binding: { kind: "CASE", expectedRevision: 0 },
      inputs: {},
    },
    access,
  );
  expect(opened.outcome.kind).toBe("ACCEPTED");

  const id = operationId();
  const bytes = Buffer.alloc(maximum, 4);
  const body = frame(caseId, id, "paced.bin", String(maximum), digest(bytes), bytes);
  const path = "/api/attachment.upload";
  const competing = async () => (await complete(path, multipart, body.subarray(0, 20))).status;
  const began = performance.now();
  const transfer = holdUpload(body.length, 0);
  const terminated = transfer.reply.then(
    (response) => {
      response.resume();
      return { status: response.statusCode };
    },
    (error: unknown) => ({ error }),
  );
  let sent = 4096;
  let drip: ReturnType<typeof setInterval> | undefined;
  try {
    await transfer.admitted;
    transfer.pending.write(body.subarray(0, sent));
    // Continue sending slowly enough to hold the transfer, above Kestrel's body minimum.
    drip = setInterval(() => {
      transfer.pending.write(body.subarray(sent, sent + 4096));
      sent += 4096;
    }, 1000);
    await expect.poll(competing).toBe(429);
    const end = await terminated;
    expect(end).toMatchObject({ error: { code: "ECONNRESET" } });
    expect(performance.now() - began).toBeGreaterThanOrEqual(180_000);
    expect(sent).toBeLessThan(body.length);
  } finally {
    clearInterval(drip);
    transfer.pending.destroy();
  }
  await expect.poll(competing).toBe(400);
  const lookup = await workRequest(page, "operation.get", { operationId: id }, access);
  expect(lookup.outcome.kind).toBe("PENDING");
});

test("lists all retained attachments in DATA and Web through the hundred-file quota", async ({
  page,
}) => {
  test.setTimeout(120_000);
  await openAuthenticated(page);
  const { complete, access } = await wire(page);
  const caseId = operationId();
  const target = { kind: "ID", caseId } as const;
  const opened = await workRequest(
    page,
    "operation.execute",
    {
      operationId: caseId,
      task: "case.open",
      binding: { kind: "CASE", expectedRevision: 0 },
      inputs: {},
    },
    access,
  );
  expect(opened.outcome.kind).toBe("ACCEPTED");

  const uploaded = new Map<string, { name: string; bytes: Buffer }>();
  const panel = page.getByRole("region", { name: "Attachments", exact: true });
  const visibleRows = panel.locator(".data-table tbody");
  const send = (id: string, name: string, bytes: Buffer) =>
    complete(
      "/api/attachment.upload",
      multipart,
      frame(caseId, id, name, String(bytes.length), digest(bytes), bytes),
    );

  const readback = async (total: number) => {
    const expectedIds = [...uploaded.keys()].sort();
    const data = await workRequest(page, "case.attachments", { target }, access);
    if (data.outcome.kind !== "SUCCEEDED") {
      throw new Error("Expected the authorized attachment DATA list.");
    }
    expect(data.outcome.data.items).toHaveLength(total);
    expect(data.outcome.data.items.map(({ attachmentId }) => attachmentId).toSorted()).toEqual(
      expectedIds,
    );

    const incoming = page.waitForResponse(
      (response) => new URL(response.url()).pathname === "/api/case.attachments",
    );
    await page.goto(casePath(caseId));
    const response = await incoming;
    expect(response.status()).toBe(200);
    expect((await response.body()).byteLength).toBeLessThan(strictByteProfile.maximumResponseBytes);
    const human = (await response.json()) as ResponseFor<"case.attachments", "HUMAN">;
    if (human.outcome.kind !== "SUCCEEDED") {
      throw new Error("Expected the authorized attachment HUMAN list.");
    }
    const region = human.outcome.document.screen.regions.find(({ role }) => role === "ATTACHMENTS");
    if (region?.role !== "ATTACHMENTS") {
      throw new Error("Expected an attachment table in the HUMAN list.");
    }
    const { rows } = region.content;
    expect(rows).toHaveLength(total);
    expect(rows.map(({ key }) => key).toSorted()).toEqual(expectedIds);
    await expect(visibleRows).toHaveCount(total);
    await expect(panel.getByRole("alert")).toHaveCount(0);
    return rows;
  };

  const downloadAt = async (rows: Awaited<ReturnType<typeof readback>>, index: number) => {
    const { key } = rows[index]!;
    const item = uploaded.get(key)!;
    const visible = visibleRows.nth(index);
    await expect(visible).toContainText(item.name);
    await downloadAttachment(page, visible, item.name, item.bytes);
  };

  for (const total of [50, 51, 100]) {
    while (uploaded.size < total) {
      const number = uploaded.size + 1;
      const id = operationId();
      const name = `slot-${String(number).padStart(3, "0")}.bin`;
      const bytes = Buffer.from(`Synthetic attachment ${number}`);
      const accepted = await send(id, name, bytes);
      expect(accepted.status, name).toBe(200);
      expect(JSON.parse(accepted.bytes.toString()), name).toMatchObject({
        operationId: id,
        outcome: { kind: "ACCEPTED" },
      });
      uploaded.set(id, { name, bytes });
    }
    const rows = await readback(total);
    if (total === 51) {
      await downloadAt(rows, 50);
    }
  }

  const extraId = operationId();
  const extra = await send(
    extraId,
    "slot-101.bin",
    Buffer.from("Synthetic distinct attachment above quota"),
  );
  expect(extra.status).toBe(200);
  expect(JSON.parse(extra.bytes.toString())).toMatchObject({
    operationId: extraId,
    outcome: { kind: "REJECTED" },
  });
  expect(extra.bytes.toString()).toContain("ATTACHMENT_CAPACITY_REACHED");
  await downloadAt(await readback(100), 75);
});
