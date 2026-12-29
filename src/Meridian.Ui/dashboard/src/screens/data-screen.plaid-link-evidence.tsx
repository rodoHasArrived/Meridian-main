import { Badge } from "@/components/ui/badge";
import { TechnicalDetails } from "@/components/ui/technical-details";
import type { ProviderSetupInstitutionSearchState } from "./data-screen.provider-setup.types";

type LinkEvidence = NonNullable<ProviderSetupInstitutionSearchState["linkedEvidence"]>;

export function PlaidLinkEvidence({ evidence }: { evidence: LinkEvidence }) {
  const { pendingMapping, institutionName, accounts } = evidence;
  return (
    <div
      className={pendingMapping
        ? "mt-3 rounded-md border border-warning/30 bg-warning/10 px-3 py-3 text-xs leading-5 text-[var(--severity-action-fg)]"
        : "mt-3 rounded-md border border-success/30 bg-success/10 px-3 py-3 text-xs leading-5 text-[var(--severity-ready-fg)]"}
      role="status"
      aria-label={pendingMapping ? "Plaid accounts awaiting mapping" : "Plaid linked account evidence"}
    >
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="break-words font-medium">{institutionName}{pendingMapping ? "" : " linked"}</div>
        <Badge variant={pendingMapping ? "warning" : "success"}>{evidence.accountCountLabel}</Badge>
      </div>
      {pendingMapping ? (
        <p className="mt-2">Ask the host administrator to verify and map these accounts. An authorized operator must then approve the mapping.</p>
      ) : null}
      <dl className="mt-2 grid gap-2 text-foreground sm:grid-cols-2">
        <div className="sm:col-span-2"><dt className="text-muted-foreground">Item ID</dt><dd className="select-all break-all font-mono">{evidence.itemId}</dd></div>
        <div><dt className="text-muted-foreground">Status</dt><dd>{evidence.status}</dd></div>
        <div><dt className="text-muted-foreground">Request</dt><dd className="select-all break-all font-mono">{evidence.requestId ?? "Recorded"}</dd></div>
      </dl>
      {accounts.length > 0 ? (
        <ul className="mt-3 grid gap-2" aria-label={pendingMapping ? "Unmapped Plaid accounts" : "Linked Plaid accounts"}>
          {accounts.map(account => (
            <li key={account.id} className="rounded-md border border-border bg-background/65 px-3 py-2 text-foreground">
              <div className="break-words font-medium">{account.name}</div>
              {account.detail ? <div className="mt-1 text-muted-foreground">{account.detail}</div> : null}
              {pendingMapping ? (
                <TechnicalDetails label="Plaid account ID" className="mt-2">
                  <code className="select-all break-all">{account.id}</code>
                </TechnicalDetails>
              ) : !account.detail ? <code className="break-all">{account.id}</code> : null}
            </li>
          ))}
        </ul>
      ) : null}
    </div>
  );
}
