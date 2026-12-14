import { useDocumentTitle } from "../../hooks/useDocumentTitle";
import { useEffect, useRef } from "react";
import { OwnBrowserSessions } from "./BrowserSessions";
import { AboutPanel } from "./AboutPanel";
import { SettingsPanel } from "./SettingsPanel";
import { usePresentation } from "../../presentation/context";
import { Page } from "../../ui/Page";
import { Section } from "../../ui/Section";
import { useRoute } from "../../routing/useRoute";
import "./settings.css";

const sections = [
  ["settings-language-region", "ui.languageRegion"],
  ["settings-appearance", "ui.appearance"],
  ["settings-browser-sessions", "label.browserSessions"],
  ["settings-about", "ui.about"],
] as const;

export const SettingsPage = ({ localOnly = false }: { localOnly?: boolean }) => {
  const p = usePresentation();
  useDocumentTitle(p.text("ui.settings"));
  const route = useRoute();
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    if (localOnly) {
      heading.current?.focus();
    }
  }, [localOnly]);
  useEffect(() => {
    if (
      route.screen === "settings" &&
      new URLSearchParams(window.location.search).get("section") === "about"
    ) {
      document.getElementById("settings-about")?.scrollIntoView({ block: "nearest" });
    }
  }, [route]);
  return (
    <div className="settings-workspace">
      <Page
        id="settings-page"
        headingRef={heading}
        title={p.text("ui.settings")}
        tabs={
          <nav aria-label={p.text("ui.settings")} className="settings-navigation">
            {sections
              .filter(([id]) => !localOnly || id !== "settings-browser-sessions")
              .map(([id, message]) => (
                <a key={id} href={`#${id}`}>
                  {p.text(message)}
                </a>
              ))}
          </nav>
        }
      >
        <SettingsPanel idPrefix="settings" />
        {localOnly ? null : (
          <Section id="settings-browser-sessions" title={p.text("label.browserSessions")}>
            <OwnBrowserSessions />
          </Section>
        )}
        <Section id="settings-about" title={p.text("ui.about")}>
          <AboutPanel />
        </Section>
      </Page>
    </div>
  );
};
