import { readFile } from "node:fs/promises";
import { expect, type Locator, type Page, type Request } from "@playwright/test";
import type { ResponseFor } from "@contracts/client";
import { retainResponseBodies } from "./response-bodies";
import { observedAccess } from "./work-workflow";

export const confirmAttachmentChange = async (page: Page, path: string) => {
  await retainResponseBodies(page);
  const consent = page.getByRole("dialog").locator("button[data-confirm-operation]");
  await expect(consent).toBeEnabled();
  const reply = page.waitForResponse((response) => new URL(response.url()).pathname === path);
  await consent.click();
  const response = await reply;
  expect(response.status()).toBe(200);
  const value = (await response.json()) as ResponseFor<"operation.execute", "HUMAN">;
  expect(value.outcome.kind).toBe("ACCEPTED");
  return { operationId: value.operationId, access: observedAccess(response.request()) };
};

export const uploadAttachment = async (
  page: Page,
  attachments: Locator,
  name: string,
  portable: string,
  mimeType: string,
  bytes: Buffer,
) => {
  const pick = attachments.locator('input[type="file"]');
  await expect(pick).toBeEnabled();
  await pick.setInputFiles({ name, mimeType, buffer: bytes });
  const review = page.getByRole("dialog");
  await expect(review).toContainText(portable);
  if (name !== portable) {
    await expect(review).toContainText(`Stored as ${portable} (from ${name}).`);
  }
  await expect(review).toContainText("new attachment ID");
  const receipt = await confirmAttachmentChange(page, "/api/attachment.upload");
  const row = attachments.locator(".data-table tbody").filter({ hasText: portable });
  await expect(row).toHaveCount(1);
  return { row, receipt };
};
export const attachmentMenu = (row: Locator) =>
  row.locator('button:is([aria-haspopup="true"], [aria-haspopup="menu"])');

export const attachmentMenuItem = (row: Locator, name: string) =>
  row.page().getByRole("menuitem", { name, exact: true });

export const chooseAttachmentAction = async (
  row: Locator,
  name: string,
  key?: "Enter" | "Space",
) => {
  const menu = attachmentMenu(row);
  if (key === undefined) {
    await menu.click();
    await attachmentMenuItem(row, name).click();
  } else {
    await menu.focus();
    await menu.press(key);
    const item = attachmentMenuItem(row, name);
    await item.focus();
    await item.press("Enter");
  }
};

export const downloadAttachment = async (page: Page, row: Locator, name: string, bytes: Buffer) => {
  // Observe ClaimGrind's filename before the browser applies its filesystem rules.
  await page.evaluate(() => {
    const root = document.documentElement;
    delete root.dataset["downloadHandoff"];
    const capture = (event: MouseEvent) => {
      const link = event.target;
      if (link instanceof HTMLAnchorElement && link.download && link.protocol === "blob:") {
        root.dataset["downloadHandoff"] = link.download;
        document.removeEventListener("click", capture, true);
      }
    };
    document.addEventListener("click", capture, true);
  });
  const delivery = page.waitForEvent("download");
  await chooseAttachmentAction(row, "Download");
  const downloaded = await delivery;
  await expect(page.locator("html")).toHaveAttribute("data-download-handoff", name);
  const file = await downloaded.path();
  expect(await readFile(file)).toEqual(bytes);
};

export const holdAttachmentTransferResponse = async (page: Page, path: string) => {
  const url = new URL(path, page.url()).href;
  const isTransfer = (request: Request) => new URL(request.url()).pathname === path;
  const held = Promise.withResolvers<number>();
  const release = Promise.withResolvers<void>();
  const aborted = Promise.withResolvers<void>();
  await page.exposeFunction("waitForAttachmentTransferRelease", (status: number) => {
    held.resolve(status);
    return release.promise;
  });
  await page.exposeFunction("recordAttachmentTransferAbort", aborted.resolve);
  // Hold the original browser response at the fetch boundary. One-shot routes can strand
  // Firefox's subsequent Blob download.
  await page.evaluate((expectedUrl) => {
    const originalFetch = window.fetch.bind(window);
    const { waitForAttachmentTransferRelease, recordAttachmentTransferAbort } =
      window as typeof window & {
        waitForAttachmentTransferRelease: (status: number) => Promise<void>;
        recordAttachmentTransferAbort: () => Promise<void>;
      };
    window.fetch = async (input, init) => {
      const requestUrl = new URL(
        input instanceof globalThis.Request ? input.url : input,
        location.href,
      );
      const method = init?.method ?? (input instanceof globalThis.Request ? input.method : "GET");
      if (requestUrl.href !== expectedUrl || method !== "POST") {
        return originalFetch(input, init);
      }
      window.fetch = originalFetch;
      const observeAbort = () => {
        void recordAttachmentTransferAbort();
      };
      init?.signal?.addEventListener("abort", observeAbort, { once: true });
      try {
        const response = await originalFetch(input, init);
        await waitForAttachmentTransferRelease(response.status);
        return response;
      } finally {
        init?.signal?.removeEventListener("abort", observeAbort);
      }
    };
  }, url);
  return {
    isTransfer,
    heldStatus: held.promise,
    release: release.resolve,
    aborted: aborted.promise,
  };
};
