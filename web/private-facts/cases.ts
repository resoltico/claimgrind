import type {
  Affordance,
  HumanAdvice,
  HumanDocument,
  HumanInputIssue,
  RegionRow,
  Screen,
} from "@contracts/client";
import React, { useReducer, useRef, useState } from "react";
import type { PrivateAnswer } from "../src/hooks/usePrivateAnswer";
import type { Notice, OpenNotice } from "../src/protocol/notices";
import type { CurrentCase } from "../src/protocol/types";

/** Never called: the type check refuses each line, and fails if it stops refusing one. */
export const useRefused = (answer: PrivateAnswer<HumanDocument>, advice: HumanAdvice) => {
  // @ts-expect-error -- A document.
  useState<HumanDocument | null>(null);
  // @ts-expect-error -- A document of one kind.
  useState<CurrentCase | null>(null);
  // @ts-expect-error -- A screen in a list.
  useState<{ pages: ReadonlyArray<{ view: Screen }> }>({ pages: [] });
  // @ts-expect-error -- A control in one member of a union.
  useState<{ kind: "idle" } | { kind: "chosen"; control: Affordance }>({ kind: "idle" });
  // @ts-expect-error -- A row in an optional field.
  useState<{ row?: RegionRow }>({});
  // @ts-expect-error -- A row in a map.
  useState<ReadonlyMap<string, RegionRow>>(new Map());
  // @ts-expect-error -- A document that a function returns.
  useState<{ read: () => HumanDocument } | null>(null);
  // @ts-expect-error -- A document beside an element of the page.
  useState<{ element: HTMLElement; shown: HumanDocument } | null>(null);
  // @ts-expect-error -- A document added to an element.
  useState<(HTMLElement & { shown: HumanDocument }) | null>(null);
  // @ts-expect-error -- A document added to an observer.
  useRef<(ResizeObserver & { shown: HumanDocument }) | null>(null);
  // @ts-expect-error -- A document kept through React's default export.
  React.useState<HumanDocument | null>(null);
  // @ts-expect-error -- A document that a promise brings.
  useRef<Promise<HumanDocument> | null>(null);
  // @ts-expect-error -- A document in a reference.
  useRef<HumanDocument | null>(null);
  // @ts-expect-error -- A document in a reducer's state.
  useReducer((state: { shown: HumanDocument | null }) => state, { shown: null });
  // @ts-expect-error -- Anything, which a broken declaration would turn a document into.
  // oxlint-disable-next-line typescript/no-explicit-any -- The case needs it.
  useState<any>(null);
  // @ts-expect-error -- A value of unknown type.
  useState<unknown>(null);
  // @ts-expect-error -- Anything inside a list.
  // oxlint-disable-next-line typescript/no-explicit-any -- The case needs it.
  useState<{ rows: any[] }>({ rows: [] });
  // @ts-expect-error -- The server's message, whose arguments may name a case.
  useState<Notice | null>(null);
  // @ts-expect-error -- Messages about the inputs of a command.
  useState<ReadonlyArray<HumanInputIssue>>([]);
  // @ts-expect-error -- The server's message, read out of an answer.
  answer.read((): Notice => ({ kind: "human", advice }));
  // @ts-expect-error -- A document read out of an answer.
  answer.read((document) => document);
};
export const useAdmitted = (answer: PrivateAnswer<HumanDocument>) => {
  useState(false);
  useState<OpenNotice | null>(null);
  useState<{ rowKey: string } | null>(null);
  useRef<HTMLElement | null>(null);
  useRef<HTMLInputElement | null>(null);
  useState<Element | null>(null);
  useRef<AbortController | null>(null);
  useState<PrivateAnswer<HumanDocument> | null>(null);
  answer.read((document) => document.nextCursor);
};
