# AI tooling review ledger

## Open findings

| ID | Title | Files | First seen | Last seen | Status | Evidence |
|---|---|---|---|---|---|---|
| ai-tooling-001 | MCP ADR lookup misses historical ADRs; "17" count hardcoded | src/Meridian.Mcp/Resources/AdrResources.cs:13, src/Meridian.Mcp/Services/RepoPathService.cs:14 | 2026-11-25 | 2026-11-29 | open (changed) | main #3779 moved historical ADRs to docs/adr/historical (12 entries); AdrPath still docs/adr only and AdrResources.cs:13 still says "17". Fix in draft PR #3775 (unmerged) |
| ai-tooling-002 | Human-readable nav omits most src/ and tests/ projects | docs/ai/generated/repo-navigation.md, build/scripts/docs/generate-ai-navigation.py | 2026-11-25 | 2026-11-29 | open | No Project Index section on main. Fix in PR #3775 (unmerged). 17 uncatalogued src projects still lack subsystem/task routes |
| ai-tooling-003 | Stale pre-restructure paths in AI guidance | docs/ai/claude/CLAUDE.providers.md, .claude/skills/meridian-provider-builder/SKILL.md, .claude/skills/meridian-code-review/references/architecture.md | 2026-11-25 | 2026-11-29 | open | CLAUDE.providers.md still uses short `ProviderSdk/IDataSource.cs` style paths. Fix in PR #3775 (unmerged) |
| ai-tooling-004 | Known-errors status field uses free text | docs/ai/ai-known-errors.md (feeds src/Meridian.Mcp/Tools/KnownErrorTools.cs) | 2026-11-25 | 2026-11-29 | open (partly; unverified on main) | PR #3775 normalizes statuses; no validator enforces the enum |
| ai-tooling-005 | apply_repo_edit mutates files over MCP with no visible approval gate | src/Meridian.Mcp/Tools/RepoEditTools.cs:47-68 | 2026-11-25 | 2026-11-29 | open (unchanged; contract gate question unverified) | Tool forwards any in-root plan path to `apply`; relies on hash-drift checks, not on proof the plan came from preview_repo_edit |
| ai-tooling-006 | Python launcher differs across MCP tools | src/Meridian.Mcp/Tools/RepoEditTools.cs:119 ("python"), src/Meridian.Mcp/Tools/AuditTools.cs:62 ("python3") | 2026-11-25 | 2026-11-29 | open | Both lines still present on main. Fix in PR #3775 (unmerged) |
| ai-tooling-007 | MCP tools without CancellationToken | src/Meridian.Mcp/Tools/AdrTools.cs, src/Meridian.Mcp/Tools/ProviderTools.cs | 2026-11-25 | 2026-11-29 | open | grep finds no CancellationToken in either file on main. Fix in PR #3775 (unmerged) |
| ai-tooling-009 | Claude side lacks accounting and WPF routing | .claude/skills/, .claude/agents/ | 2026-11-25 | 2026-11-29 | open (partly) | No .claude/skills/meridian-accounting on main (13 packages). Accounting half in PR #3775 (unmerged). WPF half open |
| ai-tooling-010 | Eleven ledger MCP tools had no routing | src/Meridian.Mcp/Tools/LedgerTools.cs, .claude/, docs/ai/ | 2026-11-25 | 2026-11-29 | open (main unverified) | The 11 ledger tools are present on main (27 MCP tools total). Routing fix claimed in PR #3775 (unmerged); main not re-checked |
| ai-tooling-012 | Recurring CI-governance (phase-scope) failures have no skill or validation check | docs/ai/ai-known-errors.md (phase-scope and PR-body-marker entries) | 2026-11-25 | 2026-11-29 | open | Only known-errors prose mentions enforce_phase_scope/scope-gate on main; no skill or pre-PR check |
| ai-tooling-014 | Codex memory README lists an archive/ folder that main removed | .codex/memory/README.md:32, :36 | 2026-11-29 | 2026-11-29 | open | main #3779 removed the archive/ folder; the README still describes it. Claude and Codex skills already say no archive exists |

### Resolved or closed

| ID | Title | Resolution | Closed on |
|---|---|---|---|
| ai-tooling-008 | No Meridian.Mcp test project | closed: invalid. MCP tests live in tests/Meridian.Tests/Mcp/ | 2026-11-25 |
| ai-tooling-011 | Hook keys in .claude/settings.json may not be real events | resolved on main: settings.json now uses PostToolUse with matcher and command `.claude/hooks/format-csharp.sh` (present). Commit 5b855a61f9 (#3788). `"model": "opus"` remains set | 2026-11-29 |
| ai-tooling-013 | Known-errors entry says body edits do not re-run scope-gate | resolved on main: the entry has an **Update** note (ai-known-errors.md ~line 534) and roadmap-source-docs.yml:13 includes edited/labeled/unlabeled. The root-cause paragraph (~line 492) still carries its historical wording | 2026-11-29 |

## Run log

- **2026-11-25** (first recorded run; main 464f53d7). Reviewed in depth: all 25 MCP tools and 6 resources, 3 prompts; nav markdown vs src/tests tree; 1,877 doc links across 13 Claude skills, 29 Codex skills, 13 agents, docs/ai. Validation: check-ai-inventory pass (326 items, 0 findings); validate-skill-packages 13 packages; known-errors 26 entries. Summary: 12 open findings.
- **2026-11-25 (updates 1–5, same day)**: fixes in draft PR #3775 (branch claude/great-cannon-5adauv). Merged origin/main into it; 001/002/003/004/006/007/010/013 marked fixed-in-PR; 008 closed invalid; 009 partly fixed in PR. Local MCP tests 98/98 on the PR head. The ledger's record of this PR's merge state was stale: PR #3775 is still open and draft as of 2026-11-29.
- **2026-11-29** (main 1a779095, 2026-11-28 23:37 -0700 commit). Compared against the 2026-11-25 run and its updates; the baseline SHA 43de2965 is not in this shallow clone, so the comparison relied on paths and commit history. Reviewed in depth: MCP tool inventory (27 tools, 6 prompts, 9 resources), settings and hooks, the ADR path and archive references after #3779, ai-known-errors, and the CLAUDE.md path set; spot-checked the skill and agent trees. Validation: check-ai-inventory pass (305 items, 0 findings); validate-skill-packages 13 packages; known-errors script printed its entries (not separately tallied). Summary: PR #3775 still draft and unmerged, so most 2026-11-25 fixes are not on main. Resolved on main: 011, 013. New: 014. Largest gap: ADR lookup misses the moved historical records.
