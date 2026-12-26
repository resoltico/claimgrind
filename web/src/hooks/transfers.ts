import type { CapturedAttachment } from "../api/attachments";
import { localNotice, type OpenNotice } from "../protocol/notices";
import { sameOwnerScope, type OwnerScope } from "../protocol/ownerScope";
import type { SealedPreview } from "./sealedPreview";

export type TransferFailed = {
  readonly kind: "FAILED";
  readonly notice: OpenNotice;
  readonly refused: boolean;
};
/** How a transfer ended. */
export type TransferEnd =
  | { readonly kind: "SAVED" }
  | TransferFailed
  | { readonly kind: "PREVIEW"; readonly preview: SealedPreview }
  | { readonly kind: "CAPTURED"; readonly file: CapturedAttachment };
type TransferView =
  { readonly kind: "IDLE" } | { readonly kind: "RUNNING"; readonly subject: string } | TransferEnd;
/** Runs only if the transfer still counts, so a file is never saved after its transfer ended. */
type Settle = () => TransferEnd;
type Transfer = {
  owner: OwnerScope;
  /** The route revision that the transfer ends with. Null if its view ends it. */
  visit: number | null;
  controller: AbortController | null;
  view: TransferView;
};

const idle: TransferView = { kind: "IDLE" };
export const transferFailed = (notice: OpenNotice, refused = false): TransferEnd => ({
  kind: "FAILED",
  notice,
  refused,
});

/**
 * The files on their way to or from this page. The endpoint cache owns it, because a mask can take a
 * whole view away: a mask, a refresh and an invalidation do nothing to a transfer that a person
 * started. It ends by their cancel, another owner, a refusal, an erasure, or leaving its place.
 */
export class Transfers {
  readonly #transfers = new Map<string, Transfer>();
  readonly #listeners = new Set<() => void>();

  subscribe = (listener: () => void) => {
    this.#listeners.add(listener);
    return () => {
      this.#listeners.delete(listener);
    };
  };

  /** What a transfer shows to its owner. Anyone else sees none. */
  view = (name: string, owner: OwnerScope | null): TransferView => {
    const transfer = this.#transfers.get(name);
    return transfer !== undefined && sameOwnerScope(transfer.owner, owner) ? transfer.view : idle;
  };

  /** One transfer runs under a name. Null if another one does, or if this one ended early. */
  start = async (
    name: string,
    {
      subject,
      owner,
      visit,
      failure,
    }: Readonly<{
      subject: string;
      owner: OwnerScope;
      visit: number | null;
      /** Said if the browser fails to deliver the file. */
      failure: OpenNotice;
    }>,
    work: (signal: AbortSignal) => Promise<Settle>,
  ): Promise<TransferEnd | null> => {
    if (this.view(name, owner).kind === "RUNNING") {
      return null;
    }
    const controller = new AbortController();
    const transfer: Transfer = {
      owner,
      visit,
      controller,
      view: { kind: "RUNNING", subject },
    };
    this.#drop(name);
    this.#transfers.set(name, transfer);
    this.#publish();
    const failed = () => transferFailed(failure);
    const settle = await work(controller.signal).catch(() => failed);
    if (transfer.controller !== controller) {
      return null;
    }
    transfer.controller = null;
    let end: TransferEnd;
    try {
      end = settle();
    } catch {
      end = failed();
    }
    transfer.view = end;
    this.#publish();
    return end;
  };

  /** Ends a transfer and says why in its place. */
  stop = (name: string, notice: OpenNotice): void => {
    const transfer = this.#transfers.get(name);
    if (transfer !== undefined) {
      this.#release(transfer);
      transfer.view = transferFailed(notice);
      this.#publish();
    }
  };

  /** A failure is announced once. After a mask its reason is only shown again. */
  readonly #announced = new WeakSet<TransferFailed>();
  announced = (end: TransferFailed): boolean => this.#announced.has(end);
  announce = (end: TransferFailed): void => {
    this.#announced.add(end);
  };

  /** Ends a transfer without a trace. */
  clear = (name: string): void => {
    if (this.#drop(name)) {
      this.#publish();
    }
  };

  /** Someone else may not see or receive what the first person started. */
  admitOwner = (name: string, owner: OwnerScope): void => {
    const transfer = this.#transfers.get(name);
    if (transfer !== undefined && !sameOwnerScope(transfer.owner, owner)) {
      this.clear(name);
    }
  };

  /** The person went to another place, where the results of the earlier one have no view. */
  enter = (visit: number): void => {
    for (const [name, transfer] of this.#transfers) {
      if (transfer.visit !== null && transfer.visit !== visit) {
        this.clear(name);
      }
    }
  };

  /** Access was refused or changed. What was on its way or on show under it ends at once. */
  refuse = (): void => {
    for (const [name, { view }] of this.#transfers) {
      if (view.kind === "RUNNING" || view.kind === "PREVIEW" || view.kind === "CAPTURED") {
        this.stop(name, localNotice("cancelled"));
      }
    }
  };

  /** The session ended, and with it everything that belongs to its person. */
  end = (): void => {
    for (const name of this.#transfers.keys()) {
      this.clear(name);
    }
  };

  #release(transfer: Transfer): void {
    const { controller, view } = transfer;
    transfer.controller = null;
    controller?.abort();
    if (view.kind === "PREVIEW") {
      view.preview.release();
    }
  }

  #drop(name: string): boolean {
    const transfer = this.#transfers.get(name);
    if (transfer !== undefined) {
      this.#release(transfer);
      this.#transfers.delete(name);
    }
    return transfer !== undefined;
  }

  #publish(): void {
    this.#listeners.forEach((listener) => {
      listener();
    });
  }
}
