-- Migration: ledger / private_capital_commitment_approval_review
-- Append-only: never rename or renumber applied migrations.
-- Commitment approval is now a review step: the approval retains the approver's rationale, and the
-- operator who prepared a revision cannot approve it. The immutability trigger allowed only
-- approvalStatus, approvedBy and approvedAtUtc to change; it now also lets the approval add
-- approvalRationale (required, non-blank) and refuses an approver equal to the preparer. The
-- per-request approverSeparation read field is ignored in the comparison, so documents written
-- before and after these contract fields existed compare equal. Every other rule is unchanged.
create or replace function __SCHEMA__.protect_private_capital_authority()
returns trigger language plpgsql as $function$
begin
    if tg_op = 'UPDATE' and tg_table_name = 'private_capital_commitments' then
        -- Separate the table dispatch: posting rows do not have a document column, and
        -- PL/pgSQL resolves record fields before SQL boolean short-circuit evaluation.
        if old.document ->> 'approvalStatus' = 'Draft'
            and new.document ->> 'approvalStatus' = 'Approved'
            and (to_jsonb(old) - 'document') = (to_jsonb(new) - 'document')
            and old.document - 'approvalStatus' - 'approvedBy' - 'approvedAtUtc' - 'approvalRationale' - 'approverSeparation'
                = new.document - 'approvalStatus' - 'approvedBy' - 'approvedAtUtc' - 'approvalRationale' - 'approverSeparation'
            and length(btrim(new.document ->> 'approvedBy')) > 0
            and new.document ->> 'approvedAtUtc' is not null
            and length(btrim(coalesce(new.document ->> 'approvalRationale', ''))) > 0
            and lower(btrim(new.document ->> 'approvedBy')) <> lower(btrim(coalesce(old.document ->> 'createdBy', ''))) then
            return new;
        end if;
    end if;
    raise exception 'Private-capital authority is immutable; retain a new revision or governed correction';
end
$function$;
