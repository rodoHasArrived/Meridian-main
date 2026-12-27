import { Component, lazy, Suspense, useState, type ReactNode } from "react";
import { CloudOff } from "lucide-react";
import { useNavigate } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { HOST_RECHECK_INTERVAL_MS, type useWorkstationOperator } from "@/hooks/use-workstation-operator";
import { formatTimestamp } from "@/lib/format";
import { strategyDraftOwner, StrategyDraftOwnerContext } from "@/lib/strategy-draft-storage";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";

/** The one import of the builder's code, so the offline view reuses what the shell already loaded. */
export const importStrategyBuilder = () => import("@/screens/strategy-builder-screen");

const StrategyBuilderOfflineScreen = lazy(() => importStrategyBuilder().then((module) => ({ default: module.StrategyBuilderOfflineScreen })));

export interface HostUnreachableGateProps {
  operator: Pick<ReturnType<typeof useWorkstationOperator>, "username" | "companyId" | "lastVerifiedAt" | "verify">;
}

/**
 * Shown while the host cannot be reached. Without the host nobody can say who is signed in or
 * whether a figure is current, so figures and actions stay hidden. The operator's own strategy
 * drafts live on this browser and can still be worked on.
 */
export function HostUnreachableGate({ operator }: HostUnreachableGateProps) {
  const navigate = useNavigate();
  const [drafting, setDrafting] = useState(false);
  const draftOwner = strategyDraftOwner(operator.username, operator.companyId);

  return (
    <main className="min-w-0 space-y-6 p-4" aria-labelledby="host-unreachable-title">
      <section role="alert" className="max-w-3xl space-y-2 rounded-[2px] border border-border border-l-[3px] border-l-warning bg-warning/10 px-3.5 py-3 text-sm">
        <h1 id="host-unreachable-title" className="flex items-center gap-2 font-semibold text-foreground">
          <CloudOff className="h-4 w-4 text-warning" aria-hidden="true" />
          The Meridian host cannot be reached
        </h1>
        <p className="leading-5 text-foreground">
          {operator.lastVerifiedAt ? `It last answered at ${formatTimestamp(operator.lastVerifiedAt)}. ` : ""}
          Figures, approvals and trading stay hidden until it answers again. If you had just submitted something, check its
          status when the workspace returns before sending it again.
        </p>
        <p className="leading-5 text-muted-foreground">
          Meridian tries again every {HOST_RECHECK_INTERVAL_MS / 1000} seconds and reopens the workspace by itself.
        </p>
      </section>
      <div className="flex flex-wrap gap-2">
        <Button type="button" onClick={() => { void operator.verify(); }}>Try again now</Button>
        {draftOwner && !drafting ? (
          <Button type="button" variant="outline" onClick={() => {
            setDrafting(true);
            // The workspace reopens on this route, so the builder picks the draft up where it was left.
            navigate(WORKSTATION_ROUTE_CATALOG.strategyBuilder);
          }}>
            Work on strategy drafts offline
          </Button>
        ) : null}
      </div>
      {drafting ? (
        <OfflineLoadBoundary>
          <Suspense fallback={<p role="status" className="text-sm text-muted-foreground">Opening your drafts.</p>}>
            <StrategyDraftOwnerContext.Provider value={draftOwner}>
              <StrategyBuilderOfflineScreen />
            </StrategyDraftOwnerContext.Provider>
          </Suspense>
        </OfflineLoadBoundary>
      ) : null}
    </main>
  );
}

class OfflineLoadBoundary extends Component<{ children: ReactNode }, { failed: boolean }> {
  state = { failed: false };

  static getDerivedStateFromError() {
    return { failed: true };
  }

  render() {
    return this.state.failed ? (
      <p role="alert" className="max-w-3xl text-sm text-foreground">
        The drafts editor could not be opened, because this browser had not loaded it before the host became unreachable. Drafts
        already kept on this browser are not affected.
      </p>
    ) : this.props.children;
  }
}
