import * as React from "./named-react";

/**
 * React as `tsconfig.private-facts.json` sees it: its own types, but state hooks that refuse
 * private facts. A copy kept in a component would stay on screen after its display lease, because
 * nothing renews it. Look it up in the current answer by its key, or keep a component's own reply
 * with `useKeptAnswer`.
 *
 * A type cannot tell private facts that were copied out as text or numbers, kept in a module
 * variable or a closure, or hidden by a type assertion. Reviewers check those by hand.
 */
export * from "./named-react";
export { React as default };
