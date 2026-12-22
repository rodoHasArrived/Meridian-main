import type { HTMLAttributes } from "react";
import { LocalDateText } from "@/components/ui/local-date-text";
import { TimeText } from "@/components/ui/time-text";
import { LocalDate, utcDayOfInstant } from "@/lib/local-date";

export interface AsOfTextProps extends Omit<HTMLAttributes<HTMLElement>, "children"> {
  /** An economic "as of": a calendar day ("YYYY-MM-DD") or an ISO instant, as the contract sends it. */
  value: string | null | undefined;
}

/**
 * An "as of" value that a contract sends either as a calendar day or as an instant. A day, or an
 * instant at exactly 00:00:00 UTC (an economic date carried as an instant), renders as that UTC day
 * through `LocalDateText`; any other instant renders through `TimeText` to the second, so a time of
 * day is never dropped. Anything else renders as given. Use `LocalDateText` or `TimeText` directly
 * when the field's type is known.
 */
export function AsOfText({ value, ...rest }: AsOfTextProps) {
  const text = value?.trim() ?? "";
  if (LocalDate.fromISO(text)) {
    return <LocalDateText {...rest} value={text} />;
  }
  const instant = text === "" ? Number.NaN : Date.parse(text);
  if (Number.isNaN(instant)) {
    return <span {...rest}>{value}</span>;
  }
  if (instant % 86_400_000 === 0) {
    return <LocalDateText {...rest} value={utcDayOfInstant(instant)} fallback={value} />;
  }
  return <TimeText {...rest} value={text} fallback={value} precision="second" />;
}
