# =============================================================================
# Documentation
# =============================================================================

.PHONY: verify-docs docs docs-health docs-stale-mark docs-stale-update docs-hashes-refresh docs-source-readmes-sync docs-source-readmes-tree-check gen-context verify-adrs verify-provider-matrix verify-contracts verify-tooling-metadata docs-lint \
        gen-interfaces gen-structure gen-providers gen-workflows gen-workflow-manifest \
        update-claude-md docs-all check-workflow-docs-parity check-status-delivery-claims generate-icons generate-diagrams

docs: gen-context verify-adrs gen-workflow-manifest ## Generate all documentation from code
	@echo "$(GREEN)Documentation generated and verified$(NC)"

verify-docs: docs-lint check-workflow-docs-parity check-status-delivery-claims ## Canonical lane: docs command, workflow, and status-claim validation
	@python3 build/scripts/docs/check-known-lanes.py
	@echo "$(GREEN)Documentation lane verification complete$(NC)"

docs-health: ## Validate and render roadmap/source docs health artifacts
	@python3 build/scripts/docs/validate-roadmap-registry.py --summary
	@python3 build/scripts/docs/validate-source-readmes.py --summary
	@python3 build/scripts/docs/scan-source-todos.py --summary
	@python3 build/scripts/docs/render-roadmap-docs.py --summary
	@python3 build/scripts/docs/render-source-docs.py --summary
	@python3 build/scripts/docs/mark-stale-docs.py --write --summary
	@python3 build/scripts/docs/validate-doc-hashes.py --summary
	@python3 build/scripts/docs/generate-health-dashboard.py --output docs/status/doc-health-dashboard.md --json-output docs/status/doc-health-dashboard.json --summary
	@echo "$(GREEN)Documentation health lane complete$(NC)"

docs-stale-mark: ## Mark source docs with hash drift without refreshing the accepted hash baseline
	@python3 build/scripts/docs/mark-stale-docs.py --write --summary

docs-stale-update: ## Update only stale source README scaffolds and generated README blocks
	@python3 build/scripts/docs/mark-stale-docs.py --write --summary
	@python3 build/scripts/docs/sync-source-readmes.py --create-missing --stale-only --summary
	@python3 build/scripts/docs/render-source-docs.py --stale-only --summary
	@python3 build/scripts/docs/validate-source-readmes.py --summary

docs-hashes-refresh: ## Refresh source doc hash baseline after stale docs have been reviewed and updated
	@python3 build/scripts/docs/validate-doc-hashes.py --write --summary
	@python3 build/scripts/docs/validate-doc-hashes.py --summary

docs-source-readmes-sync: ## Create missing source READMEs from docs/source/data/source-modules.yml
	@python3 build/scripts/docs/sync-source-readmes.py --create-missing --summary
	@python3 build/scripts/docs/render-source-docs.py --summary
	@python3 build/scripts/docs/validate-source-readmes.py --summary

docs-source-readmes-tree-check: ## Preview nested source folders that could receive README coverage
	@python3 build/scripts/docs/sync-source-readmes.py --tree --max-depth 2 --summary

gen-context: ## Generate project-context.md from code annotations
	@echo "$(BLUE)Generating project context from code...$(NC)"
	@dotnet build $(DOCGEN_PROJECT) -c Release -v q
	@dotnet run --project $(DOCGEN_PROJECT) --no-build -c Release -- context \
		--src src/Meridian \
		--output docs/generated/project-context.md \
		--xml-docs src/Meridian/bin/Release/net10.0/Meridian.xml
	@echo "$(GREEN)Generated docs/generated/project-context.md$(NC)"

verify-adrs: ## Verify ADR index status and ADR implementation links
	@python3 build/scripts/docs/check-adr-index-status.py --summary
	@echo "$(BLUE)Verifying ADR implementation links...$(NC)"
	@dotnet build $(DOCGEN_PROJECT) -c Release -v q
	@dotnet run --project $(DOCGEN_PROJECT) --no-build -c Release -- verify-adrs \
		--adr-dir docs/adr \
		--src-dir .
	@echo "$(GREEN)ADR verification complete$(NC)"

