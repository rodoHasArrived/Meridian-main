#!/usr/bin/env python3
"""Focused validation for check-ai-inventory.py behavior."""

from __future__ import annotations

import importlib.util
import sys
import tempfile
import unittest
from pathlib import Path


MODULE_PATH = Path(__file__).resolve().parents[1] / "check-ai-inventory.py"
SPEC = importlib.util.spec_from_file_location("check_ai_inventory", MODULE_PATH)
if SPEC is None or SPEC.loader is None:
    raise RuntimeError(f"Unable to load check-ai-inventory module from {MODULE_PATH}")

check_ai_inventory = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = check_ai_inventory
SPEC.loader.exec_module(check_ai_inventory)


def write(path: Path, text: str = "placeholder\n") -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8")


def write_required_docs(root: Path, body: str) -> None:
    body_with_policy = "\n".join(
        [
            body,
            "No mobile development lane",
            (
                "do not create mobile applications, mobile-specific product surfaces, native iOS/Android clients, "
                "MAUI clients, React Native clients, Flutter clients, or mobile-first workflows"
            ),
        ]
    )
    for rel_path in (
        "docs/ai/README.md",
        "docs/ai/assistant-workflow-contract.md",
        "docs/ai/agents/README.md",
        "docs/ai/skills/README.md",
        "docs/ai/prompts/README.md",
        "docs/ai/instructions/README.md",
        "docs/ai/codex/README.md",
        "docs/prompts/README.md",
        ".codex/skills/README.md",
        ".github/prompts/README.md",
    ):
        write(root / rel_path, body_with_policy)


def write_ui_platform_policy_docs(root: Path, body: str | None = None) -> None:
    policy = body or (
        "No mobile development lane\n"
        "do not create mobile applications, mobile-specific product surfaces, native iOS/Android clients, "
        "MAUI clients, React Native clients, Flutter clients, or mobile-first workflows\n"
    )
    for rel_path in check_ai_inventory.UI_PLATFORM_POLICY_FILES:
        write(root / rel_path, policy)


def write_shared_project_context(root: Path) -> None:
    shared = (
        "<!-- shared-context:begin -->\nShared facts.\n"
        "No mobile development lane\n"
        "do not create mobile applications, mobile-specific product surfaces, native iOS/Android clients, "
        "MAUI clients, React Native clients, Flutter clients, or mobile-first workflows\n"
        "<!-- shared-context:end -->\n"
    )
    for rel_path in (
        check_ai_inventory.SHARED_CONTEXT_CANONICAL,
        *check_ai_inventory.SHARED_CONTEXT_MIRRORS,
    ):
        path = root / rel_path
        header = path.read_text(encoding="utf-8") if path.is_file() else ""
        write(path, header + shared)


