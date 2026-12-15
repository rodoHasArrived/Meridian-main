import { forwardRef, useId, type ReactNode, type TextareaHTMLAttributes } from "react";
import { cn } from "@/lib/utils";
import { usesTrackedCaps } from "@/design-system/label-case";

export interface TextAreaProps extends TextareaHTMLAttributes<HTMLTextAreaElement> {
  label?: ReactNode;
  error?: ReactNode;
}

/**
 * Multi-line text input. Concrete: flat field, hairline border with a hover-darkened rule and
 * teal focus ring, 2px corners; small-caps label and dim-red error line.
 */
export const TextArea = forwardRef<HTMLTextAreaElement, TextAreaProps>(
  ({ label, error, rows = 4, className, id, ...props }, ref) => {
    const uid = useId();
    const control = (
      <textarea
        ref={ref}
        id={id ?? uid}
        rows={rows}
        aria-invalid={error ? true : undefined}
        className={cn(
          "w-full rounded-[var(--radius-button)] border bg-[var(--ws-surface-raised)] px-2.5 py-2 text-sm leading-relaxed text-foreground placeholder:text-muted-foreground/70",
          "transition-colors duration-150 focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-[var(--interaction-focus)]",
          "disabled:cursor-not-allowed disabled:opacity-55",
          "resize-y",
          error ? "border-danger/60 focus-visible:ring-[var(--interaction-focus)]" : "border-border hover:border-[var(--ws-border-hover)] focus-visible:border-[var(--interaction-focus)]",
          className
        )}
        {...props}
        aria-describedby={[props["aria-describedby"], error && uid + "-error"].filter(Boolean).join(" ") || undefined}
      />
    );

    if (!label && !error) {
      return control;
    }

    return (
      <div className="block">
        {label ? (
          <label htmlFor={id ?? uid} className={cn("mb-1.5 block text-xs font-semibold text-muted-foreground", usesTrackedCaps(label) && "type-label--caps")}>
            {label}
          </label>
        ) : null}
        {control}
        {error ? <span id={uid + "-error"} role="alert" className="mt-1.5 block text-xs leading-5 text-danger">{error}</span> : null}
      </div>
    );
  }
);

TextArea.displayName = "TextArea";
