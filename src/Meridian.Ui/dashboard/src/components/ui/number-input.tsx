import { type AriaAttributes, type ReactNode, useId, useState } from "react";
import { cn } from "@/lib/utils";
import { usesTrackedCaps } from "@/design-system/label-case";

export interface NumberInputProps extends AriaAttributes {
  value?: number;
  defaultValue?: number;
  onChange?: (value: number) => void;
  label?: ReactNode;
  min?: number;
  max?: number;
  step?: number;
  disabled?: boolean;
  placeholder?: string;
  error?: boolean;
  className?: string;
  id?: string;
}

/**
 * Numeric input with +/- steppers. Concrete: flat field, hairline border, mono value, 2px
 * corners; buttons clamp to `min`/`max`. Controlled via `value`, or uncontrolled via
 * `defaultValue`.
 */
export function NumberInput({
  value,
  defaultValue = 0,
  onChange,
  label,
  min,
  max,
  step = 1,
  disabled = false,
  placeholder,
  error = false,
  className,
  id,
  ...ariaProps
}: NumberInputProps) {
  const generatedId = useId();
  const fieldId = id ?? generatedId;
  const controlled = value !== undefined;
  const [internal, setInternal] = useState(defaultValue);
  const current = controlled ? value! : internal;

  const clamp = (next: number) => {
    let result = next;
    if (min !== undefined && result < min) result = min;
    if (max !== undefined && result > max) result = max;
    return result;
  };

  const commit = (next: number) => {
    const clamped = clamp(next);
    if (!controlled) {
      setInternal(clamped);
    }
    onChange?.(clamped);
  };

  return (
    <div className={className}>
      {label ? (
        <label htmlFor={fieldId} className={cn("mb-1.5 block text-xs font-semibold text-muted-foreground", usesTrackedCaps(label) && "type-label--caps")}>
          {label}
        </label>
      ) : null}
      <div
        className={cn(
          "financial-number-input flex h-9 items-center rounded-[var(--radius-button)] border bg-[var(--ws-surface-raised)]",
          "focus-within:border-[var(--interaction-focus)] focus-within:ring-2 focus-within:ring-[var(--interaction-focus)]",
          error ? "border-danger/60" : "border-border",
          disabled && "cursor-not-allowed opacity-55"
        )}
      >
        <button
          type="button"
          aria-label="Decrement"
          disabled={disabled || (min !== undefined && current <= min)}
          onClick={() => commit(current - step)}
          className="flex h-full w-8 items-center justify-center border-r border-border text-base font-semibold text-foreground transition-colors hover:bg-[var(--ws-row-hover)] focus:outline-hidden focus-visible:ring-2 focus-visible:ring-[var(--interaction-focus)] disabled:cursor-not-allowed disabled:opacity-50 [outline-offset:-2px]"
        >
          −
        </button>
        <input
          id={fieldId}
          type="number"
          inputMode="decimal"
          aria-invalid={error || undefined}
          {...ariaProps}
          value={current}
          min={min}
          max={max}
          step={step}
          disabled={disabled}
          placeholder={placeholder}
          onChange={(event) => commit(Number.parseFloat(event.target.value) || 0)}
          className="min-w-0 flex-1 bg-transparent px-2 text-center font-mono text-sm text-foreground focus:outline-hidden"
        />
        <button
          type="button"
          aria-label="Increment"
          disabled={disabled || (max !== undefined && current >= max)}
          onClick={() => commit(current + step)}
          className="flex h-full w-8 items-center justify-center border-l border-border text-base font-semibold text-foreground transition-colors hover:bg-[var(--ws-row-hover)] focus:outline-hidden focus-visible:ring-2 focus-visible:ring-[var(--interaction-focus)] disabled:cursor-not-allowed disabled:opacity-50 [outline-offset:-2px]"
        >
          +
        </button>
      </div>
    </div>
  );
}
