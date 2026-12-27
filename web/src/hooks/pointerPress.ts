/**
 * A touch screen sends the click after the release, as an event of its own, to whatever is at that
 * place by then.
 */
const clickFollowsMs = 50;
/**
 * A longer press selects text or drags. If answers waited for its end, the ones on screen could reach
 * their deadline and blank the page. Some browsers also report no release after a press on a scrollbar.
 */
export const longestClickMs = 1_500;

/**
 * Whether someone is pressing on the page. An answer that arrives meanwhile may move what they press
 * away, and their click would then reach nothing, or something else. So it waits here.
 */
export class PointerPress {
  readonly #pointers = new Set<number>();
  #over: Readonly<{ promise: Promise<void>; resolve: () => void }> | null = null;
  #ending: ReturnType<typeof setTimeout> | undefined;
  #limit: ReturnType<typeof setTimeout> | undefined;
  #releases = 0;

  begin = (pointer: number): void => {
    clearTimeout(this.#ending);
    this.#pointers.add(pointer);
    if (this.#over === null) {
      let resolve: () => void = () => undefined;
      const promise = new Promise<void>((settle) => {
        resolve = settle;
      });
      this.#over = { promise, resolve };
      this.#limit = setTimeout(this.forget, longestClickMs);
    }
  };

  end = (pointer: number): void => {
    if (this.#pointers.delete(pointer) && this.#pointers.size === 0) {
      this.#releases += 1;
      this.#ending = setTimeout(this.forget, clickFollowsMs);
    }
  };

  /** Nothing that was pressed is on screen any more, or its release will not be reported here. */
  forget = (): void => {
    clearTimeout(this.#ending);
    clearTimeout(this.#limit);
    this.#pointers.clear();
    this.#over?.resolve();
    this.#over = null;
  };

  /** To be read as a request is sent, because its answer need not wait for a press that ended before. */
  releases = (): number => this.#releases;

  /** Null while nobody presses, and for what a click asked for itself. */
  over = (releasesAtSending: number): Promise<void> | null =>
    this.#pointers.size === 0 && this.#releases === releasesAtSending
      ? null
      : (this.#over?.promise ?? null);
}
