import { DatabaseZap, KeyRound, RadioTower, RefreshCcw, ShieldCheck, TimerReset, type LucideIcon } from "lucide-react";
import { Link } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { PROVIDER_SETUP_ELSEWHERE } from "@/screens/data-screen.provider-setup.catalog";
import type { ProviderSetupNextActionState } from "@/screens/data-screen.provider-setup.types";

/** Names the sources that this dialog cannot set up, and where to set them up. */
export function ProviderSetupElsewhere() {
  return (
    <section aria-label="Sources set up elsewhere" className="text-xs leading-5 text-muted-foreground">
      <p>Not in this list:</p>
      <ul className="mt-1 list-disc space-y-1 pl-5">
        {PROVIDER_SETUP_ELSEWHERE.map((source) => (
          <li key={source.id} className="[overflow-wrap:anywhere]">
            <span className="font-medium text-foreground">{source.label}.</span> {source.detail}
          </li>
        ))}
      </ul>
    </section>
  );
}

export function ProviderSetupNextAction({
  action,
  onNavigate
}: {
  action: ProviderSetupNextActionState;
  onNavigate: () => void;
}) {
  const Icon = providerSetupNextActionIcons[action.id];

  return (
    <Button asChild variant={action.variant} size="sm" className="justify-start">
      <Link to={action.href} aria-label={action.ariaLabel} onClick={onNavigate}>
        <Icon className="h-4 w-4" aria-hidden="true" />
        {action.label}
      </Link>
    </Button>
  );
}

const providerSetupNextActionIcons: Record<ProviderSetupNextActionState["id"], LucideIcon> = {
  "live-quotes": RadioTower,
  backfill: TimerReset,
  readiness: ShieldCheck,
  "security-master": DatabaseZap,
  "plaid-link": KeyRound,
  "plaid-transfers": RefreshCcw
};
