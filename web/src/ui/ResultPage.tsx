import type { PresentedPage } from "../protocol/types";
import { ScreenView } from "./ScreenView";
import type { RegionInteraction } from "./regions/interaction";
import type { Region } from "@contracts/client";

export const ResultPage = ({
  page,
  roles,
  ...interaction
}: RegionInteraction & {
  page: PresentedPage | null;
  roles?: ReadonlyArray<Region["role"]>;
}) =>
  page === null ? null : (
    <ScreenView
      view={page.view}
      timeZone={page.basis.timeZone}
      {...(roles === undefined ? {} : { roles })}
      {...interaction}
    />
  );
