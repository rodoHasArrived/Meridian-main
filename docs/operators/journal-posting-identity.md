# Journal posting identity upgrade

Ledger migration 104 adds a unique index on aggregate plus `lower(btrim(metadata ->> 'idempotencyKey'))` for nonblank keys. This matches the existing collision lookup and preserves PostgreSQL's current collation and ordinary-space trimming. Command, source-event and journal IDs keep their existing scopes. Missing and blank keys stay outside this index. No key, journal, leg, sequence or hash is rewritten.

## Preflight and rollout

Run `psql -X -v schema=ledger -f database/operations/posting_identity_preflight.sql` with maintenance authority against an approved disposable restore. The query reports counts only. Both counts must be zero. A conflict needs governed investigation. Never remove a posting or edit its metadata to resolve a collision. Keep the earlier build and hold this upgrade while exceptions remain.

Reserve a write outage for the full duplicate scan and index build. The transactional migration waits at most two seconds to acquire SHARE, checks again after taking the lock, then builds the index. Readers continue. Inserts, updates and deletes wait through commit. The timeout limits lock acquisition. It applies through the runner transaction, including any later pending ledger scripts. The scans can run longer. Plan disk space for the second B-tree and rehearse on representative data. The original unique index remains available throughout rollout.

On lock timeout, a detected conflict or a failed index build, roll back and inspect the cause. The transactional runner retains the previous schema. A code rollback is compatible with both indexes. If the new constraint must be retired, use a separate reviewed forward migration after re-establishing a safe posting boundary. Never edit migration 104.

## Verification

`bash database/tests/posting_identity.sh` uses only a disposable PostgreSQL container. It checks both preflight outcomes, rejection without disclosing conflicting keys, preservation of the entire clean header population, blank and cross-aggregate semantics, and rejection by the named index. Its before/after plan isolates the normalized-key branch on 20,000 synthetic headers in one aggregate. The production lookup also includes journal ID and optional command and source-event alternatives. Rehearse the complete query before making latency estimates.
