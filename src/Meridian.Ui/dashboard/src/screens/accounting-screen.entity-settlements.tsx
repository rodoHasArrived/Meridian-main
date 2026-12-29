import { useState } from "react";
import { Button } from "@/components/ui/button";
import { FormGrid } from "@/components/ui/form";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { entityOperationEndpoints as endpoints } from "@/lib/api/entity-operations.api";
import { formatTimestamp } from "@/lib/format";
import type { EntityOperationScope } from "@/types/entity-operations";
import type { IntercompanyBalanceConfirmation, IntercompanyConfirmationParty } from "@/types/intercompany-confirmations";
import type {
  IntercompanySettlementAction, IntercompanySettlementActionResult, IntercompanySettlementDraftResult, IntercompanySettlementInstruction
} from "@/types/intercompany-settlements";
import { EntityOperationTable, MutationFeedback, OperationError, OperationField, useEntityData, useEntityMutation } from "./accounting-screen.entity-operations.shared";

const statusText: Record<IntercompanySettlementInstruction["status"], string> = {
  Proposed: "Awaiting approval", ApprovedByPartyOne: "Party one approved", ApprovedByPartyTwo: "Party two approved",
  Approved: "Approved by both sides · drafts in journal review", Rejected: "Rejected", Cancelled: "Cancelled"
};

const amountPattern = "[0-9]+(\\.[0-9]+)?";

function isCrossCompany(item: { partyOneCompanyId?: string | null; partyTwoCompanyId?: string | null }) {
  return Boolean(item.partyOneCompanyId || item.partyTwoCompanyId) && item.partyOneCompanyId !== item.partyTwoCompanyId;
}

function draftSummary(result: IntercompanySettlementDraftResult | null) {
  if (!result) return "";
  const drafted = result.drafts.map((item) => `${item.party === "PartyOne" ? "party one" : "party two"} journal ${item.journalEntryId}${item.alreadyRetained ? " (already retained)" : ""}`);
  return [drafted.length ? `Drafts in journal review: ${drafted.join("; ")}.` : "No draft was prepared.", ...result.skipped].join(" ");
}

/**
 * Settlement of a confirmed reciprocal balance for the selected book (ADR-039). A settlement pins the confirmed balance
 * and is approved by each side through its own book, never by its proposer. Approval prepares one ordinary journal draft
 * per side the caller holds, clearing the intercompany account against the named offset account; a reviewer approves
 * and posts each draft in the journal workbench. Nothing is posted here.
 */
