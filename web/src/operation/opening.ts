import type { OperationBinding, PresentedEntry } from "@contracts/client";
import type { CurrentCase } from "../api/service";
import { opensFacts, type WithoutPrivateFacts } from "../hooks/privateFacts";
import type { FormValues } from "../protocol/forms";
import type { OperationAffordance } from "./affordances";

type Opening = {
  /** Null while a list's row waits for the first answer about its case. */
  current: CurrentCase | null;
  affordance: OperationAffordance;
  prefill?: FormValues;
  entryFacts?: ReadonlyArray<PresentedEntry> | undefined;
};
let contentsOf: (openings: Openings, opening: OperationOpening) => Opening | null;

/**
 * Names what an editor was opened with, without its facts. A page keeps it through a mask. The check
 * of private facts refuses every variable that does so and isn't named in private-facts/holders.mjs.
 */
export type OperationOpening = Readonly<{
  [opensFacts]: true;
  caseId: string | null;
  binding: OperationBinding;
  /** The person's own file, to attach. */
  upload: File | undefined;
}>;

/**
 * What the editors of a page were opened with: their case, their control and the values they fill
 * in. An opening never changes, so the draft's revision stays the one the person saw. The endpoint
 * cache owns this: a refusal, an erasure or another requester releases every opening, and the end of
 * the session replaces the cache with everything in it. A mask releases nothing.
 */
export class Openings {
  #contents = new WeakMap<OperationOpening, Opening>();
  #releases = 0;

  seal({ upload, ...opening }: Opening & { upload?: File | undefined }): OperationOpening {
    const { current, affordance } = opening;
    const sealedOpening: OperationOpening = {
      [opensFacts]: true,
      caseId: current?.subject.caseId ?? null,
      binding: affordance.binding,
      upload,
    };
    this.#contents.set(sealedOpening, opening);
    return sealedOpening;
  }

  /**
   * For decisions: the result must not contain a document, screen, row or control. Null for an
   * opening that was released.
   */
  read<V>(
    opening: OperationOpening,
    select: (contents: Opening) => WithoutPrivateFacts<V>,
  ): V | null {
    const contents = this.#contents.get(opening);
    return contents === undefined ? null : select(contents);
  }

  /** Takes the case from the first answer about it. */
  inCase(opening: OperationOpening, current: CurrentCase): OperationOpening {
    const contents = this.#contents.get(opening);
    return contents?.current === null
      ? this.seal({ ...contents, current, upload: opening.upload })
      : opening;
  }

  release(): void {
    this.#contents = new WeakMap();
    this.#releases += 1;
  }

  /** How often everything was released. What a view took out before no longer counts then. */
  releases = (): number => this.#releases;

  static {
    contentsOf = (openings, opening) => openings.#contents.get(opening) ?? null;
  }
}
/** Only useOpened, which the editors share, may import this. Their operation decides when the facts are painted. */
export const openedWith = (openings: Openings, opening: OperationOpening): Opening | null =>
  contentsOf(openings, opening);
