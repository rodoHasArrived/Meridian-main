import { bondDecimalText } from "@/lib/bond-decimal-format";
import type { SecurityCurvePoint } from "@/types/security-curves.types";

export interface ComparedPillar { date: string; inspect: string; compare: string; tenor: string }

export function comparePillars(left: readonly SecurityCurvePoint[], right: readonly SecurityCurvePoint[]): ComparedPillar[] {
  // Published dates are unique. Keep the first match even for duplicate wire rows.
  function index(points: readonly SecurityCurvePoint[]) {
    const byDate = new Map<string, SecurityCurvePoint>();
    for (const point of points) {
      if (!byDate.has(point.date)) byDate.set(point.date, point);
    }
    return byDate;
  }

  const inspect = index(left);
  const compare = index(right);
  const dates = new Set(inspect.keys());
  for (const date of compare.keys()) dates.add(date);
  return [...dates].sort().map((date) => {
    const a = inspect.get(date);
    const b = compare.get(date);
    return {
      date,
      inspect: a ? bondDecimalText(a.value) : "Absent",
      compare: b ? bondDecimalText(b.value) : "Absent",
      tenor: a?.tenor ?? b?.tenor ?? "—"
    };
  });
}
