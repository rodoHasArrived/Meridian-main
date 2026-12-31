-- Migration: ledger / proposal_link_history
-- Append-only: never rename or renumber applied migrations.
-- Refuse a busy table before building. The ordinary index build holds
-- this same SHARE lock through commit. Drain writers before deployment.
lock table __SCHEMA__.intercompany_proposal_links in share mode nowait;

-- Proposal-first also covers FK checks by proposal_id alone. Match the
-- deterministic latest-link order used in both proposal read paths.
create index ix_intercompany_proposal_links_latest
    on __SCHEMA__.intercompany_proposal_links
    (proposal_id, tenant_id, recorded_at desc, request_id desc);
