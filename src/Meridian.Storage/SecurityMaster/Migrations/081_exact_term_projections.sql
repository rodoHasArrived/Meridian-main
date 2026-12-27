-- Migration 081: keep the exact decimal terms in the Security Master reference projections.
--
-- The canonical terms hold full decimals, but these columns rounded them on write: a deposit rate of
-- 0.0531875 was stored and served as 0.053188. Migrations 058 and 071 removed the same limits from
-- the schedule and OTC tables.
--
-- Widening numeric(p,s) to numeric rewrites no table and changes no stored value. Each table is
-- locked against reads and writes until the migration commits.
--
-- The second part puts back digits that rounding removed. It changes a row only when the projection
-- is at the same version as its security and the canonical term, rounded the old way, is exactly the
-- stored value. Any other difference is left for a normal projection rebuild. The canonical terms
-- themselves are only read. Classes marked true may keep a term inside profileFields, which then wins,
-- as in the projection writer. The last condition keeps out values a .NET decimal cannot hold.
--
-- Recovery: forward-only. An older build reads and writes the wider columns.

alter table __SCHEMA__.cap_floor_projection
    alter column cap_strike type numeric,
    alter column floor_strike type numeric,
    alter column notional type numeric,
    alter column premium_amount type numeric;

alter table __SCHEMA__.cash_sweep_projection
    alter column yield_rate type numeric;

alter table __SCHEMA__.certificate_of_deposit_projection
    alter column coupon_rate type numeric;

alter table __SCHEMA__.cfd_projection
    alter column leverage type numeric;

alter table __SCHEMA__.commercial_paper_projection
    alter column discount_rate type numeric;

alter table __SCHEMA__.commitment_guarantee_projection
    alter column committed_amount type numeric,
    alter column unfunded_amount type numeric,
    alter column fee_rate type numeric;

alter table __SCHEMA__.commodity_projection
    alter column contract_size type numeric;

alter table __SCHEMA__.credit_default_swap_projection
    alter column notional type numeric,
    alter column fixed_coupon_bps type numeric,
    alter column upfront_points type numeric,
    alter column recovery_rate_assumption type numeric;

alter table __SCHEMA__.deposit_projection
    alter column interest_rate type numeric;

alter table __SCHEMA__.direct_loan_projection
    alter column spread_bps type numeric,
    alter column current_coupon_rate type numeric;

alter table __SCHEMA__.fx_forward_projection
    alter column notional type numeric,
    alter column forward_rate type numeric;

alter table __SCHEMA__.ndf_projection
    alter column notional type numeric,
    alter column forward_rate type numeric;

alter table __SCHEMA__.private_company_equity_projection
    alter column ownership_percent type numeric,
    alter column cost_basis type numeric,
    alter column latest_valuation type numeric;

alter table __SCHEMA__.private_fund_interest_projection
    alter column commitment type numeric,
    alter column funded_amount type numeric,
    alter column unfunded_amount type numeric;

alter table __SCHEMA__.real_estate_holding_projection
    alter column ownership_percent type numeric,
    alter column appraisal_value type numeric;

alter table __SCHEMA__.repo_projection
    alter column repo_rate type numeric,
    alter column haircut type numeric;

alter table __SCHEMA__.structured_credit_projection
    alter column original_face type numeric,
    alter column current_factor type numeric,
    alter column attachment_point type numeric,
    alter column detachment_point type numeric,
    alter column weighted_average_coupon type numeric;

alter table __SCHEMA__.structured_note_projection
    alter column denomination type numeric,
    alter column principal_protection_pct type numeric,
    alter column participation_rate type numeric,
    alter column return_cap type numeric,
    alter column coupon_rate type numeric,
    alter column barrier_level type numeric;

alter table __SCHEMA__.swaption_projection
    alter column strike_rate type numeric,
    alter column notional type numeric;

alter table __SCHEMA__.treasury_bill_projection
    alter column discount_rate type numeric;

alter table __SCHEMA__.warrant_projection
    alter column strike type numeric,
    alter column multiplier type numeric;

do $$
declare
    term record;
