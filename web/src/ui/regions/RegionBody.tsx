import type { Region, RegionContent } from "@contracts/client";
import { ChipList, chipValues } from "../ChipList";
import { DataTable } from "../DataTable";
import { EmptyState } from "../EmptyState";
import { Stepper } from "../Stepper";
import { Entries } from "./Entries";
import type { RegionInteraction } from "./interaction";
import { Notice } from "./Notice";
import { Timeline } from "./Timeline";

const Content = ({
  content,
  timeZone,
  copy,
  copyReferences,
  avatars,
  emptyId,
  role,
  ...interaction
}: RegionInteraction & {
  role: Region["role"];
  content: RegionContent;
  timeZone: string;
  copy: boolean;
  copyReferences: boolean;
  avatars: boolean;
  emptyId?: string | undefined;
}) => {
  switch (content.kind) {
    case "ENTRIES": {
      const { entries } = content;
      if (entries.length === 0 && emptyId !== undefined) {
        return <EmptyState messageId={emptyId} />;
      }
      return (
        <Entries
          entries={entries}
          timeZone={timeZone}
          copy={copy}
          copyReferences={copyReferences}
          avatars={avatars}
          {...(interaction.countLink === undefined ? {} : { countLink: interaction.countLink })}
          {...(interaction.sectionLink === undefined ? {} : { link: interaction.sectionLink })}
        />
      );
    }
    case "TABLE":
      return (
        <DataTable
          list={role}
          view={content}
          timeZone={timeZone}
          emptyId={emptyId}
          {...interaction}
        />
      );
    case "STAGES":
      return <Stepper content={content} timeZone={timeZone} {...interaction} />;
    case "CODES":
      return <ChipList values={chipValues(content)} />;
    case "NOTICE":
      return (
        <Notice
          content={content}
          timeZone={timeZone}
          isAnnounced={interaction.isAnnounced ?? false}
        />
      );
    case "TIMELINE":
      return (
        <Timeline
          list={role}
          content={content}
          timeZone={timeZone}
          emptyId={emptyId}
          {...interaction}
        />
      );
  }
};
/** What a region says, without its frame and its actions. */
export const RegionBody = ({
  region,
  timeZone,
  copyReferences = false,
  ...interaction
}: RegionInteraction & { region: Region; timeZone: string; copyReferences?: boolean }) => (
  <Content
    role={region.role}
    emptyId={region.emptyId}
    content={region.content}
    timeZone={timeZone}
    copy={region.role === "DETAILS"}
    copyReferences={copyReferences}
    avatars={region.role === "WORK" || region.role === "ACCOUNT"}
    {...interaction}
  />
);
