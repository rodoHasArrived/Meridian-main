/** Offers the column whose heading matches a known name for a field. Nothing changes until the operator picks it. */
import { Button } from "@/components/ui/button";
import type { LedgerColumnSuggestion } from "@/lib/journal-file-import-api";

export function ColumnSuggestion({ field, label, suggestions, headers, value, onUse }: {
  field: string;
  label: string;
  suggestions: readonly LedgerColumnSuggestion[] | undefined;
  headers: readonly string[];
  /** The column in use. One that this file has needs no suggestion. */
  value: string;
  onUse: (column: string) => void;
}) {
  if (headers.some((header) => header.toLowerCase() === value.toLowerCase())) return null;
  const columns = suggestions?.find((suggestion) => suggestion.field === field)?.columns.filter((column) => headers.includes(column)) ?? [];
  if (columns.length === 0) return null;
  if (columns.length > 1) return <p className="text-xs text-muted-foreground">Could be {columns.join(" or ")}.</p>;
  return (
    <div>
      <Button type="button" size="sm" variant="ghost" aria-label={`Use ${columns[0]} for ${label}`} onClick={() => onUse(columns[0]!)}>Use {columns[0]}</Button>
    </div>
  );
}