export function EntitySettlements({ scope, confirmations, onChanged }: {
  scope: EntityOperationScope; confirmations: IntercompanyBalanceConfirmation[]; onChanged: () => void;
}) {
  const confirmed = confirmations.filter((item) => item.status === "Confirmed");
  const [selected, setSelected] = useState("");
  const [amount, setAmount] = useState("");
  const [settlementDate, setSettlementDate] = useState("");
  const [partyOneOffset, setPartyOneOffset] = useState("");
  const [partyTwoOffset, setPartyTwoOffset] = useState("");
  const [reason, setReason] = useState("");
  const confirmation = confirmed.find((item) => item.confirmationId === selected) ?? confirmed[0];
  const list = useEntityData<IntercompanySettlementInstruction[]>(confirmation ? endpoints.settlementList(confirmation.accountingArrangementId) : null);
  const mutation = useEntityMutation();
  const [drafted, setDrafted] = useState("");
  const book = scope.book.ledgerBookId;
  const side = (item: { partyOne: { ledgerBookId: string } }): IntercompanyConfirmationParty => item.partyOne.ledgerBookId === book ? "PartyOne" : "PartyTwo";
  const ready = Boolean(confirmation && new RegExp(`^${amountPattern}$`).test(amount.trim()) && Number(amount) > 0
    && (partyOneOffset.trim() || partyTwoOffset.trim()));
  if (!confirmed.length) return null;

  async function propose() {
    if (!confirmation) return;
    const command = { confirmationId: confirmation.confirmationId, expectedConfirmationVersion: confirmation.version,
      expectedBalanceDigest: confirmation.balanceDigest, amount: amount.trim(), currency: confirmation.partyOne.transactionCurrency,
      settlementDate: settlementDate || confirmation.asOf, partyOneOffsetAccountNodeId: partyOneOffset.trim() || null,
      partyTwoOffsetAccountNodeId: partyTwoOffset.trim() || null, reason: reason.trim() || null };
    const result = await mutation.run<IntercompanySettlementInstruction>(endpoints.settlements, { requestId: mutation.identity(command), ...command },
      "Settlement proposed against the confirmed balance. Each side approves it; nothing was posted.");
    if (result) { setAmount(""); setReason(""); list.refresh(); onChanged(); }
  }

  async function act(item: IntercompanySettlementInstruction, action: IntercompanySettlementAction, party: IntercompanyConfirmationParty | null) {
    const command = { instructionId: item.instructionId, action, party, expectedVersion: item.version, reason: action === "Approve" ? null : reason.trim() };
    const result = await mutation.run<IntercompanySettlementActionResult>(endpoints.settlementActions(item.instructionId),
      { requestId: mutation.identity(command), ...command },
      action === "Approve" ? "Approval retained. Drafts, when prepared, wait in journal review; nothing was posted." : `Settlement ${action === "Reject" ? "rejected" : "cancelled"} with its reason.`);
    if (result) { setReason(""); setDrafted(draftSummary(result.drafts)); list.refresh(); onChanged(); }
  }

  async function draft(item: IntercompanySettlementInstruction) {
    const result = await mutation.run<IntercompanySettlementDraftResult>(endpoints.settlementDrafts(item.instructionId), { party: null },
      "Settlement drafts are in journal review. Nothing was submitted or posted.");
    if (result) setDrafted(draftSummary(result));
  }

  const approvedBySide = (item: IntercompanySettlementInstruction) =>
    item.status === "Approved" || item.status === (side(item) === "PartyOne" ? "ApprovedByPartyOne" : "ApprovedByPartyTwo");
  const open = (item: IntercompanySettlementInstruction) => item.status === "Proposed" || item.status === "ApprovedByPartyOne" || item.status === "ApprovedByPartyTwo";

  return <section className="space-y-3" aria-label="Settlement of confirmed balances"><h4 className="font-semibold">Settlement of confirmed balances</h4>
    <p className="text-sm text-muted-foreground">Settles part or all of a balance both sides confirmed, in the agreement currency only. The settlement pins the confirmed balance; a later posting to it stops the approval. Approval prepares journal drafts and never posts them.</p>
    <FormGrid columns={3}>
      <OperationField label="Confirmed balance to settle" value={confirmation?.confirmationId ?? ""} onChange={setSelected}>
        {confirmed.map((item) => <option key={item.confirmationId} value={item.confirmationId}>{item.accountingArrangementId} · {item.partyOne.transactionSignedBalance} {item.partyOne.transactionCurrency}</option>)}
      </OperationField>
      <OperationField label="Settlement amount" value={amount} onChange={setAmount} pattern={amountPattern} hint={`Positive, in ${confirmation?.partyOne.transactionCurrency ?? "the agreement currency"}, within the confirmed balance.`} />
      <OperationField label="Settlement date" value={settlementDate || confirmation?.asOf || ""} onChange={setSettlementDate} type="date" hint="On or after the confirmed date, in an open period of each book." />
      <OperationField label="Party one offset account node" value={partyOneOffset} onChange={setPartyOneOffset} hint="Cash or a clearing account in party one's chart. At least one side names one." />
      <OperationField label="Party two offset account node" value={partyTwoOffset} onChange={setPartyTwoOffset} hint="Cash or a clearing account in party two's chart. At least one side names one." />
      <OperationField label="Settlement reason" value={reason} onChange={setReason} hint="Optional for a proposal; required to reject or cancel." />
    </FormGrid>
    {scope.capabilities.canManageLedger ? <Button type="button" variant="outline" disabled={mutation.busy || !ready}
      disabledReason="Enter a positive amount within the confirmed balance and at least one side's offset account." onClick={() => void propose()}>Propose settlement</Button> : null}
    <OperationError error={list.error} />
    <EntityOperationTable label="Settlement instructions" rows={list.data ?? []} getRowId={(row) => row.instructionId}
      emptyText="No settlement has been proposed for this accounting profile." columns={[
        { id: "amount", label: "Amount", rowHeader: true, render: (row) => `${row.amount} ${row.currency} of ${row.confirmedAmount}` },
        { id: "status", label: "Status", render: (row) => `${statusText[row.status]} · version ${row.version}${row.nettingRunId ? " · from a netting run" : ""}` },
        { id: "date", label: "Settlement date", render: (row) => `${row.settlementDate} (confirmed ${row.asOf})` },
        { id: "offsets", label: "Offset accounts", render: (row) => `${row.partyOne.offsetAccountNodeId ?? "none"} / ${row.partyTwo.offsetAccountNodeId ?? "none"}` },
        { id: "actions", label: "This book's side", render: (row) => !scope.capabilities.canManageLedger ? "Read only" : <div className="flex flex-wrap gap-2">
          <Button type="button" size="sm" variant="outline" disabled={mutation.busy || !open(row) || approvedBySide(row)}
            disabledReason="This side has approved, or the settlement is closed." onClick={() => void act(row, "Approve", side(row))}>Approve this book's side</Button>
          {!isCrossCompany(row) ? <Button type="button" size="sm" variant="outline" disabled={mutation.busy || row.status !== "Proposed"}
            disabledReason="Only a settlement neither side approved can be approved for both at once." onClick={() => void act(row, "Approve", null)}>Approve both sides</Button> : null}
          <Button type="button" size="sm" variant="outline" disabled={mutation.busy || !open(row) || !reason.trim()}
            disabledReason="Enter a reason; only an open settlement can be rejected." onClick={() => void act(row, "Reject", null)}>Reject</Button>
          {row.status === "Approved" ? <Button type="button" size="sm" variant="outline" disabled={mutation.busy || !reason.trim()}
            disabledReason="Enter a reason. Reject this settlement's drafts in journal review first." onClick={() => void act(row, "Cancel", null)}>Cancel approved settlement</Button> : null}
          <Button type="button" size="sm" variant="outline" disabled={mutation.busy || row.status !== "Approved"}
            disabledReason="Drafts are prepared once both sides approve." onClick={() => void draft(row)}>Prepare this book's drafts</Button>
        </div> },
        { id: "history", label: "History", render: (row) => <TechnicalDetails label={`${row.events.length} retained step(s)`}><ul className="space-y-1 break-all text-sm">{row.events.map((step) =>
          <li key={step.eventId}>{formatTimestamp(step.recordedAt)} · {step.action}{step.party ? ` · ${step.party}` : ""} · {step.actor}{step.reason ? ` · ${step.reason}` : ""}</li>)}</ul>
          <p className="break-all text-sm">Pinned confirmation {row.confirmationId} v{row.confirmationVersion} · digest {row.confirmationBalanceDigest}</p></TechnicalDetails> }
      ]} />
    {drafted ? <p role="status" className="text-sm">{drafted}</p> : null}
    <MutationFeedback state={mutation} />
  </section>;
}
