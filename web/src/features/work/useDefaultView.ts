import { useEffect } from "react";
import { useSettingsDetour } from "../../hooks/SettingsDetourContext";
import { navigate } from "../../routing/navigation";

/** Gives an address without a view its default one. Behind Settings, the address is not the page's. */
export const useDefaultView = (path: string) => {
  const parked = useSettingsDetour()?.paused === true;
  useEffect(() => {
    if (!parked) {
      navigate(path, true);
    }
  }, [parked, path]);
};
