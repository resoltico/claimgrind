/**
 * What shows that a person is there. A script can scroll the page and move the focus, and a browser
 * can reload it, so none of these counts. Neither does moving the pointer, which a shaken desk does.
 * Assistive technology that presses a control sends a click without a key or a pointer.
 */
const inputs = ["keydown", "beforeinput", "pointerdown", "touchmove", "click", "wheel"] as const;

/** Calls back for every input of a person in this window, never for one that a script made. */
export const hearPersonInput = (target: Window, heard: () => void): void => {
  for (const input of inputs) {
    target.addEventListener(
      input,
      ({ isTrusted }) => {
        if (isTrusted) {
          heard();
        }
      },
      { capture: true, passive: true },
    );
  }
};
