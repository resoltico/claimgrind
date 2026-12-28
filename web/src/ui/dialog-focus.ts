/**
 * After a dialog closed: the control that opened it may have left the page with its answer and come
 * back as another. Focus then rests nowhere, and goes to the control that is there now.
 */
export const restoreLostFocus = (control: () => HTMLElement | null | undefined) => {
  requestAnimationFrame(() => {
    if (document.activeElement === document.body) {
      control()?.focus();
    }
  });
};
/**
 * Whether something in the dialog took focus of its own: neither the dialog itself nor its title,
 * where focus rests when a dialog opens and nothing else asks for it.
 */
export const hasOwnFocus = (dialog: Element): boolean => {
  const active = document.activeElement;
  return (
    active !== null &&
    active !== dialog &&
    dialog.contains(active) &&
    active.id !== dialog.getAttribute("aria-labelledby")
  );
};
