# =============================================================================
# Build, Run, Format, Watch & Publish
# =============================================================================

.PHONY: bootstrap verify-fast verify-full verify-release \
        build build-quick build-web-workstation run run-backfill run-selftest \
        lint format format-check \
        watch watch-build \
        install-hooks hooks-status uninstall-hooks push-readiness pr-overlap setup-dev \
        clean \
        benchmark bench-quick bench-filter bench-velocity \
        publish publish-linux publish-windows publish-macos \
        pre-pr pre-pr-full

build: ## Build the project (Release)
	@echo "$(BLUE)Building with observability...$(NC)"
	@BUILD_VERBOSITY=$(BUILD_VERBOSITY) $(BUILDCTL) build --project $(PROJECT) --configuration Release

build-quick: build-web-workstation ## Fast incremental build for the active browser workstation lane

build-web-workstation: ## Fast isolated browser workstation host build (Debug, no apphost)
	@python3 build/python/cli/buildctl.py build --project Meridian.WebWorkstation.slnf --configuration Debug --verbosity quiet --isolation-key web-workstation-dev --property UseAppHost=false

bootstrap: setup-dev ## Canonical lane: bootstrap local development prerequisites and quick validation

verify-fast: ## Run the canonical .NET and browser validation lanes
	bash scripts/ci.sh --lane verify-fast

verify-full: pre-pr-full ## Canonical lane: full pre-PR validation with coverage
	@echo "$(GREEN)verify-full lane complete$(NC)"

verify-release: publish ## Canonical lane: release publish validation across supported platforms

run: setup-config ## Run the collector
	@echo "$(BLUE)Running collector...$(NC)"
	dotnet run --project $(PROJECT) -- --http-port $(HTTP_PORT) --watch-config

run-backfill: setup-config ## Run historical backfill
	@echo "$(BLUE)Running backfill...$(NC)"
	@if [ -z "$(SYMBOLS)" ]; then \
		dotnet run --project $(PROJECT) -- --backfill; \
	else \
		dotnet run --project $(PROJECT) -- --backfill --backfill-symbols $(SYMBOLS); \
	fi

run-selftest: ## Run self-tests
	dotnet run --project $(PROJECT) -- --selftest

lint: ## Check code formatting (solution-wide)
	dotnet format Meridian.sln --verify-no-changes --verbosity normal

format: ## Auto-fix code formatting
	dotnet format Meridian.sln
	@echo "$(GREEN)Formatting applied$(NC)"

format-check: ## Check formatting and show diff of needed changes
	@dotnet format Meridian.sln --verify-no-changes --verbosity diagnostic 2>&1 || \
		{ echo ""; echo "$(YELLOW)Run 'make format' to auto-fix these issues.$(NC)"; exit 1; }

watch: ## Watch for changes and re-run tests (C# unit tests)
	@echo "$(BLUE)Watching for changes... (Ctrl+C to stop)$(NC)"
	dotnet watch test --project $(TEST_PROJECT) -- --filter "Category!=Integration" --verbosity quiet --nologo

watch-build: ## Watch for changes and rebuild
	@echo "$(BLUE)Watching for changes... (Ctrl+C to stop)$(NC)"
	dotnet watch build --project $(PROJECT)

ifeq ($(strip $(FORCE)),1)
install-hooks: private override hook_install_arg := --force
else
install-hooks: private override hook_install_arg :=
endif
install-hooks: ## Enable the tracked hooks; refuses to replace other hooks (FORCE=1 to override)
	@./scripts/dev/install-git-hooks.sh $(hook_install_arg)

hooks-status: ## Report whether the tracked hooks are active (read-only)
	@./scripts/dev/install-git-hooks.sh --check

uninstall-hooks: ## Remove Meridian's core.hooksPath and restore any previous value
	@./scripts/dev/install-git-hooks.sh --uninstall

push-readiness: ## Predict pre-push hook results and publication readiness (read-only; BASE=origin/main; MERGE=1 also checks the merge with BASE)
	@$(BUILDCTL) push-readiness --base $(or $(BASE),origin/main) $(if $(MERGE),--merge-preview,)

