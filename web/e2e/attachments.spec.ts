import { createHash, randomUUID } from "node:crypto";
import { mkdir, readFile, writeFile } from "node:fs/promises";
import { dirname } from "node:path";
import { deflateSync } from "node:zlib";
import {
  errors,
  expect,
  test,
  type Frame,
  type Locator,
  type Page,
  type Request,
} from "./fixtures";
import type { ResponseFor } from "@contracts/client";
import { operationId as mintOperationId } from "../src/operation/operationId";
import { casePath } from "../src/routing/routes";
import { openCase } from "./case-workflow";
import { bluePage, filledWidgetPdf, redPage, syntheticPdf } from "./attachment-pdf-fixtures";
import {
  attachmentMenu,
  attachmentMenuItem,
  chooseAttachmentAction,
  confirmAttachmentChange as confirm,
  downloadAttachment as download,
  holdAttachmentTransferResponse,
  uploadAttachment as upload,
} from "./attachment-workflow";
import { noHorizontalOverflow } from "./layout-support";
import { selectLanguage } from "./localization-support";
import {
  browserRequest,
  expectAccessible,
  login,
  openAuthenticated,
  seedSignedOut,
} from "./session-helpers";
import { recoveryRecords } from "./recovery-storage";
import { workRequest, type observedAccess } from "./work-workflow";

const png = Buffer.from(
  "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/iZk9HQAAAABJRU5ErkJggg==",
  "base64",
);
const jpeg = Buffer.from(
  "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAoHCAkIBgoJCAkMCwoMDxoRDw4ODx8WGBMaJSEnJiQhJCMpLjsyKSw4LCMkM0Y0OD0/QkNCKDFITUhATTtBQj//2wBDAQsMDA8NDx4RER4/KiQqPz8/Pz8/Pz8/Pz8/Pz8/Pz8/Pz8/Pz8/Pz8/Pz8/Pz8/Pz8/Pz8/Pz8/Pz8/Pz8/Pz//wAARCAABAAEDASIAAhEBAxEB/8QAFQABAQAAAAAAAAAAAAAAAAAAAAb/xAAUEAEAAAAAAAAAAAAAAAAAAAAA/8QAFQEBAQAAAAAAAAAAAAAAAAAABQf/xAAUEQEAAAAAAAAAAAAAAAAAAAAA/9oADAMBAAIRAxEAPwCVAAK4/9k=",
  "base64",
);
const evidence = Buffer.from("original evidence");

const viewerPath = "/attachment-preview/viewer";
const pdfName = "coloured-pages.pdf";
const documentPanel = (page: Page) =>
  page.getByRole("region", { name: "Attachments", exact: true });

/**
 * Takes the session away from the page and holds its other requests until the returned release. The
 * page may check anything at any time, and the first refused request ends the session on screen.
 */
const loseSessionBefore = async (page: Page, path: string) => {
  const refused = Promise.withResolvers<void>();
  await page.route(
    ({ pathname }) => pathname.startsWith("/api/") && pathname !== path,
    async (route) => {
      await refused.promise;
      // The page gives up its other requests once the session ended.
      await route.continue().catch(() => undefined);
    },
  );
  await page.context().clearCookies({ name: "__Host-ClaimGrindSession" });
  return refused.resolve;
};

const attachmentInFreshDisplay = async (
  page: Page,
  marker: string,
  name: string,
  bytes: Buffer,
) => {
  await openAuthenticated(page);
  const caseId = mintOperationId();
  const opened = await workRequest(page, "operation.execute", {
    operationId: caseId,
    task: "case.open",
    binding: { kind: "CASE", expectedRevision: 0 },
    inputs: { "field:incidentDescription": marker },
  });
  expect(opened.outcome.kind).toBe("ACCEPTED");
  await page.goto(casePath(caseId));
  const { row } = await upload(page, documentPanel(page), name, name, "application/pdf", bytes);
  // Give the keyboard assertions their own admitted case view after the unrelated upload setup.
  await page.reload();
  await expect(row).toBeVisible();
  return row;
};
const addListedAttachment = async (
  page: Page,
  panel: Locator,
  name: string,
  mimeType: string,
  buffer: Buffer,
) => {
  await expect(panel.getByRole("button", { name: "Choose a file", exact: true })).toBeEnabled();
  const listed = panel.locator(".data-table tbody").filter({
    has: page.getByText(name, { exact: true }),
  });
  const expectedCount = (await listed.count()) + 1;
  await panel.locator('input[type="file"]').setInputFiles({ name, mimeType, buffer });
  const { operationId } = await confirm(page, "/api/attachment.upload");
  await expect(listed).toHaveCount(expectedCount);
  return operationId;
};

const previewDocument = async (row: Locator) => {
  const preview = attachmentMenu(row);
  await expect(preview).toBeEnabled();
  await chooseAttachmentAction(row, "Try preview");
  const iframe = row.locator("iframe");
  await expect(iframe).toHaveAttribute("title", "Try preview");
  return {
    preview,
    iframe,
    status: row.getByRole("status"),
    close: row.getByRole("button", { name: "Close", exact: true }),
  };
};

const viewerFrame = (page: Page) => {
  const frame = page.frame({ url: (url) => url.pathname === viewerPath });
  if (frame === null) {
    throw new Error("Expected the attachment viewer frame.");
  }
  return frame;
};

const centerPixel = (frame: Frame) =>
  frame.locator("canvas").evaluate((canvas) => {
    if (!(canvas instanceof HTMLCanvasElement)) {
      throw new TypeError("Expected the viewer canvas.");
    }
    const context = canvas.getContext("2d")!;
    return Array.from(
      context.getImageData(Math.floor(canvas.width / 2), Math.floor(canvas.height / 2), 1, 1).data,
    );
  });

// macOS WebKit's default Tab behavior skips buttons. Option+Tab includes them.
const pagerTab = (browserName: string) =>
  browserName === "webkit" && process.platform === "darwin" ? "Alt+Tab" : "Tab";

test("refuses retained attachment metadata before confirmation or upload @engine", async ({
  page,
}) => {
  await openAuthenticated(page);
  await openCase(page, `ATTACH-DUPLICATE-${randomUUID().slice(0, 8)}`);
  const attachments = documentPanel(page);
  await upload(page, attachments, "initial.txt", "initial.txt", "text/plain", evidence);
  const uploads: string[] = [];
  page.on("request", (request) => {
    const path = new URL(request.url()).pathname;
    if (path === "/api/attachment.upload") {
      uploads.push(path);
    }
  });
  const preview = page.waitForResponse(
    (response) => new URL(response.url()).pathname === "/api/operation.preview",
  );
  await attachments.locator('input[type="file"]').setInputFiles({
    name: "another-name.txt",
    mimeType: "text/plain",
    buffer: evidence,
  });
  const result: unknown = await (await preview).json();
  expect(result).toMatchObject({
    outcome: {
      kind: "REJECTED",
      rejection: {
        advice: { message: { messageId: "diagnostic.ATTACHMENT_DUPLICATE" } },
      },
    },
  });
  await expect(page.getByRole("dialog").locator("[data-confirm-operation]")).toHaveCount(0);
  expect(uploads).toEqual([]);
  await expect(attachments.locator(".data-table tbody")).toHaveCount(1);
});

test("the file chooser, drop and paste share bounded attachment intake", async ({ page }, info) => {
  await openAuthenticated(page);
  await openCase(page, `ATTACH-INTAKE-${randomUUID().slice(0, 8)}`);
  const panel = documentPanel(page);
  await expect(panel.getByRole("button", { name: "Choose a file", exact: true })).toHaveCount(1);
  const target = panel.getByRole("button", { name: "Drop or paste a file", exact: true });
  await target.focus();
  await expect(panel.locator(".file-drop")).toHaveAttribute("data-focused", "true");

  const recordIntake = async (name: string) => {
    const dialog = page.getByRole("dialog");
    await expect(dialog).toContainText(name);
    const uploaded = page.waitForResponse(
      (response) => new URL(response.url()).pathname === "/api/attachment.upload",
    );
    await dialog.locator("button[data-confirm-operation]").click();
    expect((await uploaded).status()).toBe(200);
    await expect(dialog).toHaveCount(0);
    await expect(panel.getByRole("row").filter({ hasText: name })).toHaveCount(1);
  };

  const observed: string[] = [];
  page.on("request", (request) => {
    const path = new URL(request.url()).pathname;
    if (path === "/api/operation.preview" || path === "/api/attachment.upload") {
      observed.push(path);
    }
  });
  await panel.locator('input[type="file"]').setInputFiles({
    name: "oversize.txt",
    mimeType: "text/plain",
    buffer: Buffer.alloc(26_214_401),
  });
  await expect(panel.getByRole("alert")).toContainText("26,214,401 bytes");
  await expect(panel.getByRole("alert")).toContainText("26,214,400 bytes or fewer");
  expect(observed).toEqual([]);

  const drop = panel.locator(".file-drop");
  const path = info.outputPath("dropped.txt");
  await mkdir(dirname(path), { recursive: true });
  await writeFile(path, "drop source");
  await drop.scrollIntoViewIfNeeded();
  const box = await drop.boundingBox();
  expect(box).not.toBeNull();
  const { x, y, width, height } = box!;
  const session = await page.context().newCDPSession(page);
  try {
    for (const type of ["dragEnter", "dragOver", "drop"] as const) {
      await session.send("Input.dispatchDragEvent", {
        type,
        x: x + width / 2,
        y: y + height / 2,
        data: {
          items: [{ mimeType: "text/plain", data: "Alternative drop representation" }],
          files: [path],
          dragOperationsMask: 1,
        },
      });
    }
  } finally {
    await session.detach();
  }
  await recordIntake("dropped.txt");
  await page.context().grantPermissions(["clipboard-read", "clipboard-write"]);
  await page.evaluate(async (base64) => {
    const image = new Blob([Uint8Array.fromBase64(base64)], { type: "image/png" });
    await navigator.clipboard.write([new ClipboardItem({ "image/png": image })]);
  }, png.toString("base64"));
  await target.focus();
  await page.keyboard.press("ControlOrMeta+v");
  await recordIntake("image.png");
});

test("paste counts files independently of alternate text representations @engine", async ({
  page,
}) => {
  await openAuthenticated(page);
  await openCase(page, `ATTACH-PASTE-${randomUUID().slice(0, 8)}`);
  const panel = documentPanel(page);
  const target = panel.getByRole("button", { name: "Drop or paste a file", exact: true });
  const paste = async (names: string[]) => {
    await target.focus();
    const fileCount = await target.evaluate((button, files) => {
      const transfer = new DataTransfer();
      for (const name of files) {
        transfer.items.add(new File(["Synthetic attachment"], name, { type: "text/plain" }));
      }
      transfer.setData("text/plain", "Alternate text");
      const event = new ClipboardEvent("paste", {
        bubbles: true,
        cancelable: true,
      });
      // Firefox drops clipboardData passed to the synthetic event constructor.
      Object.defineProperty(event, "clipboardData", { value: transfer });
      const count = event.clipboardData?.files.length;
      button.dispatchEvent(event);
      return count;
    }, names);
    expect(fileCount).toBe(names.length);
  };
  const prepared: string[] = [];
  page.on("request", (request) => {
    const path = new URL(request.url()).pathname;
    if (path === "/api/operation.preview" || path === "/api/attachment.upload") {
      prepared.push(path);
    }
  });
  for (const names of [[], ["first.txt", "second.txt"]]) {
    await paste(names);
    await expect(panel.getByRole("alert")).toHaveText("Drop or paste one file at a time.");
    await expect(page.getByRole("dialog")).toHaveCount(0);
    expect(prepared).toEqual([]);
  }
  await paste(["pasted.txt"]);
  await expect(page.getByRole("dialog")).toContainText("pasted.txt");
  await confirm(page, "/api/attachment.upload");
  await expect(panel.getByText("pasted.txt", { exact: true })).toBeVisible();
});

