import { cloneElement, isValidElement, useId, type AriaAttributes, type ReactNode } from "react";
import { CalendarField } from "./date-field";
import { DatePicker } from "./date-picker";
import { DateRangePicker } from "./date-range-picker";
import { Input } from "./input";
import { Select } from "./select";
import { NumberInput } from "./number-input";
import { TextArea } from "./text-area";
import { joinDescribedByIds } from "./field-support";
import { usesTrackedCaps } from "@/design-system/label-case";
import { cn } from "@/lib/utils";

type GridColumns = 1 | 2 | 3;
type GridSpan = 1 | 2 | 3;

const gridColumns: Record<GridColumns, string> = {
  1: "grid-cols-1",
  2: "grid-cols-1 md:grid-cols-2",
  3: "grid-cols-1 md:grid-cols-3"
};

const gridSpans: Record<GridSpan, string> = {
  1: "",
  2: "md:col-span-2",
  3: "md:col-span-3"
};

export interface FormGridProps extends React.HTMLAttributes<HTMLDivElement> {
  columns?: GridColumns;
}

export function FormGrid({ className, columns = 2, ...props }: FormGridProps) {
  return <div className={cn("financial-form-grid grid gap-x-5 gap-y-3.5", gridColumns[columns], className)} {...props} />;
}

export const Form = FormGrid;

export interface FormRowProps extends React.HTMLAttributes<HTMLDivElement> {
  error?: ReactNode;
  hint?: ReactNode;
  horizontal?: boolean;
  disabledReason?: ReactNode;
  label?: ReactNode;
  labelFor?: string;
  span?: GridSpan;
}

export function FormRow({
  children,
  className,
  error,
  hint,
  horizontal = false,
  disabledReason,
  label,
  labelFor,
  span = 1,
  ...props
}: FormRowProps) {
  const uid = useId();
  const support = error || hint;
  // A composite row can contain multiple controls and supplies its own labelling.
  const single = isValidElement<AriaAttributes & { id?: string; required?: boolean }>(children)
    && (children.type === Input || children.type === Select || children.type === CalendarField ||
        children.type === DatePicker || children.type === DateRangePicker || children.type === TextArea || children.type === NumberInput ||
        children.type === "input" || children.type === "select" || children.type === "textarea")
    ? children : null;
  const targetId = single?.props.id ?? labelFor ?? uid;
  // A caller may already point at a named hint or error inside the support paragraph.
  const linked = (node: ReactNode, suffix: string) => {
    if (!node) return null;
    const id = isValidElement<{ id?: string }>(node) ? node.props.id : null;
    return id && single?.props["aria-describedby"]?.split(/\s+/).includes(id) ? null : uid + suffix;
  };
  const field = single ? cloneElement(single, {
    id: targetId,
    ...(error ? { "aria-invalid": true } : {}),
    "aria-describedby": joinDescribedByIds(single.props["aria-describedby"], linked(support, "-support"),
      linked(disabledReason, "-reason"))
  }) : children;
  return (
    <div
      className={cn(
        "financial-form-row min-w-0",
        horizontal ? "grid gap-2 md:grid-cols-[7.5rem_minmax(0,1fr)] md:items-start" : "grid gap-1.5",
        gridSpans[span],
        className
      )}
      {...props}
    >
      {label ? (
        <label htmlFor={single ? targetId : labelFor} className={cn("type-label pt-1 text-muted-foreground", usesTrackedCaps(label) && "type-label--caps")}>
          {label}{single?.props.required && <span className="financial-field-required" aria-hidden="true" />}
        </label>
      ) : null}
      <div className="min-w-0">
        {field}
        {support ? <p id={uid + "-support"} role={error ? "alert" : undefined}
          className={cn("mt-1 text-xs leading-5", error ? "text-danger" : "text-muted-foreground")}>{support}</p> : null}
        {disabledReason ? <p id={uid + "-reason"} className="mt-1 text-xs leading-5 text-muted-foreground">{disabledReason}</p> : null}
      </div>
    </div>
  );
}

export function FormDivider({ className, ...props }: React.HTMLAttributes<HTMLDivElement>) {
  return <div className={cn("h-px bg-border", className)} {...props} />;
}

export function FormSectionLabel({ className, children, ...props }: React.HTMLAttributes<HTMLDivElement>) {
  return (
    <div
      className={cn("type-label border-b border-border pb-2 text-muted-foreground", usesTrackedCaps(children) && "type-label--caps", className)}
      {...props}
    >
      {children}
    </div>
  );
}
