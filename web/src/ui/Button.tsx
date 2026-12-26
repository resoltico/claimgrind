import "./button.css";
import { ButtonControl, type ButtonControlProps } from "./ButtonControl";

export type ButtonProps = Omit<ButtonControlProps, "className"> & {
  className?: string;
  variant?: "primary" | "secondary" | "quiet" | "danger";
  compact?: boolean;
  /** Can't be pressed for the moment. Unlike a disabled button it keeps the focus. */
  isWaiting?: boolean;
};

export const Button = ({
  className = "",
  variant = "primary",
  compact = false,
  type = "button",
  isWaiting = false,
  onPress,
  ...props
}: ButtonProps) => (
  <ButtonControl
    {...props}
    type={isWaiting ? "button" : type}
    {...(isWaiting ? { "aria-disabled": true } : {})}
    {...(isWaiting || onPress === undefined ? {} : { onPress })}
    className={["ui-button", `ui-button--${variant}`, compact && "ui-button--compact", className]
      .filter(Boolean)
      .join(" ")}
  />
);
