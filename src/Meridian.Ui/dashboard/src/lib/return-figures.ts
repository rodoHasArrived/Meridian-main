import type { PerformanceReturnFigure } from "@/types";

/** Older reports omit xirrStatus. Respect explicit ambiguity even if a stale rate is present. */
export function canShowReturn(figure: PerformanceReturnFigure): boolean {
  return (figure.status === "Reported" || figure.status === "ProForma")
    && (figure.xirrStatus == null || figure.xirrStatus === "Unique")
    && (figure.candidateRates?.length ?? 0) <= 1;
}
