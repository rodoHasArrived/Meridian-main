-- Lock impact: adding a nullable column requires a brief metadata lock. No table rewrite.
-- Recovery: older hosts can ignore the reason. Keep this audit column when rolling back.
-- The original justification and approved workflow remain intact. The rejected revision's
-- actor and timestamp identify who withdrew the blocked proposal and when.
alter table __SCHEMA__.security_master_revisions
    add column if not exists identifier_withdrawal_reason text null;
