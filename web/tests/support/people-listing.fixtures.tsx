import type { ComponentProps } from "react";
import { PeopleListing, useDirectorySearch } from "../../src/features/people/PeopleListing";

/** The directory with the search that its page keeps. */
export const SearchablePeople = (props: Omit<ComponentProps<typeof PeopleListing>, "search">) => (
  <PeopleListing {...props} search={useDirectorySearch()} />
);