test("the chooser recovers from read and digest failures without sending the file", async ({
  page,
}) => {
  const canary = "/synthetic-private-path/attachment.png";
  await page.addInitScript((detail) => {
    File.prototype.arrayBuffer = function arrayBuffer(this: File) {
      return this.name === "unreadable.png"
        ? Promise.reject(new DOMException(detail, "NotReadableError"))
        : Blob.prototype.arrayBuffer.call(this);
    };
    const digestOriginal = crypto.subtle.digest.bind(crypto.subtle);
    SubtleCrypto.prototype.digest = function digest(algorithm, data) {
      if (document.documentElement.dataset["rejectAttachmentDigest"] === "true") {
        delete document.documentElement.dataset["rejectAttachmentDigest"];
        return Promise.reject(new Error(detail));
      }
      return digestOriginal(algorithm, data);
    };
  }, canary);
  await openAuthenticated(page);
  await openCase(page, `ATTACH-LOCAL-FAULT-${randomUUID().slice(0, 8)}`);
  const panel = documentPanel(page);
  const picker = panel.getByRole("button", { name: "Choose a file", exact: true });
  const alert = panel.getByRole("alert");
  const requests: string[] = [];
  const diagnostics: string[] = [];
  page.on("request", (request) => {
    const path = new URL(request.url()).pathname;
    if (path === "/api/operation.preview" || path === "/api/attachment.upload") {
      requests.push(path);
    }
  });
  page.on("console", (message) => diagnostics.push(message.text()));
  page.on("pageerror", (error) => diagnostics.push(error.message));
  const select = async (name: string) => {
    const chooser = page.waitForEvent("filechooser");
    await picker.click();
    await (await chooser).setFiles({ name, mimeType: "image/png", buffer: png });
  };

  await select("unreadable.png");
  await expect(alert).toHaveText("The selected file could not be read. Choose the file again.");
  await expect(picker).toBeEnabled();
  await page.evaluate(() => {
    document.documentElement.dataset["rejectAttachmentDigest"] = "true";
  });
  await select("readable.png");
  await expect(alert).toHaveText(
    "The browser could not prepare the selected file. Choose the file again.",
  );
  await expect(picker).toBeEnabled();
  await expect(page.getByRole("dialog")).toHaveCount(0);
  expect(requests).toEqual([]);
  expect(diagnostics.join("\n")).not.toContain(canary);

  await select("readable.png");
  await expect(page.getByRole("dialog")).toContainText("readable.png");
  await confirm(page, "/api/attachment.upload");
});

test("renders and pages through PDFs inside the opaque viewer @engine", async ({
  page,
  browserName,
}) => {
  test.setTimeout(90_000);
  await openAuthenticated(page);
  await openCase(page, `ATTACH-PDF-${randomUUID().slice(0, 8)}`);
  const bytes = syntheticPdf([redPage, bluePage]);
  const { row } = await upload(
    page,
    documentPanel(page),
    pdfName,
    pdfName,
    "application/pdf",
    bytes,
  );
  await page.evaluate(() => {
    const create = URL.createObjectURL.bind(URL);
    URL.createObjectURL = (object) => {
      if (object instanceof Blob && object.type === "application/pdf") {
        document.documentElement.dataset["pdfBlobCreated"] = "true";
      }
      return create(object);
    };
  });
  const viewer = page.waitForResponse(
    (response) => new URL(response.url()).pathname === viewerPath,
  );
  const controls = await previewDocument(row);
  await expect(controls.close).toBeFocused();
  await expect(controls.iframe).toHaveAttribute("sandbox", "allow-scripts");
  await expect(controls.iframe).toHaveAttribute("tabindex", "-1");
  await expect(controls.status).toHaveAttribute("aria-live", "polite");
  await expect(controls.status).toHaveText("Page 1 of 2");
  const frame = viewerFrame(page);
  expect(await centerPixel(frame)).toEqual([255, 0, 0, 255]);
  const response = await viewer;
  expect(response.status()).toBe(200);
  expect(response.headers()["x-frame-options"]).toBeUndefined();
  const hash = (content: string) => createHash("sha256").update(content).digest("base64");
  const script = await frame.locator("script").textContent();
  expect(script).toBeTruthy();
  await expect(frame.locator("style, [style]")).toHaveCount(0);
  expect(response.headers()["content-security-policy"]).toContain(
    `script-src 'sha256-${hash(script ?? "")}' 'wasm-unsafe-eval'; style-src 'none'`,
  );

  const sandbox = await frame.evaluate(async () => {
    const violations: string[] = [];
    document.addEventListener("securitypolicyviolation", (event) => {
      violations.push(event.effectiveDirective);
    });
    const denies = (read: () => unknown) => {
      try {
        return read() === "";
      } catch {
        return true;
      }
    };
    const requests = await Promise.allSettled([
      fetch(`${location.origin}/health/live`),
      fetch("https://claimgrind-preview-probe.invalid/"),
    ]);
    await new Promise<void>((resolve) => {
      setTimeout(resolve, 50);
    });
    return {
      origin: window.origin,
      cookie: denies(() => document.cookie),
      parentDocument: denies(() => parent.document),
      localStorage: denies(() => localStorage),
      requests: requests.map(({ status }) => status),
      violations,
    };
  });
  expect(sandbox).toMatchObject({
    origin: "null",
    cookie: true,
    parentDocument: true,
    localStorage: true,
    requests: ["rejected", "rejected"],
  });
  expect(sandbox.violations.filter((directive) => directive === "connect-src")).toHaveLength(2);

  const next = row.getByRole("button", { name: "Next page", exact: true });
  const previous = row.getByRole("button", { name: "Previous page", exact: true });
  await expect(previous).toBeDisabled();
  await page.keyboard.press(pagerTab(browserName));
  await expect(next).toBeFocused();
  await page.keyboard.down("Enter");
  try {
    await expect(controls.status).toHaveText("Page 2 of 2");
    await expect(next).toBeDisabled();
    await expect(previous).toBeFocused();
    expect(await centerPixel(frame)).toEqual([0, 0, 255, 255]);
    await page.keyboard.down("Enter");
    await expect(previous).toBeFocused();
    await expect(controls.status).toHaveText("Page 2 of 2");
  } finally {
    await page.keyboard.up("Enter");
  }
  await page.keyboard.press("Enter");
  await expect(controls.status).toHaveText("Page 1 of 2");
  await expect(previous).toBeDisabled();
  await expect(next).toBeFocused();
  expect(await centerPixel(frame)).toEqual([255, 0, 0, 255]);
  await expect(page.locator("html")).not.toHaveAttribute("data-pdf-blob-created", "true");
  await page.emulateMedia({ forcedColors: "active" });
  expect(await centerPixel(frame)).toEqual([255, 0, 0, 255]);
  await expectAccessible(page);
  await page.keyboard.press(`Shift+${pagerTab(browserName)}`);
  await expect(controls.close).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(controls.iframe).toHaveCount(0);
  await expect(controls.preview).toBeFocused();
});

test("keeps the PDF pager usable in narrow Arabic and forced colors @engine", async ({
  page,
  browserName,
}) => {
  await openAuthenticated(page);
  await openCase(page, `ATTACH-RTL-${randomUUID().slice(0, 8)}`);
  await upload(
    page,
    documentPanel(page),
    pdfName,
    pdfName,
    "application/pdf",
    syntheticPdf([redPage, bluePage]),
  );
  await selectLanguage(page, "ar");
  await page.setViewportSize({ width: 390, height: 844 });
  await page.emulateMedia({ forcedColors: "active" });

  const panel = page.getByRole("region", { name: "المرفقات", exact: true });
  await expect(panel.getByRole("button", { name: "اختر ملفًا", exact: true })).toBeVisible();
  await expect(panel.locator('input[type="file"]')).toBeHidden();
  const row = panel.locator(".data-table tbody").filter({ hasText: pdfName });
  const preview = attachmentMenu(row);
  await chooseAttachmentAction(row, "جرّب المعاينة", "Enter");
  const iframe = row.locator("iframe");
  await expect(iframe).toHaveAttribute("title", "جرّب المعاينة");
  const close = row.getByRole("button", { name: "إغلاق", exact: true });
  const next = row.getByRole("button", { name: "الصفحة التالية", exact: true });
  const previous = row.getByRole("button", { name: "الصفحة السابقة", exact: true });
  const status = row.getByRole("status");
  await expect(status).toHaveText("الصفحة \u20681\u2069 من \u20682\u2069");
  await expect(close).toBeFocused();
  await page.keyboard.press(pagerTab(browserName));
  await expect(next).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(status).toHaveText("الصفحة \u20682\u2069 من \u20682\u2069");
  await expect(previous).toBeFocused();
  expect(await centerPixel(viewerFrame(page))).toEqual([0, 0, 255, 255]);
  await noHorizontalOverflow(page, "narrow");
  await expectAccessible(page);
  await page.keyboard.press("Enter");
  await expect(status).toHaveText("الصفحة \u20681\u2069 من \u20682\u2069");
  await expect(next).toBeFocused();
  await page.keyboard.press(`Shift+${pagerTab(browserName)}`);
  await expect(close).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(iframe).toHaveCount(0);
  await expect(preview).toBeFocused();
});

test("paints a filled PDF widget into the canvas without interactive elements @engine", async ({
  page,
}) => {
  await openAuthenticated(page);
  await openCase(page, `ATTACH-WIDGET-${randomUUID().slice(0, 8)}`);
  const { row } = await upload(
    page,
    documentPanel(page),
    pdfName,
    pdfName,
    "application/pdf",
    filledWidgetPdf(),
  );
  // Establish a fresh display admission after setup before testing the viewer.
  const refreshed = page.waitForResponse(
    (response) => response.url().endsWith("/api/case.attachments") && response.status() === 200,
  );
  await page.evaluate(() => {
    window.dispatchEvent(new Event("focus"));
  });
  await refreshed;
  const controls = await previewDocument(row);
  await expect(controls.status).toHaveText("Page 1 of 1");
  const frame = viewerFrame(page);
  expect(await centerPixel(frame)).toEqual([255, 0, 0, 255]);
  expect(
    await frame
      .locator("body")
      .evaluate((body) => Array.from(body.children, (element) => element.localName).toSorted()),
  ).toEqual(["script", "svg"]);
  await expect(frame.locator("style, [style]")).toHaveCount(0);
});

