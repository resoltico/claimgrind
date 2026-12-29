/** A verified file to look at. Only the attachment list that still offers its preview paints it. */
export class SealedPreview {
  #url: string | null = null;
  #bytes: Uint8Array<ArrayBuffer> | null;
  readonly mediaType: string;
  #page = 1;
  /** What had the focus when the file arrived. Null if the person moved it during the transfer. */
  readonly focusOrigin: Element | null;
  readonly offer: Readonly<{ id: string; sha256: string; sequence: number }>;

  constructor(
    offer: SealedPreview["offer"],
    file: Readonly<{ bytes: Uint8Array<ArrayBuffer>; mediaType: string }>,
    focusOrigin: Element | null,
  ) {
    this.offer = offer;
    this.#bytes = file.bytes;
    this.mediaType = file.mediaType;
    this.focusOrigin = focusOrigin;
  }

  /** The page of a document that was on show last. A mask doesn't send the reader back to the first. */
  get page(): number {
    return this.#page;
  }

  showsPage(page: number): void {
    this.#page = page;
  }

  /** An address for an image element. It ends with the preview. */
  url(): string | null {
    if (this.#url === null && this.#bytes !== null) {
      this.#url = URL.createObjectURL(new Blob([this.#bytes], { type: this.mediaType }));
    }
    return this.#url;
  }

  /** A copy to give away to the document viewer, which takes the memory with it. */
  copy(): ArrayBuffer | null {
    return this.#bytes?.slice().buffer ?? null;
  }

  release(): void {
    this.#bytes = null;
    if (this.#url !== null) {
      URL.revokeObjectURL(this.#url);
      this.#url = null;
    }
  }
}