class CheckAiInventoryTests(unittest.TestCase):
    def test_collect_inventory_discovers_supported_ai_surfaces(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_ui_platform_policy_docs(root)
            write(root / ".codex" / "config.toml")
            write(root / ".codex" / "memory" / "index.yml")
            write(root / ".codex" / "agents" / "meridian-docs.toml")
            write(root / ".codex" / "AGENTS.md")
            write(root / ".codex" / "environments" / "environment.toml")
            write(root / ".codex" / "prompts" / "sample-codex-prompt.md")
            write(root / ".codex" / "checklists" / "sample-checklist.md")
            write(root / ".codex" / "skills" / "meridian-test" / "SKILL.md")
            write(root / "tools" / "codex" / "resource-review.ps1")
            write(root / ".agents" / "skills" / "meridian-portable" / "SKILL.md")
            write(root / ".agents" / "skills" / "meridian-portable" / "agents" / "openai.yaml")
            write(root / ".agents" / "skills" / "_shared" / "project-context.md")
            write(root / ".claude" / "settings.json")
            write(root / ".claude" / "settings.local.json")
            write(root / ".claude" / "agents" / "meridian-test.md")
            write(root / ".github" / "copilot-instructions.md")
            write(root / ".github" / "prompts" / "sample.prompt.yml")
            write(root / ".github" / "instructions" / "sample.instructions.md")
            write(root / "docs" / "prompts" / "sample-prompt-doc.md")
            write(root / "scripts" / "ai" / "maintenance-light.sh")
            write(root / "src" / "Meridian.Mcp" / "Tools" / "SampleTools.cs")
            write(root / "docs" / "ai" / "README.md")

            inventory = check_ai_inventory.collect_inventory(root)
            pairs = {(item.kind, item.name) for item in inventory}
            surface_pairs = {(item.surface, item.kind, item.name) for item in inventory}

            self.assertIn(("entrypoint", "AGENTS.md"), pairs)
            self.assertIn(("entrypoint", "CLAUDE.md"), pairs)
            self.assertIn(("config", "config.toml"), pairs)
            self.assertIn(("memory-index", "index.yml"), pairs)
            self.assertIn(("agent-profile", "meridian-docs.toml"), pairs)
            self.assertIn(("instruction-entrypoint", "AGENTS.md"), pairs)
            self.assertIn(("environment-config", "environment.toml"), pairs)
            self.assertIn(("prompt-template", "sample-codex-prompt.md"), pairs)
            self.assertIn(("validation-checklist", "sample-checklist.md"), pairs)
            self.assertIn(("codex-tool", "resource-review.ps1"), pairs)
            self.assertIn(("config", "settings.json"), pairs)
            self.assertIn(("config", "settings.local.json"), pairs)
            self.assertIn(("instruction-entrypoint", "copilot-instructions.md"), pairs)
            self.assertIn(("skill", "meridian-test"), pairs)
            self.assertIn(("agent", "meridian-test.md"), pairs)
            self.assertIn(("prompt", "sample.prompt.yml"), pairs)
            self.assertIn(("prompt-documentation", "sample-prompt-doc.md"), pairs)
            self.assertIn(("maintenance-script", "maintenance-light.sh"), pairs)
            self.assertIn(("path-instruction", "sample.instructions.md"), pairs)
            self.assertIn(("mcp-tool", "SampleTools.cs"), pairs)
            self.assertIn(("ai-doc", "README.md"), pairs)
            self.assertIn(("agent-skills-compatible-hosts", "skill", "meridian-portable"), surface_pairs)
            self.assertIn(("agent-skills-compatible-hosts", "openai-metadata", "meridian-portable"), surface_pairs)
            self.assertIn(("agent-skills-compatible-hosts", "shared-context", "project-context.md"), surface_pairs)
            self.assertIn(
                ("local-ai-maintenance-tools", "maintenance-script", "maintenance-light.sh"),
                surface_pairs,
            )

    def test_collect_inventory_discovers_optional_assistant_surfaces(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write(root / ".cursor" / "rules" / "meridian.mdc")
            write(root / ".windsurfrules")
            write(root / ".continue" / "config.yaml")
            write(root / ".clinerules")
            write(root / ".roo" / "rules" / "meridian.md")
            write(root / "GEMINI.md")

            inventory = check_ai_inventory.collect_inventory(root)
            paths = {
                item.path
                for item in inventory
                if item.kind == "optional-assistant-surface"
            }

            self.assertIn(".cursor/rules/meridian.mdc", paths)
            self.assertIn(".windsurfrules", paths)
            self.assertIn(".continue/config.yaml", paths)
            self.assertIn(".clinerules", paths)
            self.assertIn(".roo/rules/meridian.md", paths)
            self.assertIn("GEMINI.md", paths)

    def test_check_catalog_drift_reports_missing_agent_index_entry(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write(root / ".github" / "agents" / "new-agent.md")
            write_required_docs(
                root,
                "\n".join(
                    [
                        "Root assistant compatibility AGENTS.md CLAUDE.md",
                        "GitHub Copilot .github/agents .github/prompts .github/instructions",
                        "Shared AI documentation docs/ai/ .codex/skills/_shared/project-context.md",
                    ]
                ),
            )

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertTrue(any(finding.name == "new-agent.md" for finding in findings))
            self.assertTrue(any(finding.expected_doc == "docs/ai/agents/README.md" for finding in findings))

    def test_check_catalog_drift_reports_missing_agent_skills_index_entry(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write(root / ".agents" / "skills" / "new-skill" / "SKILL.md")
            write_required_docs(
                root,
                "\n".join(
                    [
                        "Root assistant compatibility AGENTS.md CLAUDE.md",
                        "Codex .codex/config.toml .codex/AGENTS.md .codex/environments/ .codex/skills "
                        ".codex/prompts/ .codex/checklists/ OpenAI/Codex",
                        "Agent Skills-compatible hosts .agents/skills open-agent-skills-v1",
                        "GitHub Copilot .github/agents .github/prompts .github/instructions",
                        "Reusable prompt templates .github/prompts/ docs/ai/prompts/README.md",
                        "Shared AI documentation docs/ai/ .codex/skills/_shared/project-context.md",
                    ]
                ),
            )

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertTrue(any(finding.name == "new-skill" for finding in findings))
            self.assertTrue(any(finding.expected_doc == "docs/ai/skills/README.md" for finding in findings))

    def test_check_catalog_drift_reports_undocumented_optional_assistant_surface(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write(root / ".cursor" / "rules" / "meridian.mdc")
            write_required_docs(root, "Shared AI documentation docs/ai/")

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertTrue(
                any(
                    finding.kind == "optional-assistant-surface"
                    and finding.path == ".cursor/rules/meridian.mdc"
                    and finding.expected_doc == "docs/ai/assistant-workflow-contract.md"
                    for finding in findings
                )
            )

    def test_check_catalog_drift_reports_undocumented_codex_prompt_surface(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write(root / ".codex" / "prompts" / "desktop-task.md")
            write_required_docs(root, "Codex .codex/config.toml .codex/skills OpenAI/Codex")

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertTrue(
                any(
                    finding.kind == "prompt-template"
                    and finding.path == ".codex/prompts/desktop-task.md"
                    and finding.expected_doc == "docs/ai/codex/README.md"
                    for finding in findings
                )
            )

    def test_check_catalog_drift_reports_undocumented_prompt_documentation(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write(root / "docs" / "prompts" / "automation-prompts.md")
            write_required_docs(root, "Reusable prompt templates .github/prompts/ docs/ai/prompts/README.md")

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertTrue(
                any(
                    finding.kind == "prompt-documentation"
                    and finding.path == "docs/prompts/automation-prompts.md"
                    and finding.expected_doc == "docs/ai/prompts/README.md"
                    for finding in findings
                )
            )

    def test_check_catalog_drift_reports_undocumented_local_ai_tooling(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write(root / "scripts" / "ai" / "maintenance-light.sh")
            write(root / "tools" / "codex" / "resource-review.ps1")
            write_required_docs(root, "Shared AI documentation docs/ai/")

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertTrue(
                any(
                    finding.kind == "maintenance-script"
                    and finding.path == "scripts/ai/maintenance-light.sh"
                    and finding.expected_doc == "docs/ai/assistant-workflow-contract.md"
                    for finding in findings
                )
            )
            self.assertTrue(
                any(
                    finding.kind == "codex-tool"
                    and finding.path == "tools/codex/resource-review.ps1"
                    and finding.expected_doc == "docs/ai/codex/README.md"
                    for finding in findings
                )
            )

    def test_check_catalog_drift_reports_missing_workflow_reference(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_required_docs(root, "Shared AI documentation docs/ai/ .codex/skills/_shared/project-context.md")
            write(
                root / "docs" / "prompts" / "automation-prompts.md",
                "Use `.github/workflows/prompt-generation.yml` to regenerate prompts.\n",
            )

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertTrue(
                any(
                    finding.kind == "missing-workflow-reference"
                    and finding.name == "prompt-generation.yml"
                    and finding.path == "docs/prompts/automation-prompts.md"
                    for finding in findings
                )
            )

    def test_check_catalog_drift_allows_existing_workflow_reference(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_required_docs(root, "Shared AI documentation docs/ai/ .codex/skills/_shared/project-context.md")
            write(root / ".github" / "workflows" / "ci.yml")
            write(
                root / "docs" / "prompts" / "automation-prompts.md",
                "Use `.github/workflows/ci.yml` for the active CI workflow.\n",
            )

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertFalse(any(finding.kind == "missing-workflow-reference" for finding in findings))

    def test_check_catalog_drift_passes_when_optional_assistant_surface_is_documented(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write(root / ".cursor" / "rules" / "meridian.mdc")
            indexed = "\n".join(
                [
                    "Root assistant compatibility AGENTS.md CLAUDE.md",
                    "Codex .codex/config.toml .codex/agents/ .codex/AGENTS.md .codex/environments/ .codex/skills "
                    ".codex/prompts/ .codex/checklists/ OpenAI/Codex",
                    "Claude / Claude Code .claude/settings.json .claude/settings.local.json .claude/agents .claude/skills",
                    "GitHub Copilot .github/agents .github/prompts .github/instructions",
                    "Reusable prompt templates .github/prompts/ docs/prompts/ docs/ai/prompts/README.md",
                    "Shared AI documentation docs/ai/ .codex/skills/_shared/project-context.md",
                    ".cursor/rules/meridian.mdc",
                ]
            )
            indexed += "\nAgent Skills-compatible hosts .agents/skills/ open-agent-skills-v1"
            write_required_docs(root, indexed)
            write_shared_project_context(root)

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertEqual([], findings)

    def test_check_catalog_drift_passes_when_indexes_reference_assets(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            policy = (
                "No mobile development lane\n"
                "do not create mobile applications, mobile-specific product surfaces, native iOS/Android clients, "
                "MAUI clients, React Native clients, Flutter clients, or mobile-first workflows\n"
            )
            write(root / "AGENTS.md", policy)
            write(root / "CLAUDE.md", policy)
            write(root / ".codex" / "config.toml")
            write(root / ".codex" / "agents" / "meridian-docs.toml")
            write(root / ".codex" / "AGENTS.md")
            write(root / ".codex" / "prompts" / "sample-codex-prompt.md")
            write(root / ".codex" / "checklists" / "sample-checklist.md")
            write(root / ".codex" / "skills" / "meridian-test" / "SKILL.md")
            write(root / ".claude" / "settings.json")
            write(root / ".claude" / "skills" / "meridian-test" / "SKILL.md")
            write(root / ".agents" / "skills" / "meridian-test" / "SKILL.md")
            write(
                root / ".github" / "copilot-instructions.md",
                policy,
            )
            write(root / ".github" / "agents" / "new-agent.md")
            write(root / ".github" / "prompts" / "sample.prompt.yml")
            write(root / ".github" / "instructions" / "sample.instructions.md")
            write(root / "docs" / "prompts" / "automation-prompts.md")
            write(root / "scripts" / "ai" / "maintenance-light.sh")
            write(root / "tools" / "codex" / "resource-review.ps1")
            write(root / ".github" / "workflows" / "prompt-generation.yml")
            write(root / ".github" / "workflows" / "copilot-setup-steps.yml")
            write(root / "src" / "Meridian.Mcp" / "Tools" / "SampleTools.cs")

            indexed = "\n".join(
                [
                    "Root assistant compatibility AGENTS.md CLAUDE.md",
                    "Codex .codex/config.toml .codex/agents/ .codex/AGENTS.md .codex/environments/ .codex/skills "
                    ".codex/prompts/ .codex/checklists/ OpenAI/Codex meridian-test",
                    "Claude / Claude Code .claude/settings.json .claude/settings.local.json .claude/agents .claude/skills meridian-test",
                    "GitHub Copilot .github/copilot-instructions.md .github/agents .github/prompts .github/instructions new-agent.md sample.prompt.yml sample.instructions.md",
                    "MCP-compatible clients src/Meridian.Mcp",
                    "AI automation workflows prompt-generation.yml skill-evals.yml .github/workflows/copilot-*",
                    "Reusable prompt templates .github/prompts/ docs/prompts/ docs/ai/prompts/README.md automation-prompts.md",
                    "Shared AI documentation docs/ai/ .codex/skills/_shared/project-context.md",
                    "Local AI maintenance tooling scripts/ai/ tools/codex/",
                ]
            )
            indexed += "\nAgent Skills-compatible hosts .agents/skills/ open-agent-skills-v1"
            write_required_docs(root, indexed)
            write_shared_project_context(root)

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertEqual([], findings)

    def test_check_catalog_drift_reports_legacy_canonical_repository_links(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_required_docs(root, "Shared AI documentation docs/ai/")
            write(
                root / "docs" / "ai" / "README.md",
                "https://github.com/rodoHasArrived/Meridian/blob/main/CLAUDE.md\n",
            )

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertTrue(any(finding.kind == "legacy-repository-link" for finding in findings))
            self.assertTrue(any(finding.path == "docs/ai/README.md" for finding in findings))

    def test_check_catalog_drift_allows_historical_workflow_evidence_links(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_required_docs(root, "Shared AI documentation docs/ai/")
            write(
                root / "docs" / "ai" / "ai-known-errors.md",
                "https://github.com/rodoHasArrived/Meridian/actions/runs/123456\n",
            )

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertFalse(any(finding.kind == "legacy-repository-link" for finding in findings))

    def test_check_catalog_drift_reports_copilot_repository_tree_duplication(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_required_docs(root, "Shared AI documentation docs/ai/")
            write_ui_platform_policy_docs(root)
            write(
                root / "docs" / "ai" / "copilot" / "instructions.md",
                "\n".join(
                    [
                        "# Meridian Copilot Guide",
                        "",
                        "## Repository Structure",
                        "",
                        "```text",
                        "Meridian-main",
                        "src/",
                        "```",
                    ]
                ),
            )

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertTrue(any(finding.kind == "duplicated-repository-tree" for finding in findings))

    def test_shared_project_context_passes_when_shared_sections_match(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            shared = "<!-- shared-context:begin -->\nShared facts.\n<!-- shared-context:end -->\n"
            write(root / check_ai_inventory.SHARED_CONTEXT_CANONICAL, "# Claude header\n" + shared)
            for rel_path in check_ai_inventory.SHARED_CONTEXT_MIRRORS:
                write(root / rel_path, "# Host header\n" + shared + "\n## Host-specific\nOnly here.\n")

            self.assertEqual([], check_ai_inventory.check_shared_project_context(root))

    def test_shared_project_context_reports_drifted_mirror(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write(
                root / check_ai_inventory.SHARED_CONTEXT_CANONICAL,
                "<!-- shared-context:begin -->\nShared facts.\n<!-- shared-context:end -->\n",
            )
            codex, agents = check_ai_inventory.SHARED_CONTEXT_MIRRORS
            write(root / codex, "<!-- shared-context:begin -->\nDrifted facts.\n<!-- shared-context:end -->\n")
            write(root / agents, "No markers at all.\n")

            findings = check_ai_inventory.check_shared_project_context(root)

            self.assertEqual({codex, agents}, {finding.path for finding in findings})
            self.assertTrue(all(finding.kind == "shared-project-context" for finding in findings))

    def test_shared_project_context_reports_invalid_canonical_and_mirror_markers(self) -> None:
        valid = b"<!-- shared-context:begin -->\nShared facts.\n<!-- shared-context:end -->\n"
        invalid_sections = (
            b"No markers.",
            valid + valid,
            b"<!-- shared-context:end -->\n<!-- shared-context:begin -->",
            b"<!-- shared-context:begin malformed\n<!-- shared-context:end -->",
            b"\xff" + valid,
        )
        for name in (check_ai_inventory.SHARED_CONTEXT_CANONICAL, *check_ai_inventory.SHARED_CONTEXT_MIRRORS):
            for invalid in invalid_sections:
                with self.subTest(path=name, invalid=invalid), tempfile.TemporaryDirectory() as tmp:
                    root = Path(tmp)
                    write_shared_project_context(root)
                    (root / name).write_bytes(invalid)
                    findings = check_ai_inventory.check_shared_project_context(root)
                    self.assertEqual([name], [finding.path for finding in findings])
                    self.assertIn("invalid", findings[0].message)
                    self.assertIn("--write", findings[0].message)

    def test_shared_project_context_reports_missing_canonical(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_shared_project_context(root)
            (root / check_ai_inventory.SHARED_CONTEXT_CANONICAL).unlink()
            findings = check_ai_inventory.check_shared_project_context(root)
            self.assertEqual([check_ai_inventory.SHARED_CONTEXT_CANONICAL], [f.path for f in findings])
            self.assertIn("missing", findings[0].message)

    def test_shared_project_context_checks_same_bytes_as_generator(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_shared_project_context(root)
            name = check_ai_inventory.SHARED_CONTEXT_MIRRORS[0]
            path = root / name
            path.write_bytes(path.read_bytes().replace(b"\n", b"\r\n"))
            findings = check_ai_inventory.check_shared_project_context(root)
            self.assertEqual([name], [finding.path for finding in findings])

    def test_shared_project_context_reports_deleted_or_renamed_mirror(self) -> None:
        for rel_path in check_ai_inventory.SHARED_CONTEXT_MIRRORS:
            for operation in ("delete", "rename"):
                with self.subTest(mirror=rel_path, operation=operation), tempfile.TemporaryDirectory() as tmp:
                    root = Path(tmp)
                    shared = "<!-- shared-context:begin -->\nShared facts.\n<!-- shared-context:end -->\n"
                    write(root / check_ai_inventory.SHARED_CONTEXT_CANONICAL, shared)
                    for mirror_path in check_ai_inventory.SHARED_CONTEXT_MIRRORS:
                        write(root / mirror_path, shared)

                    self.assertEqual([], check_ai_inventory.check_shared_project_context(root))
                    path = root / rel_path
                    if operation == "delete":
                        path.unlink()
                    else:
                        path.rename(path.with_name("renamed-project-context.md"))

                    findings = check_ai_inventory.check_shared_project_context(root)

                    self.assertEqual(1, len(findings))
                    finding = findings[0]
                    self.assertEqual("drift", finding.severity)
                    self.assertEqual("shared-project-context", finding.kind)
                    self.assertEqual(rel_path, finding.path)
                    self.assertEqual(check_ai_inventory.SHARED_CONTEXT_CANONICAL, finding.expected_doc)
                    self.assertIn("is missing", finding.message)

    def test_check_catalog_drift_reports_claude_repository_tree_duplication(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_required_docs(root, "Shared AI documentation docs/ai/")
            write_ui_platform_policy_docs(root)
            write(
                root / "CLAUDE.md",
                "\n".join(
                    [
                        "# Claude Guide",
                        "",
                        "## Repository Structure",
                        "",
                        "```text",
                        "Meridian-main",
                        "src/",
                        "```",
                    ]
                ),
            )

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertTrue(
                any(
                    finding.kind == "duplicated-repository-tree" and finding.path == "CLAUDE.md"
                    for finding in findings
                )
            )

    def test_check_catalog_drift_allows_compact_copilot_navigation_guide(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_required_docs(root, "Shared AI documentation docs/ai/")
            write_ui_platform_policy_docs(root)
            write(
                root / "docs" / "ai" / "copilot" / "instructions.md",
                "## Repository Navigation\nUse docs/ai/generated/repo-navigation.md for routing.\n",
            )

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertFalse(any(finding.kind == "duplicated-repository-tree" for finding in findings))

    def test_check_catalog_drift_reports_missing_ui_platform_policy(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_required_docs(root, "Shared AI documentation docs/ai/")
            write_ui_platform_policy_docs(root)
            write(root / "CLAUDE.md", "Browser workstation only.\n")

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertTrue(
                any(
                    finding.kind == "ui-platform-policy" and finding.path == "CLAUDE.md"
                    for finding in findings
                )
            )

    def test_check_catalog_drift_reports_missing_agent_skills_shared_policy(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_required_docs(root, "Shared AI documentation docs/ai/")
            write_ui_platform_policy_docs(root)
            write(
                root / ".agents" / "skills" / "_shared" / "project-context.md",
                "Portable skills context.\n",
            )

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertTrue(
                any(
                    finding.kind == "ui-platform-policy"
                    and finding.path == ".agents/skills/_shared/project-context.md"
                    for finding in findings
                )
            )

    def test_check_catalog_drift_passes_when_ui_platform_policy_is_mirrored(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_required_docs(root, "Shared AI documentation docs/ai/")
            write_ui_platform_policy_docs(root)

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertFalse(any(finding.kind == "ui-platform-policy" for finding in findings))

    def test_check_catalog_drift_reports_stale_deferred_wpf_operator_surface_language(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_required_docs(root, "Shared AI documentation docs/ai/")
            write_ui_platform_policy_docs(root)
            write(
                root / ".github" / "prompts" / "sample.prompt.yml",
                "Meridian includes browser workstation operator surfaces; WPF product work is deferred.\n",
            )

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertTrue(
                any(
                    finding.kind == "stale-operator-surface-language"
                    and finding.path == ".github/prompts/sample.prompt.yml"
                    for finding in findings
                )
            )

    def test_check_catalog_drift_reports_stale_co_equal_lane_language(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_required_docs(root, "Shared AI documentation docs/ai/")
            write_ui_platform_policy_docs(root)
            stale = ".github/prompts/stale.prompt.yml"
            current = ".github/prompts/current.prompt.yml"
            write(root / stale, "Browser and WPF are two active co-equal operator UI lanes.\n")
            write(root / current, "The browser workstation leads; the WPF desktop workstation is paused.\n")

            inventory = check_ai_inventory.collect_inventory(root)
            flagged = {
                finding.path
                for finding in check_ai_inventory.check_catalog_drift(root, inventory)
                if finding.kind == "stale-operator-surface-language"
            }

            self.assertIn(stale, flagged)
            self.assertNotIn(current, flagged)

    def test_check_catalog_drift_reports_stale_wpf_language_in_skill_references(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_required_docs(root, "Shared AI documentation docs/ai/")
            write_ui_platform_policy_docs(root)
            reference = ".agents/skills/meridian-code-review/references/architecture.md"
            write(root / reference, "Meridian.Wpf/  # Deferred WPF desktop shell retained for compatibility\n")

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertTrue(
                any(
                    finding.kind == "stale-operator-surface-language" and finding.path == reference
                    for finding in findings
                )
            )

    def test_check_catalog_drift_allows_retained_wpf_operator_surface_language(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_required_docs(root, "Shared AI documentation docs/ai/")
            write_ui_platform_policy_docs(root)
            write(
                root / ".github" / "prompts" / "sample.prompt.yml",
                "Meridian includes browser workstation and retained WPF support.\n",
            )

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertFalse(any(finding.kind == "stale-operator-surface-language" for finding in findings))

    def test_check_catalog_drift_reports_adr_citation_without_a_record(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_required_docs(root, "Shared AI documentation docs/ai/")
            write_ui_platform_policy_docs(root)
            write(root / "docs" / "adr" / "017-modular-operational-monolith.md")
            write(root / "docs" / "adr" / "historical" / "013-bounded-channel-policy.md")
            reference = ".claude/skills/meridian-blueprint/references/blueprint-patterns.md"
            write(root / reference, "Follow ADR-013 and ADR-017. Composite storage is ADR-008.\n")

            inventory = check_ai_inventory.collect_inventory(root)
            findings = [
                finding
                for finding in check_ai_inventory.check_catalog_drift(root, inventory)
                if finding.kind == "unknown-adr-reference"
            ]

            self.assertEqual([reference], [finding.path for finding in findings])
            self.assertIn("ADR-008", findings[0].message)
            self.assertNotIn("ADR-013", findings[0].message)
            self.assertNotIn("ADR-017", findings[0].message)

    def test_check_catalog_drift_skips_adr_citations_when_no_records_are_present(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_required_docs(root, "Shared AI documentation docs/ai/")
            write_ui_platform_policy_docs(root)
            write(root / "AGENTS.md", "See ADR-008.\n")

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertFalse(any(finding.kind == "unknown-adr-reference" for finding in findings))

    def test_build_payload_uses_portable_repository_identity(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)

            payload = check_ai_inventory.build_payload(root, [], [])

            self.assertEqual(".", payload["repositoryRoot"])
            self.assertEqual("Meridian-main", payload["repositoryName"])
            self.assertNotIn(str(root), check_ai_inventory.render_markdown(payload))

    def test_check_known_error_statuses_accepts_allowed_values_and_skips_template(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write(
                root / "docs" / "ai" / "ai-known-errors.md",
                "## Entry template\n\n- **Status**: open | mitigated | fixed | closed\n\n"
                "## Known issues\n\n"
                "### AI-20260101-a\n- **Status**: open\n\n"
                "### AI-20260101-b\n- **Status**: mitigated\n\n"
                "### AI-20260101-c\n- **Status**: fixed\n- **Fixed in**: #1\n\n"
                "### AI-20260101-d\n- **Status**: closed\n",
            )

            self.assertEqual([], check_ai_inventory.check_known_error_statuses(root))

    def test_check_known_error_statuses_reports_free_text_missing_and_duplicate_status(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write(
                root / "docs" / "ai" / "ai-known-errors.md",
                "### AI-20260101-free\n- **Status**: Fixed (see PR #1)\n\n"
                "### AI-20260101-none\n- **Area**: docs\n\n"
                "### AI-20260101-twice\n- **Status**: open\n- **Status**: fixed\n",
            )

            findings = check_ai_inventory.check_known_error_statuses(root)

            self.assertEqual(
                ["AI-20260101-free", "AI-20260101-none", "AI-20260101-twice"],
                [finding.name for finding in findings],
            )
            self.assertTrue(all(finding.kind == "known-error-status" for finding in findings))
            self.assertIn("'Fixed (see PR #1)'", findings[0].message)
            self.assertIn("no Status line", findings[1].message)
            self.assertIn("2 Status lines", findings[2].message)

    def test_check_catalog_drift_includes_known_error_status_findings(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_required_docs(root, "Shared AI documentation docs/ai/")
            write(root / "docs" / "ai" / "ai-known-errors.md", "### AI-20260101-x\n- **Status**: done\n")

            inventory = check_ai_inventory.collect_inventory(root)
            findings = check_ai_inventory.check_catalog_drift(root, inventory)

            self.assertTrue(any(finding.kind == "known-error-status" for finding in findings))


if __name__ == "__main__":
    unittest.main()