for (const moveFocusOutside of [false, true]) {
  test(`discards invalid trapped-frame replies and preserves download with focus ${moveFocusOutside ? "outside" : "inside"} the pager @engine`, async ({
    page,
    browserName,
  }) => {
    test.setTimeout(90_000);
    await page.addInitScript((path) => {
      if (location.pathname !== path) {
        return;
      }
      window.addEventListener("message", (event: MessageEvent<unknown>) => {
        const [port] = event.ports;
        if (
          event.source !== parent ||
          event.data !== "claimgrind-attachment-preview" ||
          port === undefined
        ) {
          return;
        }
        event.stopImmediatePropagation();
        port.onmessage = ({ data }: MessageEvent<{ requestId: number; page: number }>) => {
          if (data.page === 1) {
            port.postMessage({ requestId: data.requestId, page: 1, pageCount: 2 });
          } else if (data.page === 2) {
            for (const reply of [
              { requestId: data.requestId, page: 2, pageCount: 2.5 },
              { requestId: data.requestId, page: 2, pageCount: 1 },
              { requestId: data.requestId + 4, page: 2, pageCount: 2 },
              { requestId: data.requestId, page: 2, pageCount: 2, extra: 0 },
            ]) {
              port.postMessage(reply);
            }
            document.documentElement.dataset["badRepliesSent"] = "true";
          }
        };
      });
    }, viewerPath);
    await openAuthenticated(page);
    await openCase(page, `ATTACH-PDF-REPLY-${randomUUID().slice(0, 8)}`);
    const bytes = syntheticPdf([redPage, bluePage]);
    const { row } = await upload(
      page,
      documentPanel(page),
      pdfName,
      pdfName,
      "application/pdf",
      bytes,
    );
    const { status, iframe, close } = await previewDocument(row);
    await expect(status).toHaveText("Page 1 of 2");
    await page.keyboard.press(pagerTab(browserName));
    await expect(row.getByRole("button", { name: "Next page", exact: true })).toBeFocused();
    await page.evaluate(() => {
      const schedule = window.setTimeout;
      const cancel = window.clearTimeout;
      const scheduleDeadline = (handler: TimerHandler, delay?: number, ...args: unknown[]) => {
        const timer = schedule(handler, delay, ...args);
        if (delay === 20_000 && typeof handler === "function") {
          window.setTimeout = schedule;
          // Deliver the pager deadline independently of the shorter private display lifetime.
          const fire = () => {
            window.clearTimeout(timer);
            Reflect.apply(handler, window, args);
          };
          document.addEventListener("qualification-pdf-deadline", fire, { once: true });
          window.clearTimeout = (id) => {
            if (id === timer) {
              document.removeEventListener("qualification-pdf-deadline", fire);
              window.clearTimeout = cancel;
            }
            cancel(id);
          };
        }
        return timer;
      };
      Object.defineProperty(window, "setTimeout", { value: scheduleDeadline });
    });
    await page.keyboard.press("Enter");
    await expect(row.getByRole("button", { name: "Previous page", exact: true })).toBeFocused();
    await expect(viewerFrame(page).locator("html")).toHaveAttribute(
      "data-bad-replies-sent",
      "true",
    );
    await expect(status).toHaveText("Page 1 of 2");
    const downloadButton = attachmentMenu(row);
    if (moveFocusOutside) {
      await downloadButton.focus();
    }
    await page.evaluate(() => {
      document.dispatchEvent(new Event("qualification-pdf-deadline"));
    });
    await expect(row.getByRole("alert")).toHaveText(
      "The browser could not open the attachment preview.",
    );
    await expect(iframe).toHaveCount(0);
    await expect(moveFocusOutside ? downloadButton : close).toBeFocused();
    await download(page, row, pdfName, bytes);
  });
}

const navigateWhileRendering = (row: Locator, label: "Next page" | "Close") =>
  row.evaluate((element, command) => {
    const buttons = [...element.querySelectorAll<HTMLButtonElement>(".attachment-preview button")];
    const next = buttons.find((button) => button.textContent === "Next page")!;
    const target = buttons.find((button) => button.textContent === command)!;
    const started = performance.now();
    next.click();
    return new Promise<{ elapsed: number; pending: boolean }>((resolve) => {
      setTimeout(() => {
        const pending = element.querySelector('[role="status"]')?.textContent === "Page 1 of 3";
        target.click();
        resolve({ elapsed: performance.now() - started, pending });
      }, 100);
    });
  }, label);

test("keeps Next and Close responsive during heavy PDF rendering @engine", async ({ page }) => {
  test.setTimeout(120_000);
  await openAuthenticated(page);
  await openCase(page, `ATTACH-PDF-RENDER-${randomUUID().slice(0, 8)}`);
  const heavy = "0 0 m 5 5 l S\n".repeat(750_000);
  const bytes = syntheticPdf([redPage, { flate: deflateSync(heavy) }, bluePage]);
  const { row } = await upload(
    page,
    documentPanel(page),
    pdfName,
    pdfName,
    "application/pdf",
    bytes,
  );
  const first = await previewDocument(row);
  await expect(first.status).toHaveText("Page 1 of 3");
  const next = await navigateWhileRendering(row, "Next page");
  await expect(first.status).toHaveText("Page 3 of 3");
  await first.close.click();

  const second = await previewDocument(row);
  await expect(second.status).toHaveText("Page 1 of 3");
  const close = await navigateWhileRendering(row, "Close");
  await expect(second.iframe).toHaveCount(0);
  await expect(second.preview).toBeFocused();
  await test.info().attach("pdf-parent-responsiveness", {
    body: JSON.stringify({ next, close }),
    contentType: "application/json",
  });
  for (const result of [next, close]) {
    expect(result.pending).toBe(true);
    expect(result.elapsed).toBeLessThan(700);
  }
});

const previewImage = async (row: Locator, name: string) => {
  const preview = attachmentMenu(row);
  await expect(preview).toBeEnabled();
  await chooseAttachmentAction(row, "Try preview", "Enter");
  const img = row.getByRole("img", { name });
  await expect(img).toHaveAttribute("src", /^blob:/u);
  await expect
    .poll(() =>
      img.evaluate((element) => element instanceof HTMLImageElement && element.naturalWidth),
    )
    .toBe(1);
  return { img, preview };
};

test("a delayed PDF preview preserves deliberately moved keyboard focus @engine", async ({
  page,
}) => {
  test.setTimeout(90_000);
  await openAuthenticated(page);
  await openCase(page, `ATTACH-PDF-FOCUS-${randomUUID().slice(0, 8)}`);
  const { row } = await upload(
    page,
    documentPanel(page),
    pdfName,
    pdfName,
    "application/pdf",
    syntheticPdf([redPage]),
  );
  const preview = attachmentMenu(row);
  const close = row.getByRole("button", { name: "Close", exact: true });
  const frame = row.locator("iframe");
  const rendered = row.getByRole("status");
  const other = page.locator(".case-timeline-panel").getByRole("tab", {
    name: "Attachments",
    exact: true,
  });
  const held = Promise.withResolvers<void>();
  const release = Promise.withResolvers<void>();
  await page.route(
    "**/api/attachment.preview",
    async (route) => {
      const response = await route.fetch({ maxRedirects: 0 });
      expect(response.status()).toBe(200);
      expect(response.headers()["content-type"]).toBe("application/pdf");
      held.resolve();
      await release.promise;
      await route.fulfill({ response });
    },
    { times: 1 },
  );

  await chooseAttachmentAction(row, "Try preview", "Enter");
  try {
    await held.promise;
    await expect(frame).toHaveCount(0);
    await other.focus();
    await expect(other).toBeFocused();
  } finally {
    release.resolve();
  }
  await expect(rendered).toHaveText("Page 1 of 1");
  await expect(other).toBeFocused();

  await close.focus();
  await page.keyboard.press("Enter");
  await expect(frame).toHaveCount(0);
  await expect(preview).toBeFocused();
  await chooseAttachmentAction(row, "Try preview", "Enter");
  await expect(rendered).toHaveText("Page 1 of 1");
  await expect(close).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(frame).toHaveCount(0);
  await expect(preview).toBeFocused();
});

for (const transfer of ["preview", "download"] as const) {
  test(`keyboard focus survives a held attachment ${transfer} @engine`, async ({ page }) => {
    test.setTimeout(90_000);
    const name = "unrenderable-preview.pdf";
    const bytes = Buffer.from("%PDF-1.7\n");
    const panel = documentPanel(page);
    const row = await attachmentInFreshDisplay(
      page,
      `ATTACH-TRANSFER-FOCUS-${randomUUID().slice(0, 8)}`,
      name,
      bytes,
    );
    const trigger = attachmentMenu(row);
    const transferLabel = transfer === "preview" ? "Try preview" : "Download";
    const path = `/api/attachment.${transfer}`;
    const { isTransfer, heldStatus, release } = await holdAttachmentTransferResponse(page, path);

    const delivery = transfer === "download" ? page.waitForEvent("download") : null;
    try {
      await chooseAttachmentAction(row, transferLabel, "Enter");
      expect(await heldStatus).toBe(200);
      await expect(trigger).toBeFocused();
      await expect(trigger).toHaveAttribute("aria-disabled", "true");
      await expect(trigger).not.toHaveAttribute("disabled");
      await expect(trigger).toHaveCSS("cursor", "not-allowed");
      const repeated = page.waitForRequest(isTransfer, { timeout: 750 }).then(
        () => true,
        (error: unknown) => {
          if (error instanceof errors.TimeoutError) {
            return false;
          }
          throw error;
        },
      );
      await page.keyboard.press("Enter");
      expect(await repeated).toBe(false);
    } finally {
      release();
    }

    if (delivery === null) {
      await expect(panel.getByRole("alert")).toHaveText(
        "The browser could not open the attachment preview.",
      );
      await row.getByRole("button", { name: "Close", exact: true }).click();
    } else {
      const downloaded = await delivery;
      expect(downloaded.suggestedFilename()).toBe(name);
      expect(await readFile(await downloaded.path())).toEqual(bytes);
    }
    await expect(trigger).toBeEnabled();
    await expect(trigger).toBeFocused();
    await expect(trigger).toHaveCSS("cursor", "pointer");
  });
}

for (const [transfer, key] of [
  ["preview", "Enter"],
  ["download", "Enter"],
  ["download", "Space"],
] as const) {
  test(`held ${key} cannot activate attachment ${transfer} across settlement @engine`, async ({
    page,
  }) => {
    test.setTimeout(90_000);
    const bytes = syntheticPdf([redPage]);
    const row = await attachmentInFreshDisplay(
      page,
      `ATTACH-SETTLEMENT-${randomUUID().slice(0, 8)}`,
      pdfName,
      bytes,
    );
    const trigger = attachmentMenu(row);
    const transferLabel = transfer === "preview" ? "Try preview" : "Download";
    const close = row.getByRole("button", { name: "Close", exact: true });
    const frame = row.locator("iframe");
    const status = row.getByRole("status");
    const path = `/api/attachment.${transfer}`;
    const { isTransfer, heldStatus, release } = await holdAttachmentTransferResponse(page, path);
    let requests = 0;
    page.on("request", (request) => {
      if (isTransfer(request)) {
        requests++;
      }
    });

    const delivery = transfer === "download" ? page.waitForEvent("download") : null;
    await chooseAttachmentAction(row, transferLabel, "Enter");
    try {
      expect(await heldStatus).toBe(200);
      await expect(trigger).toHaveAttribute("aria-disabled", "true");
      await expect(trigger).toBeFocused();
      await page.keyboard.down(key);
    } finally {
      release();
    }
    try {
      if (delivery === null) {
        await expect(status).toHaveText("Page 1 of 1");
        await expect(close).toBeFocused();
      } else {
        const downloaded = await delivery;
        expect(downloaded.suggestedFilename()).toBe(pdfName);
        expect(await readFile(await downloaded.path())).toEqual(bytes);
        await expect(trigger).toBeEnabled();
      }
      if (key === "Enter") {
        await page.keyboard.down(key);
      }
    } finally {
      await page.keyboard.up(key);
    }
    const queued = await page
      .waitForRequest(isTransfer, { timeout: 750 })
      .catch((error: unknown) => {
        if (error instanceof errors.TimeoutError) {
          return null;
        }
        throw error;
      });
    expect(queued).toBeNull();
    expect(requests).toBe(1);

    if (transfer === "preview") {
      await expect(frame).toHaveCount(1);
      await expect(close).toBeFocused();
      await page.keyboard.press("Enter");
      await expect(frame).toHaveCount(0);
    }
    await expect(trigger).toBeFocused();
    const separate = page.waitForRequest(isTransfer);
    const nextDownload = transfer === "download" ? page.waitForEvent("download") : null;
    await chooseAttachmentAction(row, transferLabel, key);
    await separate;
    if (nextDownload === null) {
      await expect(status).toHaveText("Page 1 of 1");
    } else {
      const downloaded = await nextDownload;
      expect(downloaded.suggestedFilename()).toBe(pdfName);
      expect(await readFile(await downloaded.path())).toEqual(bytes);
    }
    expect(requests).toBe(2);
  });
}