pr-overlap: ## List open PRs touching the same src/<Project>/ dirs and new uses of removed names (read-only; BASE=origin/main)
	@$(BUILDCTL) pr-overlap --base $(or $(BASE),origin/main)

setup-dev: ## Check prerequisites, then configure, build, and run focused tests
	@echo "$(BLUE)Setting up development environment...$(NC)"
	@echo ""
	@echo "$(BLUE)[1/4] Checking prerequisites...$(NC)"
	@$(BUILDCTL) doctor --profile unit-test
	@echo ""
	@echo "$(BLUE)[2/4] Configuring hooks and local settings...$(NC)"
	@$(MAKE) install-hooks
	@$(MAKE) setup-config
	@echo ""
	@echo "$(BLUE)[3/4] Restoring packages and building sequentially...$(NC)"
	@$(BUILDCTL) build --project Meridian.sln --configuration Debug --verbosity quiet
	@echo "  $(GREEN)Restore + build succeeded$(NC)"
	@echo ""
	@echo "$(BLUE)[4/4] Running quick test...$(NC)"
	@$(BUILDCTL) test --project $(TEST_PROJECT) --configuration Debug --verbosity quiet --filter "Category!=Integration" --queue
	@echo ""
	@echo "$(GREEN)Development environment ready!$(NC)"
	@echo "  Run 'make watch' to start test-on-save mode"
	@echo "  Run 'make run' to start the desktop-local backend"

clean: ## Clean build artifacts
	@echo "$(BLUE)Cleaning...$(NC)"
	dotnet clean --verbosity quiet
	rm -rf bin/ obj/ publish/ TestResults/
	@echo "$(GREEN)Clean complete$(NC)"

benchmark: ## Run full benchmarks
	@echo "$(BLUE)Running benchmarks...$(NC)"
	dotnet run --project $(BENCHMARK_PROJECT) -c Release

bench-quick: ## Run quick bottleneck benchmarks (~10 min)
	@echo "$(BLUE)Running quick bottleneck benchmarks...$(NC)"
	@if [ -x benchmarks/run-bottleneck-benchmarks.sh ]; then \
		./benchmarks/run-bottleneck-benchmarks.sh --quick; \
	else \
		dotnet run --project $(BENCHMARK_PROJECT) -c Release -- --filter "*EndToEnd*|*Pipeline*" --job short; \
	fi

bench-filter: ## Run specific benchmarks (FILTER required, e.g. FILTER=*Collector*)
	@echo "$(BLUE)Running benchmarks matching $(FILTER)...$(NC)"
	dotnet run --project $(BENCHMARK_PROJECT) -c Release -- --filter "$(FILTER)" --memory --job short

bench-velocity: ## Run high-velocity benchmark profile for collector/pipeline throughput
	@echo "$(BLUE)Running high-velocity benchmark profile...$(NC)"
	dotnet run --project $(BENCHMARK_PROJECT) -c Release -- --filter "*Collector*|*EndToEndPipeline*|*EventPipeline*" --job velocity --memory

publish: ## Publish for all platforms
	@echo "$(BLUE)Publishing for all platforms...$(NC)"
	./build/scripts/publish/publish.sh

publish-linux: ## Publish for Linux x64
	./build/scripts/publish/publish.sh linux-x64

publish-windows: ## Publish for Windows x64
	./build/scripts/publish/publish.sh win-x64

publish-macos: ## Publish for macOS x64
	./build/scripts/publish/publish.sh osx-x64

pre-pr: lint test ## Run formatting and the CI .NET test roster before pushing
	@echo ""
	@echo "$(GREEN)All pre-PR checks passed!$(NC)"
	@echo "Ready to push and open a pull request."

pre-pr-full: lint test-all ## Full pre-PR validation (format + all tests with coverage)
	@echo ""
	@echo "$(GREEN)Full pre-PR validation passed!$(NC)"
