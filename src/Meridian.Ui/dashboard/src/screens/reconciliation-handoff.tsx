import { useId } from "react";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { TextArea } from "@/components/ui/text-area";
import type { ReconciliationBreakQueueItem, ReconciliationCaseworkCommand } from "@/types";

type Handoff = NonNullable<ReconciliationCaseworkCommand["handoff"]>;

export function handoffDraft(item?: ReconciliationBreakQueueItem | null): Handoff {
  return { team: item?.team ?? null, followUpDueDate: item?.followUpDueDate ?? null, comment: null };
}

export function handoffOwner(item: ReconciliationBreakQueueItem) {
  return [item.assigneeDisplayName ?? item.assignedTo ?? item.assigneeId, item.team].filter(Boolean).join(" · ") || "Unassigned";
}

export function ReconciliationHandoffFields({ item, assignee, setAssignee, handoff, onChange, disabled, relatedCases = [] }: {
  item: ReconciliationBreakQueueItem;
  assignee: string;
  setAssignee: (value: string) => void;
  handoff: Handoff;
  onChange: (value: Handoff) => void;
  disabled?: boolean;
  relatedCases?: readonly ReconciliationBreakQueueItem[];
}) {
  const teamList = useId();
  const teams = [...new Set(relatedCases.flatMap((row) => row.team && row.tenantId === item.tenantId
    && row.companyId === item.companyId ? [row.team] : []))].sort();
  const operators = item.assignmentOperators;
  return <fieldset className="grid min-w-0 gap-2 text-sm" disabled={disabled}>
    <legend className="mb-2 font-medium">Route to an operator, a team or both</legend>
    <label>Assignee
      {operators ? <Select value={assignee} onChange={(event) => setAssignee(event.target.value)}>
        <option value="">Team only</option>
        {assignee && !operators.includes(assignee) ? <option value={assignee} disabled>{assignee} (current)</option> : null}
        {operators.map((name) => <option key={name} value={name}>{name}</option>)}
      </Select> : <Input maxLength={128} value={assignee} onChange={(event) => setAssignee(event.target.value)} />}
    </label>
    {operators?.length === 0 ? <p className="text-xs text-muted-foreground">No eligible company operators available. Enter a team to route this case.</p> : null}
    <label>Team
      <Input list={teamList} maxLength={128} value={handoff.team ?? ""}
        onChange={(event) => onChange({ ...handoff, team: event.target.value || null })} />
    </label>
    <datalist id={teamList}>{teams.map((team) => <option key={team} value={team} />)}</datalist>
    <label>Follow-up due date (UTC)
      <Input type="date" value={handoff.followUpDueDate ?? ""} max="9999-12-31"
        onChange={(event) => onChange({ ...handoff, followUpDueDate: event.target.value || null })} />
    </label>
    <p className="text-xs text-muted-foreground">The policy SLA deadline stays unchanged. Clearing the date removes the follow-up target.</p>
    <label>Handoff comment
      <TextArea rows={2} maxLength={2000} value={handoff.comment ?? ""}
        onChange={(event) => onChange({ ...handoff, comment: event.target.value || null })} />
    </label>
    <p className="text-xs text-muted-foreground">Comments stay in the internal case history. Routing sends no notification and grants no access.</p>
  </fieldset>;
}