test("a preview held under a mask opens once the case is confirmed again @engine", async ({
  page,
}) => {
  test.setTimeout(90_000);
  await page.clock.install();
  const name = `private-preview-${randomUUID().slice(0, 8)}.pdf`;
  const row = await attachmentInFreshDisplay(
    page,
    "Private preview",
    name,
    syntheticPdf([redPage]),
  );
  const preview = attachmentMenu(row);
  const frame = page.locator(`.case-workspace iframe[src="${viewerPath}"]`);
  const { isTransfer, heldStatus, release } = await holdAttachmentTransferResponse(
    page,
    "/api/attachment.preview",
  );
  let requests = 0;
  page.on("request", (request) => {
    requests += isTransfer(request) ? 1 : 0;
  });
  const freshCaseRequested = Promise.withResolvers<void>();
  const admitFreshCase = Promise.withResolvers<void>();
  const path = "**/api/case.get";
  try {
    await chooseAttachmentAction(row, "Try preview");
    expect(await heldStatus).toBe(200);
    await expect(preview).toHaveAttribute("aria-disabled", "true");
    await expect(frame).toHaveCount(0);
    await page.route(path, async (route) => {
      freshCaseRequested.resolve();
      await admitFreshCase.promise;
      await route.continue();
    });

    await page.clock.fastForward(16_000);
    await freshCaseRequested.promise;
    await expect(page.locator("body")).not.toContainText(name);
    release();
    await expect(page.locator("body")).not.toContainText(name);
    await expect(frame).toHaveCount(0);

    admitFreshCase.resolve();
    await expect(frame).toHaveCount(1);
    await expect(row.getByRole("status")).toHaveText("Page 1 of 1");
    expect(requests).toBe(1);
  } finally {
    release();
    admitFreshCase.resolve();
    await page.unroute(path);
  }
});

for (const { focusOutside, pointerTarget, gesture } of [
  { focusOutside: false, pointerTarget: null, gesture: "keyboard" },
  { focusOutside: true, pointerTarget: null, gesture: "keyboard" },
  { focusOutside: false, pointerTarget: "input", gesture: "mouse" },
  { focusOutside: true, pointerTarget: "label", gesture: "mouse" },
  { focusOutside: false, pointerTarget: "input", gesture: "touch" },
  { focusOutside: true, pointerTarget: "label", gesture: "touch" },
  { focusOutside: false, pointerTarget: "input", gesture: "touch cancel" },
] as const) {
  const useTouch = gesture === "touch" || gesture === "touch cancel";
  const name =
    pointerTarget === null
      ? `a failed attachment file read preserves ${focusOutside ? "external" : "picker"} focus`
      : `a held ${useTouch ? gesture : "pointer gesture"} on the attachment picker ${pointerTarget} stays inactive after settlement`;
  test(`${name} ${useTouch ? "@chromium" : "@engine"}`, async ({ page }) => {
    test.setTimeout(90_000);
    await page.addInitScript(() => {
      let blockFirstRead = true;
      File.prototype.arrayBuffer = function arrayBuffer(this: File) {
        if (this.name === "pending-selection.txt") {
          document.documentElement.dataset["secondFileRead"] = "started";
        }
        if (this.name === "unreadable.txt" && blockFirstRead) {
          blockFirstRead = false;
          document.documentElement.dataset["attachmentRead"] = "held";
          return new Promise<ArrayBuffer>((_resolve, reject) => {
            document.addEventListener(
              "reject-attachment-read",
              () => {
                reject(new DOMException("Synthetic unreadable file", "NotReadableError"));
              },
              { once: true },
            );
          });
        }
        return Blob.prototype.arrayBuffer.call(this);
      };
    });
    await openAuthenticated(page);
    await openCase(page, `ATTACH-PICKER-FOCUS-${randomUUID().slice(0, 8)}`);
    // Start the focus test with a freshly admitted case display after setup.
    await page.reload();
    const panel = documentPanel(page);
    const picker = panel.getByRole("button", { name: "Choose a file", exact: true });
    const input = panel.locator('input[type="file"]');
    const external = page.locator(".case-timeline-panel").getByRole("tab", {
      name: "Attachments",
      exact: true,
    });
    const file = {
      name: "unreadable.txt",
      mimeType: "text/plain",
      buffer: Buffer.from("synthetic file"),
    };
    const chooseFromKeyboard = async () => {
      const chooser = page.waitForEvent("filechooser");
      await page.keyboard.press("Enter");
      return chooser;
    };

    const pointerControl =
      pointerTarget === "label" ? picker.getByText("Choose a file", { exact: true }) : picker;
    const pointAtControl = async () => {
      await pointerControl.scrollIntoViewIfNeeded();
      const box = await pointerControl.boundingBox();
      if (box === null) {
        throw new Error("Expected a visible picker control.");
      }
      return { x: box.x + Math.min(box.width / 2, 24), y: box.y + box.height / 2 };
    };
    const touch = useTouch ? await page.context().newCDPSession(page) : null;
    if (touch !== null) {
      await touch.send("Emulation.setTouchEmulationEnabled", { enabled: true, maxTouchPoints: 1 });
    }
    const startPointer = async ({ x, y }: { x: number; y: number }) => {
      if (touch === null) {
        await page.mouse.move(x, y);
        await page.mouse.down();
      } else {
        await touch.send("Input.dispatchTouchEvent", {
          type: "touchStart",
          touchPoints: [{ x, y }],
        });
      }
    };
    const finishPointer = async (cancel = false) => {
      if (touch === null) {
        await page.mouse.up();
      } else {
        await touch.send("Input.dispatchTouchEvent", {
          type: cancel ? "touchCancel" : "touchEnd",
          touchPoints: [],
        });
      }
    };
    const observeChooser = () =>
      page.waitForEvent("filechooser", { timeout: 750 }).catch((error: unknown) => {
        if (error instanceof errors.TimeoutError) {
          return null;
        }
        throw error;
      });
    let choosers = 0;
    page.on("filechooser", () => {
      choosers++;
    });

    await picker.focus();
    await (await chooseFromKeyboard()).setFiles(file);
    const html = page.locator("html");
    let pointerDown = false;
    try {
      try {
        await expect(html).toHaveAttribute("data-attachment-read", "held");
        await expect(picker).toBeFocused();
        await expect(picker).toHaveAttribute("aria-disabled", "true");
        await expect(picker).not.toHaveAttribute("disabled");

        const busyChooser = observeChooser();
        await page.keyboard.press("Enter");
        expect(await busyChooser).toBeNull();
        await input.setInputFiles({ ...file, name: "pending-selection.txt" });
        await expect(html).not.toHaveAttribute("data-second-file-read");
        if (focusOutside) {
          await external.focus();
          await expect(external).toBeFocused();
        }
        if (pointerTarget !== null) {
          await startPointer(await pointAtControl());
          pointerDown = true;
        }
      } finally {
        await page.evaluate(() => {
          document.dispatchEvent(new Event("reject-attachment-read"));
        });
      }
      await expect(panel.getByRole("alert")).toHaveText(
        "The selected file could not be read. Choose the file again.",
      );
      await expect(picker).toBeEnabled();
      if (pointerDown) {
        const queuedChooser = observeChooser();
        await finishPointer(gesture === "touch cancel");
        pointerDown = false;
        expect(await queuedChooser).toBeNull();
      }
      expect(choosers).toBe(1);
      await expect(focusOutside ? external : picker).toBeFocused();
    } finally {
      if (pointerDown) {
        await finishPointer(true);
      }
    }

    if (pointerTarget === null) {
      if (focusOutside) {
        await picker.focus();
      }
      await (await chooseFromKeyboard()).setFiles(file);
    } else {
      const point = await pointAtControl();
      const fresh = page.waitForEvent("filechooser");
      await startPointer(point);
      await finishPointer();
      await (await fresh).setFiles(file);
    }
    expect(choosers).toBe(2);
    await expect(page.getByRole("dialog")).toContainText(file.name);
  });
}

test("held Enter closes a PDF preview once before a separate press can reopen it @engine", async ({
  page,
}) => {
  test.setTimeout(90_000);
  await openAuthenticated(page);
  await openCase(page, `ATTACH-PDF-CLOSE-${randomUUID().slice(0, 8)}`);
  const { row } = await upload(
    page,
    documentPanel(page),
    pdfName,
    pdfName,
    "application/pdf",
    syntheticPdf([redPage]),
  );
  const preview = attachmentMenu(row);
  const close = row.getByRole("button", { name: "Close", exact: true });
  const frame = row.locator("iframe");
  const isPreviewRequest = (request: Request) =>
    new URL(request.url()).pathname === "/api/attachment.preview";
  await chooseAttachmentAction(row, "Try preview", "Enter");
  await expect(row.getByRole("status")).toHaveText("Page 1 of 1");
  await expect(close).toBeFocused();

  const repeated = page.waitForRequest(isPreviewRequest, { timeout: 1500 }).then(
    () => true,
    (error: unknown) => {
      if (error instanceof errors.TimeoutError) {
        return false;
      }
      throw error;
    },
  );
  await page.keyboard.down("Enter");
  try {
    await page.keyboard.down("Enter");
    await page.keyboard.down("Enter");
  } finally {
    await page.keyboard.up("Enter");
  }
  expect(await repeated).toBe(false);
  await expect(frame).toHaveCount(0);
  await expect(preview).toBeFocused();

  const separate = page.waitForRequest(isPreviewRequest);
  await chooseAttachmentAction(row, "Try preview", "Enter");
  await separate;
  await expect(row.getByRole("status")).toHaveText("Page 1 of 1");
  await expect(close).toBeFocused();
});

