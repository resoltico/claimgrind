import type {
  Affordance,
  CaseSummary,
  HumanDocument,
  PresentedMessage,
  Region,
  RegionRow,
  Screen,
} from "@contracts/client";
import type { OpenNotice } from "../protocol/notices";

export const opensFacts: unique symbol = Symbol("opens facts");
/** Leads to private facts that a mask only hides. Whoever keeps one must be declared by name. */
type Handle = { readonly [opensFacts]: true };
/** What the server disclosed to one person. It may be shown only while its display lease holds. */
type PrivateFact =
  | Handle
  | Affordance
  | CaseSummary
  | HumanDocument
  | PresentedMessage
  | Region
  | RegionRow
  | Screen;
export const sealed: unique symbol = Symbol("sealed");
/** An answer that shows its facts only through the hook that ends them at their deadline. */
type Sealed = { readonly [sealed]: true };
/** Values that hold nothing the server disclosed about anyone but the reader. */
type Plain = string | number | boolean | bigint | symbol | null | undefined | OpenNotice | Sealed;
type BrowserObject =
  | Element
  | HTMLElement
  | HTMLElementTagNameMap[keyof HTMLElementTagNameMap]
  | AbortController
  | MessagePort
  | ResizeObserver;
/** True for one of the browser's own types, false for anything that adds to one. */
type IsBrowserObject<T, B = BrowserObject> = T extends BrowserObject
  ? true extends (B extends T ? true : never)
    ? true
    : false
  : false;
type Depth = [never, 0, 1, 2, 3, 4, 5];

type Container =
  ReadonlyMap<unknown, unknown> | ReadonlySet<unknown> | ReadonlyArray<unknown> | Promise<unknown>;
type Contained<T extends Container> =
  T extends ReadonlyMap<unknown, infer Value>
    ? Value
    : T extends ReadonlySet<infer Member>
      ? Member
      : T extends ReadonlyArray<infer Item>
        ? Item
        : Awaited<T>;

/**
 * Fails closed: `any`, `unknown` and what is nested too deep to follow count as private facts.
 * Private facts copied out as single texts or numbers are beyond what a type can tell.
 */
export type HoldsPrivateFact<T, D extends number = 5> = [D] extends [never]
  ? true
  : unknown extends T
    ? true
    : T extends PrivateFact
      ? true
      : T extends Plain
        ? false
        : IsBrowserObject<T> extends true
          ? false
          : T extends (...args: never[]) => infer R
            ? HoldsPrivateFact<R, Depth[D]>
            : T extends Container
              ? HoldsPrivateFact<Contained<T>, Depth[D]>
              : T extends object
                ? true extends { [K in keyof T]-?: HoldsPrivateFact<T[K], Depth[D]> }[keyof T]
                  ? true
                  : false
                : false;

export type WithoutPrivateFacts<T> = true extends HoldsPrivateFact<T> ? never : T;
