import { approvalIdHeader, approvalProofHeader } from "@contracts/client";
import type { PresentedApproval } from "../api/service";
import { elapsedSince, readClocks, type ClockReading } from "./displayLease";

/**
 * What shows the server that the person approved a read with one set of filters: first the ID of the
 * approval, then the proof that came back. Only this page's memory holds it, so a reload asks again.
 * The server decides each time whether it still counts.
 */
export class ReadApproval {
  #approvalId: string | null = null;
  #proof: string | null = null;
  /** When the proof ends on this page's clocks, as the latest answer under it showed. */
  #ends: Readonly<{ sent: ClockReading; lifetimeMs: number }> | null = null;

  /** The window for this approval came back. */
  returned = (approvalId: string): void => {
    this.#approvalId = approvalId;
  };

  present = (): PresentedApproval => {
    if (
      this.#ends !== null &&
      elapsedSince(this.#ends.sent, readClocks()) >= this.#ends.lifetimeMs
    ) {
      this.#proof = null;
      this.#ends = null;
    }
    const approvalId = this.#approvalId;
    const proof = this.#proof;
    return {
      headers: {
        ...(approvalId === null ? {} : { [approvalIdHeader]: approvalId }),
        ...(proof === null ? {} : { [approvalProofHeader]: proof }),
      },
      answered: (headers, refused) => {
        const received = headers.get(approvalProofHeader);
        if (received === null && !refused) {
          return;
        }
        // Another window may have come back since this request was sent.
        if (this.#approvalId === approvalId) {
          this.#approvalId = null;
        }
        if (received !== null) {
          this.#proof = received;
        } else if (this.#proof === proof) {
          this.#proof = null;
        }
      },
    };
  };

  /** How long facts that the server read at this time may be shown. Null if no proof covers them. */
  lifetimeMs = (observedAt: string, sent: ClockReading): number | null => {
    if (this.#proof === null) {
      return null;
    }
    const lifetimeMs = Number(this.#proof.split(".", 1)[0]) * 1000 - Date.parse(observedAt);
    this.#ends = { sent, lifetimeMs };
    return lifetimeMs;
  };
}