test("reviews private files, displays native previews and withdraws disclosure @engine", async ({
  page,
}) => {
  test.setTimeout(90_000);
  await openAuthenticated(page);
  await openCase(page, `ATTACH-WEB-${randomUUID().slice(0, 8)}`);
  const attachments = page.getByRole("region", { name: "Attachments", exact: true });
  await expect(page.getByRole("link", { name: "Attachments", exact: true })).toHaveCount(0);
  const portable = "private raster 01.png";
  const original = await upload(
    page,
    attachments,
    "private  raster 01.png",
    portable,
    "image/png",
    png,
  );
  const raster = await previewImage(original.row, portable);
  const close = original.row.getByRole("button", { name: "Close", exact: true });
  await expect(close).toBeFocused();
  await close.press("Enter");
  await expect(raster.img).toHaveCount(0);
  await expect(raster.preview).toBeFocused();
  await download(page, original.row, portable, png);

  const photograph = await upload(page, attachments, "photo.jpg", "photo.jpg", "image/jpeg", jpeg);
  await previewImage(photograph.row, "photo.jpg");
  await photograph.row.getByRole("button", { name: "Close", exact: true }).click();

  const ordinary = await upload(
    page,
    attachments,
    "evidence.bin",
    "evidence.bin",
    "application/octet-stream",
    evidence,
  );
  await attachmentMenu(ordinary.row).click();
  await expect(attachmentMenuItem(ordinary.row, "Try preview")).toHaveCount(0);
  await page.keyboard.press("Escape");
  await download(page, ordinary.row, "evidence.bin", evidence);
  const opaqueBytes = Buffer.from("Opaque evidence with a PNG suffix.");
  const opaque = await upload(
    page,
    attachments,
    "mislabeled.png",
    "mislabeled.png",
    "image/png",
    opaqueBytes,
  );
  await attachmentMenu(opaque.row).click();
  await expect(attachmentMenuItem(opaque.row, "Try preview")).toHaveCount(0);
  await page.keyboard.press("Escape");
  await download(page, opaque.row, "mislabeled.png", opaqueBytes);

  await chooseAttachmentAction(original.row, "Try preview");
  await expect(raster.img).toBeVisible();
  await chooseAttachmentAction(original.row, "Withdraw attachment");
  await expect(page.getByRole("dialog")).toContainText("storage limits");
  await confirm(page, "/api/operation.execute");
  await expect(raster.img).toHaveCount(0);
  await expect(attachments).not.toContainText(portable);
  const { operationId, access } = original.receipt;
  const old = await workRequest(page, "operation.get", { operationId }, access);
  expect(old.outcome.kind).toBe("ACCEPTED");
  expect(JSON.stringify(old)).not.toContain(portable);
  await expect(page.locator(".case-timeline-panel")).not.toContainText(portable);
  await page.setViewportSize({ width: 320, height: 900 });
  await expect(
    attachments.getByRole("button", { name: "Choose a file", exact: true }),
  ).toBeVisible();
  await noHorizontalOverflow(page, "narrow");
});

test("phone activity tabs put overflow in a visible More views menu", async ({ page }) => {
  await openAuthenticated(page);
  const { caseReference } = await openCase(page, `PHONE-VIEWS-${randomUUID().slice(0, 8)}`);
  const activity = page.locator(".case-timeline-panel");
  const tabs = activity.getByRole("tab");
  await expect(tabs).not.toHaveCount(0);
  const desktopCount = await tabs.count();
  const names = await tabs.allTextContents();
  await page.setViewportSize({ width: 390, height: 844 });
  const more = activity.getByRole("button", { name: "More views", exact: true });
  await expect(more).toBeVisible();
  await more.scrollIntoViewIfNeeded();
  await expect(more).toBeInViewport();
  await expect.poll(() => tabs.count()).toBeLessThan(desktopCount);
  const visible = new Set((await tabs.allTextContents()).map((value) => value.trim()));
  const hidden = names.find((value) => !visible.has(value.trim()))!.trim();
  await more.click();
  await page.getByRole("menuitem", { name: hidden, exact: true }).click();
  await expect(activity.getByRole("tab", { name: hidden, selected: true })).toBeVisible();
  expect(
    await activity.locator(".view-tabs-bar").evaluate((bar) => bar.scrollWidth),
  ).toBeLessThanOrEqual(
    await activity.locator(".view-tabs-bar").evaluate((bar) => bar.clientWidth),
  );

  await page.goto("/cases");
  const caseRow = page.getByRole("row").filter({ hasText: caseReference });
  const placeholder = caseRow.locator("[data-unrecorded]").first();
  await expect(placeholder).toHaveCount(1);
  await expect(placeholder).toBeHidden();
});

test("same-name attachments require visible IDs and distinct actions at desktop and narrow widths", async ({
  page,
}) => {
  test.setTimeout(90_000);
  const desktop = { width: 1280, height: 900 };
  const narrow = { width: 390, height: 844 };
  await page.setViewportSize(desktop);
  await openAuthenticated(page);
  await openCase(page, `ATTACH-SAME-NAME-${randomUUID().slice(0, 8)}`);
  const panel = documentPanel(page);
  const files = [
    {
      bytes: Buffer.from(
        "iVBORw0KGgoAAAANSUhEUgAAAAMAAAACCAIAAAASFvFNAAAAEElEQVR4nGM4oNAAQQxwFgBUFAhBAthTxgAAAABJRU5ErkJggg==",
        "base64",
      ),
      digest: "549589e4a2db4b28585f4196e2bb561f8f440f7bf72599e1e8202dfc63374d19",
    },
    {
      bytes: Buffer.from(
        "iVBORw0KGgoAAAANSUhEUgAAAAMAAAACCAIAAAASFvFNAAAAEElEQVR4nGNgt7kMQQxwFgA8dAaFrLvEcQAAAABJRU5ErkJggg==",
        "base64",
      ),
      digest: "5e0cc84ef3452a965bc454ba3d186d277290b3dd7eae5ad043a7217687b7c51e",
    },
  ];
  const ids: string[] = [];
  for (const { bytes } of files) {
    ids.push(await addListedAttachment(page, panel, "collision.png", "image/png", bytes));
  }
  const rows = ids.map((id) => panel.locator(".data-table tbody").filter({ hasText: id }));
  expect(files[0]!.bytes.length).toBe(files[1]!.bytes.length);
  expect(files[0]!.bytes.equals(files[1]!.bytes)).toBe(false);

  const expectDiscriminators = async () => {
    for (const [index, id] of ids.entries()) {
      const row = rows[index]!;
      const visibleId = row.getByText(id, { exact: true }).filter({ visible: true });
      await expect(visibleId.first()).toBeVisible();
      await expect(
        row.getByRole("button", { name: new RegExp(`^Actions for.*${id}`, "u") }),
      ).toBeVisible();
    }
  };
  await expectDiscriminators();

  let transfers = 0;
  let saves = 0;
  page.on("request", (request) => {
    if (/\/api\/attachment\.(?:download|preview)$/u.test(request.url())) {
      transfers++;
    }
  });
  page.on("download", () => {
    saves++;
  });
  const listPath = "**/api/case.attachments";
  await page.route(listPath, async (route) => {
    const response = await route.fetch({ maxRedirects: 0 });
    const reply = (await response.json()) as ResponseFor<"case.attachments", "HUMAN">;
    if (reply.outcome.kind !== "SUCCEEDED") {
      throw new Error("Expected an authorized attachment list.");
    }
    const { document } = reply.outcome;
    const regions = document.screen.regions.map((region) => {
      if (region.role !== "ATTACHMENTS" || region.content.kind !== "TABLE") {
        return region;
      }
      const { columns, rows: returned } = region.content;
      const identity = columns.findIndex(({ key }) => key === "attachmentId");
      expect(identity).toBeGreaterThanOrEqual(0);
      expect(returned.map(({ key }) => key).toSorted()).toEqual(ids.toSorted());
      const omitIdentity = (_: unknown, index: number) => index !== identity;
      const withoutIdentityCell = (row: (typeof returned)[number]) => ({
        ...row,
        values: row.values.filter(omitIdentity),
      });
      return {
        ...region,
        content: {
          ...region.content,
          columns: columns.filter(omitIdentity),
          rows: returned.map(withoutIdentityCell),
        },
      };
    });
    await route.fulfill({
      response,
      json: {
        ...reply,
        outcome: {
          ...reply.outcome,
          document: { ...document, screen: { ...document.screen, regions } },
        },
      },
    });
  });

  await page.reload();
  for (const viewport of [desktop, narrow]) {
    await page.setViewportSize(viewport);
    await expect(panel.getByRole("alert")).toBeVisible();
    await expect(attachmentMenu(panel)).toHaveCount(0);
  }
  expect(transfers).toBe(0);
  expect(saves).toBe(0);
  await page.unroute(listPath);

  await page.setViewportSize(desktop);
  await page.reload();
  await expectDiscriminators();
  await page.setViewportSize(narrow);
  await expectDiscriminators();

  for (const [index, id] of ids.entries()) {
    const row = rows[index]!;
    await expect(row).toBeVisible();
    await chooseAttachmentAction(row, "View details");
    const dialog = page.getByRole("dialog");
    await expect(dialog).toContainText(id);
    await expect(dialog.getByRole("button", { name: "Copy Attachment ID" })).toBeVisible();
    await dialog.getByRole("button", { name: "Close", exact: true }).click();
    const delivery = page.waitForEvent("download");
    await chooseAttachmentAction(row, "Download");
    const file = await delivery;
    expect(file.suggestedFilename()).toBe("collision.png");
    expect(
      createHash("sha256")
        .update(await readFile(await file.path()))
        .digest("hex"),
    ).toBe(files[index]!.digest);
  }
  expect(transfers).toBe(files.length);
  expect(saves).toBe(files.length);
  await noHorizontalOverflow(page, "narrow");
  await chooseAttachmentAction(rows[0]!, "Withdraw attachment");
  await expect(page.getByRole("dialog")).toContainText(ids[0]!);
  await confirm(page, "/api/operation.execute");
  const remaining = panel.locator(".data-table tbody").filter({ hasText: "collision.png" });
  await expect(remaining).toHaveCount(1);
  await download(page, remaining, "collision.png", files[1]!.bytes);
});

test("settles an upload cancelled after commit with an identity-only recovery record", async ({
  page,
}) => {
  await openAuthenticated(page);
  await openCase(page, `ATTACH-RECOVER-${randomUUID().slice(0, 8)}`);
  const panel = page.getByRole("region", { name: "Attachments", exact: true });
  await panel.locator('input[type="file"]').setInputFiles({
    name: "recovery canary.bin",
    mimeType: "application/octet-stream",
    buffer: Buffer.from("exact original"),
  });
  const consent = page.getByRole("dialog").locator("button[data-confirm-operation]");
  await expect(consent).toBeEnabled();

  let operationId: string | null = null;
  let sends = 0;
  const accepted = Promise.withResolvers<void>();
  const releaseReply = Promise.withResolvers<void>();
  await page.route("**/api/attachment.upload", async (route) => {
    sends += 1;
    const pending = await recoveryRecords(page);
    expect(pending).toHaveLength(1);
    expect(pending[0]).toMatchObject({ format: 1, act: "attachment.add", subject: "ATTACHMENT" });
    const record = pending[0]!;
    expect(Object.keys(record).sort()).toEqual([
      "act",
      "actorId",
      "attemptId",
      "format",
      "installationId",
      "operationId",
      "serviceOrigin",
      "subject",
    ]);
    const committed = await route.fetch({ maxRedirects: 0 });
    const reply = (await committed.json()) as ResponseFor<"operation.execute", "HUMAN">;
    expect(reply.outcome.kind).toBe("ACCEPTED");
    expect(reply.operationId).toBe(record["operationId"]);
    ({ operationId } = reply);
    accepted.resolve();
    await releaseReply.promise;
    await route.abort("connectionfailed").catch(() => undefined);
  });
  const observed = page.waitForResponse(async (response) => {
    if (
      operationId === null ||
      !response.url().endsWith("/api/operation.get") ||
      response.status() !== 200
    ) {
      return false;
    }
    const reply = (await response.json()) as ResponseFor<"operation.get", "HUMAN">;
    return reply.operationId === operationId && reply.outcome.kind === "ACCEPTED";
  });
  await consent.click();
  try {
    await accepted.promise;
    const cancel = page.getByRole("dialog").getByRole("button", { name: "Cancel transfer" });
    await cancel.click();
  } finally {
    releaseReply.resolve();
  }
  await observed;
  await expect.poll(() => recoveryRecords(page)).toEqual([]);
  await expect(panel.locator(".data-table tbody")).toHaveCount(1);
  await expect(panel).toContainText("recovery canary.bin");
  expect(sends).toBe(1);
});

