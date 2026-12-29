import { Button } from "@/components/ui/button";

/** Keep mounted forms, live evidence and confirmation state intact when moving between steps. */
export function focusWorkflowSection(id: string) {
  const target = document.getElementById(id);
  target?.focus({ preventScroll: true });
  target?.scrollIntoView?.({ block: "start" });
}

export function WorkflowJumps({ label, destinations }: {
  label: string;
  destinations: Record<string, string>;
}) {
  return <nav aria-label={label} className="flex flex-wrap gap-1">
    {Object.entries(destinations).map(([id, title]) =>
      <Button type="button" key={id} size="sm" variant="outline" aria-controls={id}
        onClick={() => focusWorkflowSection(id)}>{title}</Button>)}
  </nav>;
}