begin
    for term in
        select * from (values
            ('cap_floor_projection', 'cap_strike', 'capStrike', 10, false),
            ('cap_floor_projection', 'floor_strike', 'floorStrike', 10, false),
            ('cap_floor_projection', 'notional', 'notional', 10, false),
            ('cap_floor_projection', 'premium_amount', 'premiumAmount', 10, false),
            ('cash_sweep_projection', 'yield_rate', 'yieldRate', 8, false),
            ('certificate_of_deposit_projection', 'coupon_rate', 'couponRate', 6, false),
            ('cfd_projection', 'leverage', 'leverage', 8, false),
            ('commercial_paper_projection', 'discount_rate', 'discountRate', 8, false),
            ('commitment_guarantee_projection', 'committed_amount', 'committedAmount', 10, true),
            ('commitment_guarantee_projection', 'unfunded_amount', 'unfundedAmount', 10, true),
            ('commitment_guarantee_projection', 'fee_rate', 'feeRate', 8, true),
            ('commodity_projection', 'contract_size', 'contractSize', 8, false),
            ('credit_default_swap_projection', 'notional', 'notional', 10, false),
            ('credit_default_swap_projection', 'fixed_coupon_bps', 'fixedCouponBps', 8, false),
            ('credit_default_swap_projection', 'upfront_points', 'upfrontPoints', 8, false),
            ('credit_default_swap_projection', 'recovery_rate_assumption', 'recoveryRateAssumption', 10, false),
            ('deposit_projection', 'interest_rate', 'interestRate', 6, false),
            ('direct_loan_projection', 'spread_bps', 'spreadBps', 8, false),
            ('direct_loan_projection', 'current_coupon_rate', 'currentCouponRate', 6, false),
            ('fx_forward_projection', 'notional', 'notional', 10, false),
            ('fx_forward_projection', 'forward_rate', 'forwardRate', 10, false),
            ('ndf_projection', 'notional', 'notional', 10, false),
            ('ndf_projection', 'forward_rate', 'forwardRate', 10, false),
            ('private_company_equity_projection', 'ownership_percent', 'ownershipPercent', 8, true),
            ('private_company_equity_projection', 'cost_basis', 'costBasis', 10, true),
            ('private_company_equity_projection', 'latest_valuation', 'latestValuation', 10, true),
            ('private_fund_interest_projection', 'commitment', 'commitment', 10, true),
            ('private_fund_interest_projection', 'funded_amount', 'fundedAmount', 10, true),
            ('private_fund_interest_projection', 'unfunded_amount', 'unfundedAmount', 10, true),
            ('real_estate_holding_projection', 'ownership_percent', 'ownershipPercent', 8, true),
            ('real_estate_holding_projection', 'appraisal_value', 'appraisalValue', 10, true),
            ('repo_projection', 'repo_rate', 'repoRate', 8, false),
            ('repo_projection', 'haircut', 'haircut', 8, false),
            ('structured_credit_projection', 'original_face', 'originalFace', 10, true),
            ('structured_credit_projection', 'current_factor', 'currentFactor', 10, true),
            ('structured_credit_projection', 'attachment_point', 'attachmentPoint', 10, true),
            ('structured_credit_projection', 'detachment_point', 'detachmentPoint', 10, true),
            ('structured_credit_projection', 'weighted_average_coupon', 'weightedAverageCoupon', 10, true),
            ('structured_note_projection', 'denomination', 'denomination', 10, false),
            ('structured_note_projection', 'principal_protection_pct', 'principalProtectionPct', 10, false),
            ('structured_note_projection', 'participation_rate', 'participationRate', 10, false),
            ('structured_note_projection', 'return_cap', 'returnCap', 10, false),
            ('structured_note_projection', 'coupon_rate', 'couponRate', 10, false),
            ('structured_note_projection', 'barrier_level', 'barrierLevel', 10, false),
            ('swaption_projection', 'strike_rate', 'strikeRate', 10, false),
            ('swaption_projection', 'notional', 'notional', 10, false),
            ('treasury_bill_projection', 'discount_rate', 'discountRate', 8, false),
            ('warrant_projection', 'strike', 'strike', 10, false),
            ('warrant_projection', 'multiplier', 'multiplier', 8, false)
        ) as terms(table_name, column_name, term_key, old_scale, profile_backed)
    loop
        execute format(
            $update$
            update __SCHEMA__.%1$I projection
            set %2$I = canonical.value
            from (
                select source.security_id, source.version, (source.term #>> '{}')::numeric as value
                from (
                    select security_id, version,
                           coalesce(
                               case when %5$L::boolean then
                                   nullif(asset_specific_terms -> 'profileFields' -> %3$L, 'null'::jsonb) end,
                               asset_specific_terms -> %3$L) as term
                    from __SCHEMA__.securities
                ) source
                where jsonb_typeof(source.term) = 'number'
            ) canonical
            where canonical.security_id = projection.security_id
              and canonical.version = projection.version
              and canonical.value <> projection.%2$I
              and round(canonical.value, %4$s) = projection.%2$I
              and scale(canonical.value) <= 28
              and abs(canonical.value) * power(10::numeric, scale(canonical.value)) <= 79228162514264337593543950335
            $update$,
            term.table_name, term.column_name, term.term_key, term.old_scale, term.profile_backed);
    end loop;
end $$;