test("a rejected session masks the previously disclosed attachments", async ({ page }) => {
  await openAuthenticated(page);
  await openCase(page, `ATTACH-SESSION-${randomUUID().slice(0, 8)}`);
  const panel = page.getByRole("region", { name: "Attachments", exact: true });
  const name = "session-canary.png";
  const { row } = await upload(page, panel, name, name, "image/png", png);
  const release = await loseSessionBefore(page, "/api/attachment.download");
  // The page goes by the status and drops the body, so it is read on its way there.
  const refusal = Promise.withResolvers<Readonly<{ status: number; body: unknown }>>();
  await page.route("**/api/attachment.download", async (route) => {
    const response = await route.fetch();
    refusal.resolve({ status: response.status(), body: await response.json() });
    await route.fulfill({ response });
  });
  await chooseAttachmentAction(row, "Download");
  expect(await refusal.promise).toMatchObject({
    status: 401,
    body: { hostFailure: { code: "SESSION_REJECTED" } },
  });
  release();
  await expect(row).toHaveCount(0);
  await expect(page.getByRole("heading", { name: "Your session ended" })).toBeVisible();
});

test("a large upload after the session ended asks for a new sign-in and leaves nothing unconfirmed @engine", async ({
  page,
}) => {
  await openAuthenticated(page);
  await openCase(page, `ATTACH-ENDED-${randomUUID().slice(0, 8)}`);
  const panel = page.getByRole("region", { name: "Attachments", exact: true });
  const pick = panel.locator('input[type="file"]');
  await expect(pick).toBeEnabled();
  const buffer = Buffer.alloc(26_214_400, 7);
  await pick.setInputFiles({ name: "large.bin", mimeType: "application/octet-stream", buffer });
  const consent = page.getByRole("dialog").locator("button[data-confirm-operation]");
  await expect(consent).toBeEnabled();
  const release = await loseSessionBefore(page, "/api/attachment.upload");
  const refusal = page.waitForResponse(
    (response) => new URL(response.url()).pathname === "/api/attachment.upload",
  );
  await consent.click();
  const response = await refusal;
  expect(response.status()).toBe(401);
  release();
  await expect(page.getByRole("heading", { name: "Your session ended" })).toBeVisible();
  await expect(page.getByRole("link", { name: "Sign in", exact: true })).toBeVisible();
  await expect.poll(() => recoveryRecords(page)).toEqual([]);
  await expect(page.getByText(/unconfirmed/iu)).toHaveCount(0);
});

const holdPreviewDigest = async (page: Page) => {
  await page.evaluate(() => {
    const digest = crypto.subtle.digest.bind(crypto.subtle);
    const released = new Promise<void>((resolve) => {
      document.addEventListener(
        "attachment-test-release-digest",
        () => {
          resolve();
        },
        { once: true },
      );
    });
    crypto.subtle.digest = async (algorithm, bytes) => {
      const hash = await digest(algorithm, bytes);
      document.documentElement.dataset["attachmentDigest"] = "held";
      await released;
      document.documentElement.dataset["attachmentDigest"] = "released";
      return hash;
    };
  });
};

test("drops a preview verified after observing withdrawal in another tab", async ({ page }) => {
  test.setTimeout(90_000);
  await openAuthenticated(page);
  await openCase(page, `ATTACH-LATE-${randomUUID().slice(0, 8)}`);
  const panel = page.getByRole("region", { name: "Attachments", exact: true });
  const name = "delayed-preview.png";
  const { row } = await upload(page, panel, name, name, "image/png", png);
  await holdPreviewDigest(page);
  await chooseAttachmentAction(row, "Try preview");
  const html = page.locator("html");
  await expect(html).toHaveAttribute("data-attachment-digest", "held");

  const withdrawal = await page.context().newPage();
  await withdrawal.goto(page.url());
  const withdrawalRow = withdrawal.locator(".data-table tbody").filter({ hasText: name });
  await chooseAttachmentAction(withdrawalRow, "Withdraw attachment");
  await confirm(withdrawal, "/api/operation.execute");
  await expect(withdrawalRow).toHaveCount(0);

  const timeline = page.locator(".case-timeline-panel");
  await timeline.getByRole("tab", { name: "Attachments", exact: true }).click();
  await expect(row).toHaveCount(0);
  await page.evaluate(() => {
    document.dispatchEvent(new Event("attachment-test-release-digest"));
  });
  await expect(html).toHaveAttribute("data-attachment-digest", "released");
  await expect(panel.getByRole("img", { name })).toHaveCount(0);
});

test("withdrawal closes a pending PDF frame and discards its queued page reply @engine", async ({
  page,
  browser,
  baseURL,
}) => {
  test.setTimeout(160_000);
  if (baseURL === undefined) {
    throw new Error("Expected the published workspace origin.");
  }
  const independent = await browser.newContext({
    baseURL,
    ignoreHTTPSErrors: true,
    storageState: { cookies: [], origins: [] },
  });
  const withdrawal = await independent.newPage();
  await seedSignedOut(withdrawal);
  await withdrawal.goto("/", { waitUntil: "commit" });
  await login(withdrawal);
  await page.addInitScript(() => {
    if (window !== window.top) {
      return;
    }
    const channels = window.MessageChannel;
    const descriptor = Object.getOwnPropertyDescriptor(MessagePort.prototype, "onmessage")!;
    window.MessageChannel = class extends channels {
      constructor() {
        super();
        const { port1 } = this;
        Object.defineProperty(port1, "onmessage", {
          get(): unknown {
            return descriptor.get?.call(port1);
          },
          set(handler: ((event: MessageEvent<unknown>) => void) | null) {
            if (handler === null) {
              descriptor.set?.call(port1, null);
              return;
            }
            descriptor.set?.call(port1, (event: MessageEvent<unknown>) => {
              const { data } = event;
              if (
                typeof data !== "object" ||
                data === null ||
                !("page" in data) ||
                data.page !== 2 ||
                !("requestId" in data) ||
                data.requestId !== 2 ||
                !("pageCount" in data) ||
                data.pageCount !== 2
              ) {
                handler.call(port1, event);
                return;
              }
              document.documentElement.dataset["pdfReply"] = "held";
              document.addEventListener(
                "release-pdf-reply",
                () => {
                  // The real ACK was queued in the parent while the viewer was alive.
                  const clear = window.clearTimeout;
                  let cleared = false;
                  window.clearTimeout = (timeout) => {
                    cleared = true;
                    clear(timeout);
                  };
                  try {
                    handler.call(port1, event);
                  } finally {
                    window.clearTimeout = clear;
                  }
                  document.documentElement.dataset["pdfReply"] = cleared ? "admitted" : "ignored";
                },
                { once: true },
              );
            });
          },
        });
      }
    };
  });
  await openAuthenticated(page);
  await openCase(page, `ATTACH-PDF-LATE-${randomUUID().slice(0, 8)}`);
  const panel = documentPanel(page);
  const { row } = await upload(
    page,
    panel,
    pdfName,
    pdfName,
    "application/pdf",
    syntheticPdf([redPage, bluePage]),
  );
  const controls = await previewDocument(row);
  await expect(controls.status).toHaveText("Page 1 of 2");
  await row.getByRole("button", { name: "Next page", exact: true }).click();
  const html = page.locator("html");
  await expect(html).toHaveAttribute("data-pdf-reply", "held");
  await expect(controls.status).toHaveText("Page 1 of 2");
  await expect(controls.iframe).toBeVisible();

  await withdrawal.goto(page.url());
  const withdrawalRow = withdrawal.locator(".data-table tbody").filter({ hasText: pdfName });
  await chooseAttachmentAction(withdrawalRow, "Withdraw attachment");
  await confirm(withdrawal, "/api/operation.execute");
  await independent.close();
  await page.bringToFront();
  await page.evaluate(() => {
    window.dispatchEvent(new PageTransitionEvent("pagehide", { persisted: true }));
    window.dispatchEvent(new PageTransitionEvent("pageshow", { persisted: true }));
  });
  await expect(panel.locator("iframe")).toHaveCount(0);
  await expect(row).toHaveCount(0);
  await page.evaluate(() => {
    document.dispatchEvent(new Event("release-pdf-reply"));
  });
  await expect(html).toHaveAttribute("data-pdf-reply", "ignored");
  await expect(panel.locator("iframe")).toHaveCount(0);
});

test("masks the case workspace when an admitted attachment list rejects the session @engine", async ({
  page,
}) => {
  await openAuthenticated(page);
  await openCase(page, `ATTACH-LIST-${randomUUID().slice(0, 8)}`);
  const entered = Promise.withResolvers<void>();
  const release = Promise.withResolvers<void>();
  let releaseOthers: (() => void) | null = null;
  const upstream = Promise.withResolvers<unknown>();
  await page.route("**/api/case.attachments", async (route) => {
    entered.resolve();
    await release.promise;
    const headers = await route.request().allHeaders();
    headers["cookie"] = (headers["cookie"] ?? "")
      .split(";")
      .filter((cookie) => !cookie.trim().startsWith("__Host-ClaimGrindSession="))
      .join(";");
    const response = await route.fetch({ headers, maxRedirects: 0 });
    const envelope: unknown = await response.json();
    upstream.resolve(envelope);
    await route.fulfill({ response });
  });
  const attempt = page.waitForResponse(
    (response) => new URL(response.url()).pathname === "/api/case.attachments",
  );
  const facts = page.locator(".case-workspace .entries-view [data-entry='policyNumber']");
  await page.reload({ waitUntil: "domcontentloaded" });
  await entered.promise;
  try {
    await expect(facts).toBeVisible();
    releaseOthers = await loseSessionBefore(page, "/api/case.attachments");
  } finally {
    release.resolve();
  }
  const refusal = await attempt;
  expect(refusal.status()).toBe(401);
  releaseOthers?.();
  expect(await upstream.promise).toMatchObject({ hostFailure: { code: "SESSION_REJECTED" } });
  await expect(facts).toHaveCount(0);
  await expect(page.getByRole("heading", { name: "Your session ended" })).toBeVisible();
});

