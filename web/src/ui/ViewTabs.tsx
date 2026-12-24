import { Tabs, TabList, Tab, TabPanel } from "react-aria-components/Tabs";
import { useLayoutEffect, useRef, useState, type ReactNode } from "react";
import { usePresentation } from "../presentation/context";
import { ActionMenu } from "./ActionMenu";
import "./view-tabs.css";
type Item = {
  id: string;
  label: ReactNode;
  count: ReactNode;
  prominence?: "PRIMARY" | "SECONDARY" | "DETAIL" | undefined;
  menuLabel?: string | undefined;
};
/** Ordered choices and counts belong to the caller's core snapshot. Arrow keys move focus; Enter commits. */
export const ViewTabs = ({
  items,
  selected: chosen,
  label,
  loading,
  onSelect,
  children,
  controls,
}: {
  items: ReadonlyArray<Item>;
  /** The chosen view, also while the items are still to come: the content then stays mounted. */
  selected: string;
  label: string;
  loading: boolean;
  onSelect: (id: string) => void;
  children: ReactNode;
  controls: ReactNode;
}) => {
  const p = usePresentation();
  // The library would choose the first tab in place of one that is not offered.
  const selected = items.length === 0 || items.some(({ id }) => id === chosen) ? chosen : "";
  const bar = useRef<HTMLDivElement>(null);
  const measure = useRef<HTMLDivElement>(null);
  const [outside, setOutside] = useState<ReadonlySet<string>>(() => new Set());
  const primary = items.filter(
    (item) => item.id === selected || (item.prominence ?? "PRIMARY") === "PRIMARY",
  );
  const secondary = items.filter(
    (item) => item.prominence === "SECONDARY" && item.menuLabel !== undefined,
  );
  const menuName = p.text("ui.moreViews");
  const tabText = (item: Item) => (
    <>
      {item.label} <span className="view-count">{loading ? "…" : item.count}</span>
    </>
  );

  useLayoutEffect(() => {
    const strip = bar.current;
    const probe = measure.current;
    if (strip === null || probe === null || typeof ResizeObserver === "undefined") {
      return;
    }
    const parts = Array.from(probe.children);
    const menu = parts.pop();
    const update = () => {
      const withheld = new Set<string>();
      if (menu !== undefined && probe.getClientRects().length > 0) {
        const { paddingInlineStart, paddingInlineEnd, columnGap } = getComputedStyle(strip);
        const gap = parseFloat(columnGap);
        const available =
          strip.clientWidth - parseFloat(paddingInlineStart) - parseFloat(paddingInlineEnd);
        const widths = parts.map((part) => part.getBoundingClientRect().width);
        const tabWidth = widths.reduce((total, width) => total + width + gap, -gap);
        if (secondary.length > 0 || tabWidth > available) {
          let remaining = available - menu.getBoundingClientRect().width - gap;
          const selectedIndex = primary.findIndex(({ id }) => id === selected);
          if (selectedIndex >= 0) {
            remaining -= (widths[selectedIndex] ?? 0) + gap;
          }
          primary.forEach(({ id }, index) => {
            if (index === selectedIndex) {
              return;
            }
            const width = widths[index] ?? 0;
            if (width <= remaining) {
              remaining -= width + gap;
            } else {
              withheld.add(id);
            }
          });
        }
      }
      setOutside((previous) =>
        previous.size === withheld.size && [...withheld].every((id) => previous.has(id))
          ? previous
          : withheld,
      );
    };
    update();
    const observer = new ResizeObserver(update);
    observer.observe(strip);
    for (const part of probe.children) {
      observer.observe(part);
    }
    return () => {
      observer.disconnect();
    };
  });

  const tabs = primary.filter((item) => item.id === selected || !outside.has(item.id));
  const more = items.filter(
    (item) => outside.has(item.id) || secondary.some(({ id }) => id === item.id),
  );
  return (
    <>
      <Tabs
        selectedKey={selected}
        keyboardActivation="manual"
        onSelectionChange={(key) => {
          if (typeof key === "string" && items.some((item) => item.id === key)) {
            onSelect(key);
          }
        }}
      >
        <div className="view-tabs-bar" ref={bar} tabIndex={-1}>
          <TabList className="view-tabs" aria-label={label} aria-busy={loading} items={tabs}>
            {(item) => (
              <Tab id={item.id} className="view-tab">
                {tabText(item)}
              </Tab>
            )}
          </TabList>
          {more.length === 0 ? null : (
            <ActionMenu
              label={menuName}
              items={more.map((item) => ({
                id: item.id,
                label: item.menuLabel ?? (typeof item.label === "string" ? item.label : item.id),
                select: () => {
                  onSelect(item.id);
                },
              }))}
            />
          )}
          <div className="view-tab-measure" ref={measure} aria-hidden="true">
            {primary.map((item) => (
              <span key={item.id} className="view-tab">
                {tabText(item)}
              </span>
            ))}
            <span className="ui-button ui-button--quiet ui-button--compact">{menuName}</span>
          </div>
        </div>
        {selected === "" ? null : (
          <TabPanel key={selected} id={selected} aria-label={label} className="view-tab-panel">
            {controls}
            {children}
          </TabPanel>
        )}
      </Tabs>
      {selected === "" ? (
        <div className="view-tab-panel">
          {controls}
          {children}
        </div>
      ) : null}
    </>
  );
};
