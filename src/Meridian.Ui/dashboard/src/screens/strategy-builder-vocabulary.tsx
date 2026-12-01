// Searchable reference for everything an expression may use. Choosing an entry inserts it at the
// cursor of the expression field the operator last worked in.
import { useId, useMemo, useState } from "react";
import { Search } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { pluralizeCount } from "@/lib/format";
import type { StrategyBuilderCatalog } from "@/types";
import { buildVocabularyGroups, type VocabularyEntry } from "@/screens/strategy-builder-screen.view-model";

interface VocabularyPanelProps {
  catalog: StrategyBuilderCatalog | null;
  error: string | null;
  /** Path of the expression field an entry would be inserted into, if any. */
  focusedExpression: string | null;
  onInsert: (entry: VocabularyEntry) => void;
}

export function StrategyBuilderVocabulary({ catalog, error, focusedExpression, onInsert }: VocabularyPanelProps) {
  const [query, setQuery] = useState("");
  const searchId = useId();
  const groups = useMemo(() => buildVocabularyGroups(catalog, query), [catalog, query]);
  const total = groups.reduce((count, group) => count + group.entries.length, 0);

  return (
    <Card role="region" aria-label="Vocabulary reference" className="min-w-0" data-testid="strategy-builder-vocabulary">
      <CardHeader>
        <CardTitle>Vocabulary</CardTitle>
        <CardDescription>
          {focusedExpression
            ? <>Choose an entry to insert it into <code className="font-mono text-foreground">{focusedExpression}</code>.</>
            : "Click into an expression field, then choose an entry to insert it at the cursor."}
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-3 p-4">
        <div>
          <label htmlFor={searchId} className="mb-1 block text-xs font-medium text-muted-foreground">Search vocabulary</label>
          <Input id={searchId} type="search" value={query} placeholder="rolling, close, zscore"
            leadingIcon={<Search className="h-4 w-4" />} onChange={(event) => setQuery(event.target.value)} />
        </div>
        {error ? <p role="alert" className="text-sm text-danger">{error}</p> : null}
        {!catalog && !error ? <p className="text-sm text-muted-foreground">Loading the vocabulary.</p> : null}
        {catalog ? (
          <p className="text-xs text-muted-foreground" aria-live="polite">
            {total === 0 ? "Nothing matches that search." : pluralizeCount(total, "entry", { plural: "entries" })}
          </p>
        ) : null}
        <div className="max-h-[70vh] space-y-4 overflow-y-auto pr-1">
          {groups.map((group) => (
            <section key={group.id} aria-label={group.title}>
              <h4 className="mb-1 text-xs font-semibold text-muted-foreground">{group.title}</h4>
              {group.note ? <p className="mb-1 text-xs leading-5 text-muted-foreground">{group.note}</p> : null}
              <ul className="space-y-1">
                {group.entries.map((entry) => (
                  <li key={entry.id}>
                    <button
                      type="button"
                      aria-label={`Insert ${entry.name}`}
                      aria-describedby={`${searchId}-${entry.id}`}
                      className="w-full min-w-0 rounded-[var(--radius-button)] border border-transparent px-2 py-1.5 text-left hover:border-border hover:bg-[var(--ws-row-hover)] focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-[var(--interaction-focus)]"
                      onClick={() => onInsert(entry)}
                    >
                      <span className="flex flex-wrap items-center gap-2">
                        <code className="break-all font-mono text-sm text-foreground">{entry.signature}</code>
                        {entry.seriesOnly ? <Badge variant="outline">Series only</Badge> : null}
                      </span>
                      <span id={`${searchId}-${entry.id}`} className="mt-0.5 block text-xs leading-5 text-muted-foreground">
                        {entry.seriesOnly ? `${entry.description} Usable only inside a series expression.` : entry.description}
                      </span>
                    </button>
                  </li>
                ))}
              </ul>
            </section>
          ))}
        </div>
      </CardContent>
    </Card>
  );
}