const expectWithdrawalObservation = async (
  page: Page,
  operationId: string,
  access: ReturnType<typeof observedAccess>,
) => {
  const { status, payload } = await browserRequest(page, "/api/operation.get", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      "ClaimGrind-Representation": "HUMAN",
      "ClaimGrind-Installation": access.installationId,
      "X-ClaimGrind-Antiforgery": access.token,
    },
    body: JSON.stringify({ operationId }),
  });
  expect(status).toBe(200);
  const recovered = payload as ResponseFor<"operation.get", "HUMAN">;
  if (recovered.outcome.kind !== "ACCEPTED") {
    throw new Error("Expected the recorded withdrawal.");
  }
  const details = recovered.outcome.document.screen.regions.flatMap(({ content }) =>
    content.kind === "ENTRIES" ? content.entries : [],
  );
  const sequence = details.find((entry) => entry.key === "sequence")?.value;
  expect(sequence?.kind).toBe("IDENTIFIER");
  expect(recovered.outcome.document.attachmentObservation?.sequence).toBe(
    Number(sequence?.kind === "IDENTIFIER" ? sequence.value : NaN),
  );
};

test("confirmed withdrawal stays hidden through a list fault and a delayed timeline", async ({
  page,
}) => {
  await openAuthenticated(page);
  await openCase(page, `ATTACH-WITHDRAW-FAULT-${randomUUID().slice(0, 8)}`);
  const panel = page.getByRole("region", { name: "Attachments", exact: true });
  const name = "withdrawal_fault_canary.png";
  const { row, receipt } = await upload(page, panel, name, name, "image/png", png);
  const { img } = await previewImage(row, name);
  const history = page.locator(".case-timeline-panel");
  await history.getByRole("button", { name: "View details", exact: true }).first().click();
  const details = page.getByRole("dialog", { name: "View details", exact: true });
  await expect(details).toContainText(name);
  await details.getByRole("button", { name: "Close", exact: true }).first().click();
  await chooseAttachmentAction(row, "Withdraw attachment");
  await expect(page.getByRole("dialog").locator("button[data-confirm-operation]")).toBeEnabled();
  const timeline = Promise.withResolvers<void>();
  await page.route("**/api/case.timeline", async (route) => {
    await timeline.promise;
    await route.continue();
  });
  await page.route("**/api/case.attachments", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      headers: { "ClaimGrind-Installation": receipt.access.installationId },
      json: {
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
  });
  const fault = page.waitForResponse(
    (response) => new URL(response.url()).pathname === "/api/case.attachments",
  );
  try {
    const withdrawal = await confirm(page, "/api/operation.execute");
    expect(await (await fault).json()).toMatchObject({
      outcome: { fault: { code: "CORE_STORE_UNAVAILABLE" } },
    });
    await expect(panel.getByRole("alert")).toBeVisible();
    await expect(row).toHaveCount(0);
    await expect(img).toHaveCount(0);
    await expect(attachmentMenu(panel)).toHaveCount(0);
    await expect(
      panel.getByRole("button", { name: "Withdraw attachment", exact: true }),
    ).toHaveCount(0);
    await expect(history).not.toContainText(name);

    await expectWithdrawalObservation(page, withdrawal.operationId, receipt.access);
  } finally {
    timeline.resolve();
  }
});

test("cancel while the upload journal publishes prevents dispatch and allows a separate retry @engine", async ({
  page,
}) => {
  await openAuthenticated(page);
  const { operationId: caseId } = await openCase(page, `ATTACH-CANCEL-${randomUUID().slice(0, 8)}`);
  const panel = documentPanel(page);
  const pick = panel.locator('input[type="file"]');
  const input = { name: "cancelled.bin", mimeType: "application/octet-stream", buffer: evidence };
  await pick.setInputFiles(input);

  await page.evaluate(() => {
    const descriptor = Object.getOwnPropertyDescriptor(IDBObjectStore.prototype, "add");
    const originalAdd = descriptor?.value as IDBObjectStore["add"] | undefined;
    if (originalAdd === undefined) {
      throw new Error("IndexedDB insertion is unavailable.");
    }

    IDBObjectStore.prototype.add = function add(
      this: IDBObjectStore,
      record: unknown,
      key?: IDBValidKey,
    ) {
      const request = originalAdd.call(this, record, key);
      if (
        this.name !== "attempts" ||
        typeof record !== "object" ||
        record === null ||
        !("act" in record) ||
        record.act !== "attachment.add"
      ) {
        return request;
      }

      IDBObjectStore.prototype.add = originalAdd;
      const { transaction } = this;
      const complete = transaction.oncomplete;
      if (complete === null) {
        throw new Error("The upload journal transaction has no completion handler.");
      }
      transaction.oncomplete = (event) => {
        document.documentElement.dataset["uploadJournal"] = "held";
        document.addEventListener(
          "release-upload-journal",
          () => {
            complete.call(transaction, event);
          },
          {
            once: true,
          },
        );
      };
      return request;
    };
  });

  let sends = 0;
  page.on("request", (request) => {
    if (request.url().endsWith("/api/attachment.upload")) {
      sends++;
    }
  });
  const dialog = page.getByRole("dialog");
  await dialog.locator("button[data-confirm-operation]").click();
  await expect(page.locator("html")).toHaveAttribute("data-upload-journal", "held");
  const journal = await recoveryRecords(page);
  expect(journal).toHaveLength(1);
  const unsent = journal[0]!;
  expect(unsent["act"]).toBe("attachment.add");
  expect(sends).toBe(0);
  const cancel = dialog.getByRole("button", { name: "Cancel transfer" });
  await cancel.focus();
  await page.keyboard.press("Enter");
  await expect(
    dialog.getByRole("status").filter({ hasText: "Cancelling the transfer." }),
  ).toBeVisible();
  await page.evaluate(() => {
    document.dispatchEvent(new Event("release-upload-journal"));
  });
  await expect.poll(() => recoveryRecords(page)).toEqual([]);
  expect(sends).toBe(0);
  expect(
    (await workRequest(page, "operation.get", { operationId: String(unsent["operationId"]) }))
      .outcome.kind,
  ).not.toBe("ACCEPTED");
  await expect(panel).not.toContainText(input.name);

  await dialog.getByRole("button", { name: "Review changes", exact: true }).click();
  const receipt = await confirm(page, "/api/attachment.upload");
  expect(receipt.operationId).not.toBe(unsent["operationId"]);
  expect(sends).toBe(1);
  const listing = await workRequest(page, "case.attachments", { target: { kind: "ID", caseId } });
  expect(listing.outcome.kind).toBe("SUCCEEDED");
  await expect(panel).toContainText(input.name);
});

test("cancels a download before verified browser handoff and accepts the next download @engine", async ({
  page,
}) => {
  await openAuthenticated(page);
  await openCase(page, `ATTACH-CANCEL-READ-${randomUUID().slice(0, 8)}`);
  const panel = documentPanel(page);
  const { row } = await upload(
    page,
    panel,
    "cancel-read.txt",
    "cancel-read.txt",
    "text/plain",
    evidence,
  );
  const held = Promise.withResolvers<void>();
  const sent = Promise.withResolvers<void>();
  await page.route(
    "**/api/attachment.download",
    async (route) => {
      sent.resolve();
      await held.promise;
      await route.abort().catch(() => undefined);
    },
    { times: 1 },
  );
  const action = attachmentMenu(row);
  let saves = 0;
  page.on("download", () => {
    saves++;
  });
  await chooseAttachmentAction(row, "Download");
  await sent.promise;
  const cancel = panel.getByRole("button", { name: "Cancel transfer" });
  await cancel.focus();
  await page.keyboard.press("Enter");
  held.resolve();
  await expect(action).toBeFocused();
  expect(saves).toBe(0);
  await download(page, row, "cancel-read.txt", evidence);
  expect(saves).toBe(1);
});

test("withholds same-name same-size substituted bytes with a self-consistent digest", async ({
  page,
}) => {
  await openAuthenticated(page);
  await openCase(page, `ATTACH-SUBSTITUTE-${randomUUID().slice(0, 8)}`);
  const panel = documentPanel(page);
  const { row } = await upload(
    page,
    panel,
    "bound.txt",
    "bound.txt",
    "text/plain",
    Buffer.from("abc"),
  );
  const substitute = Buffer.from("xyz");
  let saves = 0;
  page.on("download", () => {
    saves++;
  });
  await page.route(
    "**/api/attachment.download",
    async (route) => {
      const actual = await route.fetch({ maxRedirects: 0 });
      expect((await actual.body()).toString()).toBe("abc");
      await route.fulfill({
        response: actual,
        headers: {
          ...actual.headers(),
          "content-digest": `sha-256=:${createHash("sha256").update(substitute).digest("base64")}:`,
        },
        body: substitute,
      });
    },
    { times: 1 },
  );
  await chooseAttachmentAction(row, "Download");
  await expect(panel.getByRole("alert")).toBeVisible();
  expect(saves).toBe(0);
  await download(page, row, "bound.txt", Buffer.from("abc"));
  expect(saves).toBe(1);
});

test("cancels capture before review and discards a late file read @engine", async ({ page }) => {
  await openAuthenticated(page);
  await openCase(page, `ATTACH-STOP-CAPTURE-${randomUUID().slice(0, 8)}`);
  const panel = documentPanel(page);
  const pick = panel.locator('input[type="file"]');
  await page.evaluate(() => {
    const base = Object.getOwnPropertyDescriptor(Blob.prototype, "arrayBuffer")?.value as
      ((this: Blob) => Promise<ArrayBuffer>) | undefined;
    if (base === undefined) {
      throw new Error("Blob byte reader is unavailable.");
    }
    File.prototype.arrayBuffer = async function arrayBuffer(this: File) {
      if (this.name === "capture-retried.txt") {
        document.documentElement.dataset["replacementCapture"] = "started";
      }
      const bytes = await base.call(this);
      if (this.name === "capture-cancelled.txt") {
        document.documentElement.dataset["attachmentCapture"] = "held";
        await new Promise<void>((resolve) => {
          document.addEventListener(
            "release-attachment-capture",
            () => {
              resolve();
            },
            { once: true },
          );
        });
        document.documentElement.dataset["attachmentCapture"] = "released";
      }
      return bytes;
    };
  });
  let sends = 0;
  page.on("request", (request) => {
    if (request.url().endsWith("/api/attachment.upload")) {
      sends++;
    }
  });
  await pick.setInputFiles({
    name: "capture-cancelled.txt",
    mimeType: "text/plain",
    buffer: evidence,
  });
  await expect(page.locator("html")).toHaveAttribute("data-attachment-capture", "held");
  await panel.getByRole("button", { name: "Cancel transfer" }).click();
  await expect(
    panel.getByRole("status").filter({ hasText: "Cancelling the transfer." }),
  ).toBeVisible();
  await expect(panel.getByRole("button", { name: "Choose a file" })).toHaveAttribute(
    "aria-disabled",
    "true",
  );
  await pick.setInputFiles({
    name: "capture-retried.txt",
    mimeType: "text/plain",
    buffer: evidence,
  });
  await expect(page.locator("html")).not.toHaveAttribute("data-replacement-capture");
  await expect(panel).not.toContainText("The selected file could not be read.");
  expect(sends).toBe(0);
  await page.evaluate(() => {
    document.dispatchEvent(new Event("release-attachment-capture"));
  });
  await expect(page.locator("html")).toHaveAttribute("data-attachment-capture", "released");
  await expect(page.getByRole("dialog")).toHaveCount(0);
  expect(await recoveryRecords(page)).toEqual([]);
  expect(sends).toBe(0);
  await upload(page, panel, "capture-retried.txt", "capture-retried.txt", "text/plain", evidence);
  expect(sends).toBe(1);
});

