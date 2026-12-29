/**
 * Everything the page holds: its markup, its text and what its fields contain. Long words hold break
 * marks, which part them in the markup.
 */
export const onPage = () =>
  [
    document.documentElement.outerHTML,
    document.body.textContent,
    ...Array.from(document.querySelectorAll("input, textarea"), (field) =>
      field instanceof HTMLInputElement || field instanceof HTMLTextAreaElement ? field.value : "",
    ),
  ].join("\n");
