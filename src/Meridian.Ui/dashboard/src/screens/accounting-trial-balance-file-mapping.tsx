/**
 * Account pairings for Trial balance file. A general ledger numbers its accounts its own way, so
 * accounts that do not share a code are compared only after someone pairs and certifies them.
 */
import { useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { certifyTrialBalanceMapping, type TrialBalanceFileRow, type TrialBalanceScope } from "@/lib/api/trial-balance-file.api";
import { formatTimestamp, pluralizeCount } from "@/lib/format";
import {
  buildPairingView,
  currentMapping,
  describeTrialBalanceError,
  mappingToCertify,
  pairsEqual,
  pairsFromMapping,
  suggestPairs,
  type TrialBalanceError
} from "@/screens/accounting-trial-balance-file.view-model";
import type { AccountingSystemReconciliationSummary, ExternalGlMappingProfile } from "@/types";

type PairedRow = ReturnType<typeof buildPairingView>["paired"][number];

export function TrialBalanceMappingSection({ scope, profiles, fileRows, reconciliation, onCertified }: {
  scope: TrialBalanceScope;
  profiles: ExternalGlMappingProfile[];
  /** Rows of the accepted file being compared. */
  fileRows: TrialBalanceFileRow[];
  /** Null when the comparison failed; the pairings can still be corrected. */
  reconciliation: AccountingSystemReconciliationSummary | null;
  onCertified: () => void;
}) {
  const existing = currentMapping(profiles);
  const saved = pairsFromMapping(existing);
  const [pairs, setPairs] = useState(saved);
  const [reference, setReference] = useState("");
  const [reviewed, setReviewed] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<TrialBalanceError | null>(null);

  const view = buildPairingView(fileRows, reconciliation, saved, pairs);
  const suggestions = suggestPairs(view.unpaired, view.candidates);
  const suggestionCount = Object.keys(suggestions).length;
  // Two Meridian accounts on one external account collapse to one pair here, so saving corrects that profile.
  const collapsed = Object.keys(existing?.accountMappings ?? {}).length !== Object.keys(saved).length;
  const changed = collapsed || !pairsEqual(saved, pairs);
  const change = (next: Record<string, string>) => { setPairs(next); setReviewed(false); setError(null); };
  const blocker = !changed ? "Pair or unpair an account first."
    : !reference.trim() ? "Enter the review reference."
      : !reviewed ? "Confirm that you checked the pairings." : null;

  const certify = async () => {
    setBusy(true);
    setError(null);
    try {
      const { profile, evidence } = mappingToCertify(scope, existing, pairs, reference);
      const result = await certifyTrialBalanceMapping(scope, profile, evidence);
      if (result.certificationState !== "Certified" && Object.keys(pairs).length > 0) {
        setError({ title: "The pairings were saved as a draft", detail: "Meridian did not accept the review reference, so the comparison does not use them.", retryable: false });
        return;
      }
      onCertified();
    } catch (failure) {
      setError(describeTrialBalanceError(failure, "certify"));
    } finally {
      setBusy(false);
    }
  };

  const pairedColumns: DenseDataTableColumn<PairedRow>[] = [
    { id: "external", label: "Account in the file", rowHeader: true, render: ({ row, externalId }) => row ? `${row.accountCode} ${row.accountName}` : `${externalId} (not in this file)` },
    { id: "meridian", label: "Meridian account", render: ({ meridian }) => meridian },
    { id: "action", label: "Action", render: ({ externalId, meridian }) => (
      <Button size="sm" variant="ghost" disabled={busy} disabledReason="The pairings are being saved." aria-label={`Unpair ${meridian}`}
        onClick={() => change(Object.fromEntries(Object.entries(pairs).filter(([id]) => id !== externalId)))}>Unpair</Button>
    ) }
  ];
  const unpairedColumns: DenseDataTableColumn<TrialBalanceFileRow>[] = [
    { id: "account", label: "Account in the file", rowHeader: true, render: (row) => `${row.accountCode} ${row.accountName}` },
    { id: "type", label: "Type", render: (row) => row.accountType },
    { id: "pair", label: "Meridian account", render: (row) => (
      <Select aria-label={`Meridian account for ${row.accountCode}`} value="" placeholder={view.candidates.length > 0 ? "Choose an account" : "No unpaired Meridian account"}
        disabled={busy || view.candidates.length === 0} onChange={(event) => change({ ...pairs, [row.externalAccountId]: event.target.value })}>
        {view.candidates.map((account) => <option key={account} value={account}>{account}</option>)}
      </Select>
    ) }
  ];

  return (
    <Card>
      <CardHeader>
        <CardTitle>Account pairings</CardTitle>
        <CardDescription>
          Accounts with the same code are compared automatically. Pair the others here, one to one. Pairings change only this comparison, not either ledger.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        {existing ? (
          <p className="text-xs text-muted-foreground">
            {existing.certificationState === "Certified" ? "Certified" : "Saved as a draft, so not used in the comparison. Last changed"} {formatTimestamp(existing.updatedAtUtc)}.
          </p>
        ) : null}
        {collapsed ? <StatusBanner tone="warning" title="Two Meridian accounts were paired with one account in the file"
          detail="The comparison cannot use that. Check the pairings below and certify them again." /> : null}
        {view.unpaired.length > 0 ? (
          <>
            <DenseDataTable ariaLabel="Accounts to pair" caption={`${pluralizeCount(view.unpaired.length, "account")} in the file without a Meridian account`}
              rows={view.unpaired} getRowId={(row) => row.externalAccountId} emptyText="Every account is paired." columns={unpairedColumns} />
            {suggestionCount > 0 ? (
              <div><Button size="sm" variant="outline" disabled={busy} disabledReason="The pairings are being saved." onClick={() => change({ ...pairs, ...suggestions })}>
                Pair {pluralizeCount(suggestionCount, "account")} with the same name
              </Button></div>
            ) : null}
          </>
        ) : <p className="text-sm text-muted-foreground">Every account in the file has a Meridian account.</p>}
        {view.paired.length > 0 ? (
          <DenseDataTable ariaLabel="Paired accounts" caption="Paired accounts" rows={view.paired} getRowId={(row) => row.externalId}
            emptyText="No accounts are paired." columns={pairedColumns} />
        ) : null}
        {changed ? (
          <form aria-label="Certify pairings" className="flex flex-col gap-3 rounded-md border border-border p-3" onSubmit={(event) => { event.preventDefault(); void certify(); }}>
            <div className="flex max-w-md flex-col gap-1.5">
              <Label htmlFor="tb-mapping-reference">Review reference</Label>
              <Input id="tb-mapping-reference" value={reference} disabled={busy} placeholder="Ticket, memo or document that records the review"
                onChange={(event) => setReference(event.target.value)} />
            </div>
            <Checkbox checked={reviewed} disabled={busy} onCheckedChange={setReviewed} label="I checked that each pair is the same account in both ledgers." />
            {error ? <StatusBanner role="alert" tone="danger" title={error.title} detail={error.detail} /> : null}
            <div className="flex flex-wrap gap-2">
              <Button size="sm" type="submit" busy={busy} busyLabel="Certifying…" disabled={blocker !== null} disabledReason={blocker ?? undefined}>Certify and compare again</Button>
              <Button size="sm" type="button" variant="ghost" disabled={busy} disabledReason="The pairings are being saved." onClick={() => change(saved)}>Discard changes</Button>
            </div>
          </form>
        ) : null}
      </CardContent>
    </Card>
  );
}
