import { useRecovery } from "../../recovery/RecoveryContext";
import { usePresentation } from "../../presentation/context";
import { pluralKey } from "../../presentation/messages";
import { followLink } from "../../routing/followLink";
import { navigate } from "../../routing/navigation";

/** Journal scope and ownership are enforced by the workspace's RecoveryProvider. */
export const RecoveryBanner = () => {
  const recovery = useRecovery();
  const p = usePresentation();
  if (recovery.operations.length === 0) {
    return null;
  }
  return (
    <aside className="shell-warning recovery-banner" aria-label={p.text("ui.recovery")}>
      <p>
        {p.text(pluralKey(p.language, "ui.shell.unresolved", recovery.operations.length), {
          count: p.integer(recovery.operations.length),
        })}
      </p>
      {recovery.coordinationUnavailable ? (
        <p role="alert">{p.text("ui.recoveryCoordinationUnavailable")}</p>
      ) : null}
      <a
        href="/recovery"
        onClick={(event) => {
          followLink(event, () => {
            navigate("/recovery");
          });
        }}
      >
        {p.text("ui.checkUnresolvedOperation")}
      </a>
    </aside>
  );
};
