import { Button } from "@/components/ui/button";
import "@/styles/review-workbench.css";

export interface ReviewOption<T extends string> {
  id: T;
  label: string;
  count: number;
  urgent?: boolean;
}

/** Counts describe the current search before applying this one filter. */
export function ReviewFilters<T extends string>({ label, value, options, onChange, incomplete }: {
  label: string;
  value: T;
  options: ReviewOption<T>[];
  onChange: (id: T) => void;
  incomplete?: boolean;
}) {
  return <div className="review-filters" role="group" aria-label={label}>
    {options.map(item => <Button key={item.id} type="button" size="sm" variant="ghost"
      aria-pressed={item.id === value}
      data-urgent={item.urgent && item.count > 0 || undefined}
      onClick={() => onChange(item.id)}>
      {item.label}
      <span className="review-count">{incomplete && !item.count ? "Unknown" : item.count}</span>
    </Button>)}
    {incomplete && <span className="text-xs text-muted-foreground">Partial counts</span>}
  </div>;
}
