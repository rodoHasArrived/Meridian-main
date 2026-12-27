-- Security Master stewardship. Adjust schema if configured differently.
-- Current projections only. Legacy USD may be supplied or defaulted. Verify
-- against original provider evidence before counting a confirmed error.
-- Provider ingestion measures referrals as incomplete + unsupported rows
-- divided by fetched rows per nonempty run. Keep the raw counts and record
-- retries separately. Review JSON is on stderr, including for mixed runs
-- where supported rows may have been imported before a validation exit.
--
-- Security Master stewardship measures incorrect automatic admissions as
-- distinct auto-created security IDs with confirmed type/currency errors
-- divided by distinct auto-created IDs checked against original evidence.
-- Report unavailable evidence separately. A Polygon identifier alone is
-- a candidate signal, not proof that Polygon created the security.
-- Typed projections may omit provider fields. Never infer a missing
-- provider field from a missing projection field or reclassify from this list.
BEGIN READ ONLY;
SELECT s.security_id, ids.tickers, s.primary_identifier_value, s.exchange_code,
       ids.figis, s.asset_class, s.asset_specific_terms->>'polygonType' AS raw_type,
       s.currency, s.asset_specific_terms->>'polygonCurrencyPresent' AS currency_present,
       CASE
           WHEN s.asset_specific_terms->>'polygonType' = 'ETN' THEN 'Check note classification'
           WHEN s.asset_specific_terms->>'polygonType' IS NULL THEN 'Recover original type and currency'
           WHEN coalesce(s.asset_specific_terms->>'polygonType', '') NOT IN
                ('CS','OS','ETF','ETV','PFD','ADRC','WARRANT','RIGHT','INDEX','FUND')
                THEN 'Verify provider type'
           WHEN nullif(btrim(s.currency), '') IS NULL THEN 'Verify missing currency'
           WHEN upper(s.currency) = 'USD' AND NOT (s.asset_specific_terms ? 'polygonCurrencyPresent')
                THEN 'Verify legacy USD provenance'
           ELSE 'Known mapping'
       END AS triage
FROM security_master.securities s
LEFT JOIN LATERAL (
    SELECT string_agg(DISTINCT identifier_value, ', ' ORDER BY identifier_value)
           FILTER (WHERE lower(identifier_kind) = 'ticker') AS tickers,
           string_agg(DISTINCT identifier_value, ', ' ORDER BY identifier_value)
           FILTER (WHERE lower(identifier_kind) = 'figi') AS figis,
           count(*) AS polygon_ids
    FROM security_master.security_identifiers i
    WHERE i.security_id = s.security_id AND lower(i.provider) = 'polygon'
) ids ON true
WHERE lower(s.provenance->>'sourceSystem') = 'polygon'
   OR s.asset_specific_terms ? 'polygonType' OR ids.polygon_ids > 0
ORDER BY triage, tickers, s.security_id;
ROLLBACK;
