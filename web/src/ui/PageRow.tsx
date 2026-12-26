import type { PresentedPage } from "../protocol/types";
import { SectionsView } from "./SectionsView";

/** The facts of one row of a page, found by its key. */
export const PageRow = ({
  page: { view, basis },
  rowKey,
  titleId,
}: {
  page: PresentedPage;
  rowKey: string;
  titleId: string;
}) => {
  for (const { content } of view.regions) {
    const row =
      content.kind === "TABLE" ? content.rows.find(({ key }) => key === rowKey) : undefined;
    if (content.kind === "TABLE" && row !== undefined) {
      const entries = content.columns.flatMap(({ key, labelId, prominence }, position) => {
        const value = row.values[position];
        return value === undefined ? [] : [{ key, labelId, prominence, value }];
      });
      return (
        <SectionsView
          timeZone={basis.timeZone}
          sections={row.detail?.sections ?? [{ titleId, entries }]}
        />
      );
    }
  }
  return null;
};
