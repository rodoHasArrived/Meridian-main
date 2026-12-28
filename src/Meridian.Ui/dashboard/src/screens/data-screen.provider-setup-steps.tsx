import { Badge } from "@/components/ui/badge";
import { cn } from "@/lib/utils";
import type { ProviderSetupWorkflowStepState } from "@/screens/data-screen.view-model";

export function ProviderSetupWorkflowSteps({ steps }: { steps: ProviderSetupWorkflowStepState[] }) {
  return (
    <div
      className="rounded-lg border border-border/70 bg-secondary/25 px-3 py-3"
      role="region"
      aria-label="Data integration workflow"
    >
      <div className="eyebrow-label eyebrow-label--sentence">Data integration flow</div>
      <ol className="mt-3 grid gap-2 sm:grid-cols-2">
        {steps.map((step) => (
          <li
            key={step.id}
            className={cn(
              "rounded-md border px-3 py-2",
              step.status === "complete"
                ? "border-success/35 bg-success/10"
                : step.status === "current"
                  ? "border-primary/40 bg-primary/[0.08]"
                  : "border-border/70 bg-background/40"
            )}
          >
            <div className="flex items-center justify-between gap-2">
              <span className="text-sm font-medium">{step.label}</span>
              <Badge
                variant={step.status === "complete" ? "success" : step.status === "current" ? "default" : "outline"}
              >
                {step.statusLabel}
              </Badge>
            </div>
            <p className="mt-1 text-xs leading-5 text-muted-foreground">{step.description}</p>
          </li>
        ))}
      </ol>
    </div>
  );
}
