import "./dialog.css";
import {
  createContext,
  useCallback,
  useEffect,
  useId,
  useRef,
  type ReactNode,
  type RefObject,
} from "react";
import { Dialog as AriaDialog } from "react-aria-components/Dialog";
import { Popover } from "react-aria-components/ComboBox";
import { Heading } from "react-aria-components/Heading";
import { Modal, ModalOverlay } from "react-aria-components/Modal";
import { Icon } from "./icons";
import { Button } from "./Button";
import { hasOwnFocus } from "./dialog-focus";

/** What was opened inside the dialog around this, if any. It outlives the facts, not the dialog. */
export const InsideDialog = createContext<RefObject<Set<string>> | null>(null);
const DialogMemory = ({ children }: { children: ReactNode }) => {
  const opened = useRef(new Set<string>());
  return <InsideDialog value={opened}>{children}</InsideDialog>;
};

type Props = {
  bodyRef?: (node: HTMLDivElement | null) => void;
  headingId?: string;
  closeInHeader?: boolean;
  headingRef?: (node: HTMLElement | null) => void;
  title: ReactNode;
  closeLabel: string;
  description?: string;
  children: ReactNode;
  footer?: ReactNode;
  headerEnd?: ReactNode;
  titleIcon?: ReactNode;
  identity?: ReactNode;
  isOpen: boolean;
  isDismissable: boolean;
  onOpenChange: (open: boolean) => void;
  placement?: "center" | "top" | "bottom";
  className?: string;
  overlayClassName?: string;
  scrollableBody?: boolean;
  navigationGuard?: boolean;
  focusClose?: boolean;
  anchorRef?: RefObject<HTMLElement | null>;
};

const focusKeepEditing = (button: HTMLButtonElement | null) => {
  button?.focus();
};

const DialogFooter = ({
  children,
  dismissable,
  label,
  close,
  focusClose,
}: {
  children: ReactNode;
  dismissable: boolean;
  label: string;
  close: () => void;
  focusClose: boolean;
}) => {
  if (children !== undefined) {
    return <footer className="ui-dialog-actions">{children}</footer>;
  }
  return dismissable ? (
    <footer className="ui-dialog-actions">
      <Button variant="secondary" ref={focusClose ? focusKeepEditing : undefined} onPress={close}>
        {label}
      </Button>
    </footer>
  ) : null;
};
/**
 * Focuses the title of an opened dialog unless something in the dialog already has focus, and again
 * when the element with focus leaves the dialog, as with its facts, and focus rests nowhere.
 *
 * Without focus inside it, react-aria focuses the dialog itself and again 500 ms later, which takes
 * focus from the control that opened an inner dialog when that one closes at that moment. Rendered
 * last in the dialog, so that its content focuses first and react-aria, in the parent, looks afterwards.
 * It learns of a removed element from `focusout`, which Firefox and WebKit do not send then. Focus
 * would stay on the page, where Escape does not reach the dialog.
 */
const TitleFocus = ({ title }: { title: RefObject<HTMLElement | null> }) => {
  useEffect(() => {
    const dialog = title.current?.closest('[role="dialog"]') ?? null;
    if (dialog === null) {
      return;
    }
    const focusTitle = () => {
      title.current?.focus({ preventScroll: true });
    };
    if (!hasOwnFocus(dialog)) {
      focusTitle();
    }
    let last = document.activeElement;
    const remember = () => {
      last = document.activeElement;
    };
    const removal = new MutationObserver(() => {
      if (!dialog.contains(last) && document.activeElement === document.body) {
        focusTitle();
      }
    });
    dialog.addEventListener("focusin", remember);
    removal.observe(dialog, { childList: true, subtree: true });
    return () => {
      dialog.removeEventListener("focusin", remember);
      removal.disconnect();
    };
  }, [title]);
  return null;
};
/** react-aria owns focus containment and restoration; dismissal remains an explicit caller policy. */
export const Dialog = ({
  title,
  bodyRef,
  headingRef,
  headingId,
  closeInHeader = false,
  closeLabel,
  description,
  children,
  footer,
  headerEnd,
  titleIcon,
  identity,
  isOpen,
  isDismissable,
  onOpenChange,
  placement = "center",
  className = "",
  overlayClassName = "",
  navigationGuard,
  focusClose = false,
  anchorRef,
  scrollableBody = anchorRef !== undefined,
}: Props) => {
  const generatedTitleId = useId();
  const titleId = headingId ?? generatedTitleId;
  const descriptionId = useId();
  const titleRef = useRef<HTMLElement | null>(null);
  const attachTitle = useCallback(
    (node: HTMLElement | null) => {
      titleRef.current = node;
      headingRef?.(node);
    },
    [headingRef],
  );
  const contents = (
    <AriaDialog
      aria-labelledby={titleId}
      {...(description === undefined ? {} : { "aria-describedby": descriptionId })}
      data-navigation-guard={navigationGuard === true ? "" : undefined}
    >
      {({ close }) => (
        <DialogMemory>
          <div className="ui-dialog-header">
            <div className="ui-dialog-heading">
              <div className="ui-dialog-title-group">
                {titleIcon}
                <Heading
                  ref={attachTitle}
                  tabIndex={-1}
                  id={titleId}
                  slot="title"
                  className="ui-dialog-title"
                >
                  <bdi>{title}</bdi>
                </Heading>
              </div>
              {headerEnd}
              {closeInHeader ? (
                <Button aria-label={closeLabel} variant="quiet" compact onPress={close}>
                  <Icon name="close" />
                </Button>
              ) : null}
            </div>
            {identity}
            {description === undefined || anchorRef !== undefined ? null : (
              <p id={descriptionId}>{description}</p>
            )}
          </div>
          <div
            ref={bodyRef}
            className="ui-dialog-body"
            role={scrollableBody ? "group" : undefined}
            tabIndex={scrollableBody ? 0 : undefined}
            aria-labelledby={scrollableBody ? titleId : undefined}
          >
            {anchorRef !== undefined && description !== undefined ? (
              <p id={descriptionId}>{description}</p>
            ) : null}
            {children}
          </div>
          <DialogFooter
            dismissable={isDismissable && !closeInHeader}
            label={closeLabel}
            close={close}
            focusClose={focusClose}
          >
            {footer}
          </DialogFooter>
          <TitleFocus title={titleRef} />
        </DialogMemory>
      )}
    </AriaDialog>
  );
  if (anchorRef !== undefined) {
    return (
      <Popover
        triggerRef={anchorRef}
        isOpen={isOpen}
        isKeyboardDismissDisabled={!isDismissable}
        onOpenChange={(next) => {
          if (!next && isDismissable) {
            onOpenChange(false);
          }
        }}
        shouldCloseOnInteractOutside={() => isDismissable}
        placement="top start"
        className={["ui-dialog", "ui-completion-popover", className].filter(Boolean).join(" ")}
      >
        {contents}
      </Popover>
    );
  }
  return (
    <ModalOverlay
      className={`ui-dialog-overlay ui-dialog-overlay--${placement} ${overlayClassName}`}
      isOpen={isOpen}
      isDismissable={isDismissable}
      isKeyboardDismissDisabled={!isDismissable}
      onOpenChange={onOpenChange}
    >
      <Modal className={["ui-dialog", className].filter(Boolean).join(" ")}>{contents}</Modal>
    </ModalOverlay>
  );
};
