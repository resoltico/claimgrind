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