verify-provider-matrix: ## Verify the provider capability matrix covers every adapter folder
	@python3 build/scripts/docs/check-provider-capability-matrix.py --summary

verify-contracts: build ## Verify runtime contracts at startup
	@echo "$(BLUE)Verifying contracts...$(NC)"
	dotnet run --project $(PROJECT) --no-build -c Release -- --verify-contracts

verify-tooling-metadata: ## Validate Makefile/package/dependabot path references
	@python3 build/scripts/validate-tooling-metadata.py

gen-interfaces: ## Extract interface documentation from code
	@echo "$(BLUE)Extracting interface documentation...$(NC)"
	@dotnet build $(DOCGEN_PROJECT) -c Release -v q
	@dotnet run --project $(DOCGEN_PROJECT) --no-build -c Release -- interfaces \
		--src src/Meridian \
		--output docs/generated/interfaces.md
	@echo "$(GREEN)Generated docs/generated/interfaces.md$(NC)"

gen-structure: ## Generate repository structure documentation
	@echo "$(BLUE)Generating repository structure documentation...$(NC)"
	@mkdir -p docs/generated
	@python3 build/scripts/docs/generate-structure-docs.py \
		--output docs/generated/repository-structure.md
	@echo "$(GREEN)Generated docs/generated/repository-structure.md$(NC)"

gen-providers: ## Generate provider registry documentation
	@echo "$(BLUE)Generating provider registry documentation...$(NC)"
	@mkdir -p docs/generated
	@python3 build/scripts/docs/generate-structure-docs.py \
		--output docs/generated/provider-registry.md \
		--providers-only \
		--extract-attributes
	@echo "$(GREEN)Generated docs/generated/provider-registry.md$(NC)"

gen-workflows: ## Generate workflows overview documentation
	@echo "$(BLUE)Generating workflows overview documentation...$(NC)"
	@mkdir -p docs/generated
	@python3 build/scripts/docs/generate-structure-docs.py \
		--output docs/generated/workflows-overview.md \
		--workflows-only
	@echo "$(GREEN)Generated docs/generated/workflows-overview.md$(NC)"

gen-workflow-manifest: ## Generate workflow manifest docs snippets and drift artifacts
	@echo "$(BLUE)Generating workflow manifest artifacts...$(NC)"
	@python3 build/scripts/docs/generate-workflow-manifest.py
	@echo "$(GREEN)Generated workflow manifest artifacts$(NC)"

update-claude-md: gen-structure ## Update CLAUDE.md repository structure
	@echo "$(BLUE)Updating CLAUDE.md repository structure...$(NC)"
	@python3 build/scripts/docs/update-claude-md.py \
		--claude-md CLAUDE.md \
		--structure-source docs/generated/repository-structure.md
	@echo "$(GREEN)Updated CLAUDE.md$(NC)"

generate-icons: ## Generate documentation icon assets via npm script
	@npm run generate-icons

generate-diagrams: ## Generate documentation diagrams via npm script
	@npm run generate-diagrams

docs-lint: ## Validate documented make/pwsh command snippets resolve to real targets/scripts
	@python3 build/scripts/docs/lint-command-snippets.py

docs-all: gen-context gen-interfaces gen-structure gen-providers gen-workflows verify-adrs ## Generate all documentation
	@echo "$(GREEN)All documentation generated$(NC)"

check-workflow-docs-parity: ## Validate docs workflow command parity and generate remediation report
	@python3 scripts/check_workflow_docs_parity.py --report artifacts/docs/workflow-docs-parity-report.md
	@echo "$(GREEN)Workflow docs parity check complete$(NC)"

check-status-delivery-claims: ## Validate status docs reference latest pass packet and avoid live-readiness claims
	@python3 scripts/check_status_delivery_claims.py
	@echo "$(GREEN)Status delivery-claim validation complete$(NC)"
