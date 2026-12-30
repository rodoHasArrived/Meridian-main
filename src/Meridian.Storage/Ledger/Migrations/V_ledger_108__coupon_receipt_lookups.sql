-- Migration: ledger / coupon_receipt_lookups
-- Append-only: never rename or renumber applied migrations.
-- Refuse a busy table before building. The ordinary index build holds
-- this same SHARE lock through commit. Drain writers before deployment.
lock table __SCHEMA__.bond_coupon_recognition in share mode nowait;

-- The chain-head query asks whether any successor references a receipt.
-- The scoped unique expression still enforces the original chain rules.
create index ix_bond_coupon_recognition_previous_receipt
    on __SCHEMA__.bond_coupon_recognition (previous_receipt_id)
    where previous_receipt_id is not null;