test("rejects a valid control moved to the wrong same-name row", async ({ page }) => {
  await openAuthenticated(page);
  await openCase(page, `ATTACH-ROW-SWAP-${randomUUID().slice(0, 8)}`);
  const panel = documentPanel(page);
  const first = await addListedAttachment(
    page,
    panel,
    "same.txt",
    "text/plain",
    Buffer.from("aaa"),
  );
  const second = await addListedAttachment(
    page,
    panel,
    "same.txt",
    "text/plain",
    Buffer.from("bbb"),
  );
  const firstRow = panel.locator(".data-table tbody").filter({ hasText: first });
  await expect(attachmentMenu(firstRow)).toBeVisible();
  let sends = 0;
  let saves = 0;
  page.on("request", (request) => {
    if (request.url().endsWith("/api/attachment.download")) {
      sends++;
    }
  });
  page.on("download", () => {
    saves++;
  });

  const swapped = Promise.withResolvers<void>();
  await page.route("**/api/case.attachments", async (route) => {
    const response = await route.fetch({ maxRedirects: 0 });
    const payload = (await response.json()) as ResponseFor<"case.attachments", "HUMAN">;
    if (payload.outcome.kind !== "SUCCEEDED") {
      throw new Error("Expected an authorized attachment list.");
    }
    const { document } = payload.outcome;
    const regions = document.screen.regions.map((region) => {
      if (region.role !== "ATTACHMENTS" || region.content.kind !== "TABLE") {
        return region;
      }
      const other = region.content.rows.find(({ key }) => key === second);
      expect(other?.transfers?.length).toBe(1);
      const rows = region.content.rows.map((row) =>
        row.key === first ? { ...row, transfers: other?.transfers } : row,
      );
      return { ...region, content: { ...region.content, rows } };
    });
    await route.fulfill({
      response,
      json: {
        ...payload,
        outcome: {
          ...payload.outcome,
          document: {
            ...document,
            screen: { ...document.screen, regions },
          },
        },
      },
    });
    swapped.resolve();
  });
  await page.evaluate(() => {
    window.dispatchEvent(new Event("focus"));
  });
  await swapped.promise;
  await expect(panel.getByRole("alert")).toBeVisible();
  await expect(attachmentMenu(panel)).toHaveCount(0);
  expect(sends).toBe(0);
  expect(saves).toBe(0);
});

for (const change of ["preview label on Download", "missing Download"] as const) {
  test(`rejects ${change} and recovers byte-exact download after a fresh list`, async ({
    page,
  }) => {
    test.setTimeout(60_000);
    await openAuthenticated(page);
    await openCase(page, `ATTACH-READ-CONTROLS-${randomUUID().slice(0, 8)}`);
    const panel = documentPanel(page);
    const mislabeled = change === "preview label on Download";
    const name = mislabeled ? "explicit-download.txt" : "unrenderable.pdf";
    const bytes = Buffer.from(
      mislabeled ? "Synthetic download" : "%PDF-1.7\nSynthetic broken PDF\n",
    );
    await upload(page, panel, name, name, mislabeled ? "text/plain" : "application/pdf", bytes);
    let transfers = 0;
    let saves = 0;
    page.on("request", (request) => {
      if (/\/api\/attachment\.(?:download|preview)$/u.test(request.url())) {
        transfers++;
      }
    });
    page.on("download", () => {
      saves++;
    });

    const listPath = "**/api/case.attachments";
    await page.route(listPath, async (route) => {
      const response = await route.fetch({ maxRedirects: 0 });
      const payload = (await response.json()) as ResponseFor<"case.attachments", "HUMAN">;
      if (payload.outcome.kind !== "SUCCEEDED") {
        throw new Error("Expected an authorized attachment list.");
      }
      const { document } = payload.outcome;
      const regions = document.screen.regions.map((region) => {
        if (region.role !== "ATTACHMENTS" || region.content.kind !== "TABLE") {
          return region;
        }
        const rows = region.content.rows.map((row) => {
          const controls = row.transfers ?? [];
          expect(controls.map(({ kind }) => kind)).toEqual(
            mislabeled ? ["DOWNLOAD"] : ["DOWNLOAD", "PREVIEW"],
          );
          const offered = mislabeled
            ? controls.map((read) => ({ ...read, labelId: "endpoint.attachment.preview.label" }))
            : controls.filter(({ kind }) => kind === "PREVIEW");
          return { ...row, transfers: offered };
        });
        return { ...region, content: { ...region.content, rows } };
      });
      await route.fulfill({
        response,
        json: {
          ...payload,
          outcome: {
            ...payload.outcome,
            document: { ...document, screen: { ...document.screen, regions } },
          },
        },
      });
    });

    await page.reload();
    await expect(panel.getByRole("alert")).toBeVisible();
    await expect(attachmentMenu(panel)).toHaveCount(0);
    expect(transfers).toBe(0);
    expect(saves).toBe(0);

    await page.unroute(listPath);
    await page.reload();
    const row = panel.locator(".data-table tbody").filter({ hasText: name });
    if (!mislabeled) {
      await chooseAttachmentAction(row, "Try preview");
      await expect(
        row.getByText("The browser could not open the attachment preview.", { exact: true }),
      ).toBeVisible({ timeout: 24_000 });
      expect(saves).toBe(0);
    }
    await download(page, row, name, bytes);
    expect(transfers).toBe(mislabeled ? 1 : 2);
    expect(saves).toBe(1);
  });
}

test("rejects an attachment list without a primary filename at compact width", async ({ page }) => {
  test.setTimeout(60_000);
  await page.setViewportSize({ width: 390, height: 844 });
  await openAuthenticated(page);
  await openCase(page, `ATTACH-NAME-LAYOUT-${randomUUID().slice(0, 8)}`);
  const panel = documentPanel(page);
  const name = "same.txt";
  const files = [Buffer.from("abc"), Buffer.from("def")];
  const ids: string[] = [];
  for (const buffer of files) {
    ids.push(await addListedAttachment(page, panel, name, "text/plain", buffer));
  }

  const rows = ids.map((id) => panel.locator(".data-table tbody").filter({ hasText: id }));
  const expectCompactIdentity = async () => {
    for (const [index, id] of ids.entries()) {
      const row = rows[index]!;
      await expect(
        row.getByText(name, { exact: true }).filter({ visible: true }).first(),
      ).toBeVisible();
      await expect(row.locator(".data-table-stack").getByText(id, { exact: true })).toBeVisible();
      await expect(
        row.getByRole("button", { name: new RegExp(`^Actions for.*${id}`, "u") }),
      ).toBeVisible();
    }
  };
  await expectCompactIdentity();

  let requests = 0;
  let saves = 0;
  page.on("request", (request) => {
    if (/\/api\/attachment\.(?:download|preview)$/u.test(request.url())) {
      requests++;
    }
  });
  page.on("download", () => {
    saves++;
  });

  const listPath = "**/api/case.attachments";
  await page.route(listPath, async (route) => {
    const response = await route.fetch({ maxRedirects: 0 });
    const reply = (await response.json()) as ResponseFor<"case.attachments", "HUMAN">;
    if (reply.outcome.kind !== "SUCCEEDED") {
      throw new Error("Expected an authorized attachment list.");
    }
    const { document } = reply.outcome;
    const regions = document.screen.regions.map((region) => {
      if (region.role !== "ATTACHMENTS" || region.content.kind !== "TABLE") {
        return region;
      }
      const { columns } = region.content;
      expect(
        columns.filter(({ prominence }) => prominence === "PRIMARY").map(({ key }) => key),
      ).toEqual(["attachmentName"]);
      const demoteFilename = (column: (typeof columns)[number]) =>
        column.key === "attachmentName" ? { ...column, prominence: "SECONDARY" as const } : column;
      return { ...region, content: { ...region.content, columns: columns.map(demoteFilename) } };
    });

    await route.fulfill({
      response,
      json: {
        ...reply,
        outcome: {
          ...reply.outcome,
          document: { ...document, screen: { ...document.screen, regions } },
        },
      },
    });
  });

  await page.reload();
  await expect(panel.getByRole("alert")).toBeVisible();
  await expect(attachmentMenu(panel)).toHaveCount(0);
  expect(requests).toBe(0);
  expect(saves).toBe(0);

  await page.unroute(listPath);
  await page.reload();
  await expectCompactIdentity();
  for (const index of ids.keys()) {
    const saved = page.waitForEvent("download");
    await chooseAttachmentAction(rows[index]!, "Download");
    const file = await saved;
    expect(file.suggestedFilename()).toBe(name);
    expect(await readFile(await file.path())).toEqual(files[index]);
  }
  expect(requests).toBe(2);
  expect(saves).toBe(2);
});

test("rejects grouping that omits a current attachment and restores every row on readback", async ({
  page,
}) => {
  await openAuthenticated(page);
  await openCase(page, `ATTACH-GROUP-COVERAGE-${randomUUID().slice(0, 8)}`);
  const panel = documentPanel(page);
  const first = Buffer.from("First synthetic file");
  const second = Buffer.from("Second synthetic file");
  const third = Buffer.from("Third synthetic file");
  await upload(page, panel, "first.txt", "first.txt", "text/plain", first);
  const missing = await upload(page, panel, "second.txt", "second.txt", "text/plain", second);
  await upload(page, panel, "third.txt", "third.txt", "text/plain", third);

  const listPath = "**/api/case.attachments";
  const groupedReply = Promise.withResolvers<void>();
  await page.route(listPath, async (route) => {
    const response = await route.fetch({ maxRedirects: 0 });
    const reply = (await response.json()) as ResponseFor<"case.attachments", "HUMAN">;
    if (reply.outcome.kind !== "SUCCEEDED") {
      throw new Error("Expected an authorized attachment list.");
    }
    const { document } = reply.outcome;
    const regions = document.screen.regions.map((region) => {
      if (region.role !== "ATTACHMENTS") {
        return region;
      }
      const { rows, groups } = region.content;
      expect(rows).toHaveLength(3);
      expect(groups ?? []).toEqual([]);
      const rowKeys = rows
        .map(({ key }) => key)
        .filter((key) => key !== missing.receipt.operationId);
      expect(rowKeys).toHaveLength(2);
      return {
        ...region,
        content: {
          ...region.content,
          groups: [{ titleId: "section.attachments.label", count: 2, rowKeys }],
        },
      };
    });
    await route.fulfill({
      response,
      json: {
        ...reply,
        outcome: {
          ...reply.outcome,
          document: { ...document, screen: { ...document.screen, regions } },
        },
      },
    });
    groupedReply.resolve();
  });

  await page.reload();
  await groupedReply.promise;
  await expect(panel.getByRole("alert")).toBeVisible();
  await expect(panel.locator(".data-table tbody")).toHaveCount(0);
  await expect(attachmentMenu(panel)).toHaveCount(0);

  await page.unroute(listPath);
  await page.reload();
  const rows = panel.locator(".data-table tbody");
  await expect(rows).toHaveCount(3);
  await download(page, rows.filter({ hasText: "second.txt" }), "second.txt", second);
});
