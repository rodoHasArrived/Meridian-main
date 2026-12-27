# =============================================================================
# Tests
# =============================================================================

.PHONY: test test-unit test-fsharp test-integration test-scenario test-all test-coverage \
        integration-env-plan integration-env-up integration-env-run integration-env-down

# Keep the historical C# aggregate when using the default project. A caller's
# TEST_PROJECT override remains a focused run. Recursive expansion is deliberate:
# the root Makefile sets TEST_PROJECT after loading this module.
CSHARP_UNIT_TEST_PROJECTS = $(TEST_PROJECT) $(if $(filter tests/Meridian.Tests/Meridian.Tests.csproj,$(TEST_PROJECT)),tests/Meridian.Contracts.UnitTests/Meridian.Contracts.UnitTests.csproj tests/Meridian.Core.UnitTests/Meridian.Core.UnitTests.csproj)

# Use the CI roster as the only aggregate project list. The runner builds with
# --no-restore, so restore here before running it from a fresh checkout.
DOTNET_CI_TEST_ARGS ?=

test: ## Run the CI .NET test roster (excludes integration and performance tests)
	@echo "$(BLUE)Running CI .NET tests...$(NC)"
	dotnet restore Meridian.sln -p:EnableWindowsTargeting=true
	python3 build/scripts/ci/run-dotnet-ci-tests.py $(DOTNET_CI_TEST_ARGS)

test-unit: ## Run C# unit tests only (fastest)
	@echo "$(BLUE)Running C# unit tests...$(NC)"
	@set -e; for project in $(CSHARP_UNIT_TEST_PROJECTS); do \
		$(BUILDCTL) test --project "$$project" --filter "Category!=Integration" --queue; \
	done

test-fsharp: ## Run F# tests only
	@echo "$(BLUE)Running F# tests...$(NC)"
	$(BUILDCTL) test --project tests/Meridian.FSharp.Tests/Meridian.FSharp.Tests.fsproj --queue

test-integration: ## Run integration tests (no database setup; use integration-env-* for PostgreSQL-backed suites)
	@echo "$(BLUE)Running integration tests...$(NC)"
	$(BUILDCTL) test --project $(TEST_PROJECT) --filter "Category=Integration" --queue

# Local rehearsal of Meridian CI / integration-gate against an isolated loopback PostgreSQL.
# EXTERNAL=1 uses a server you already run (password in MERIDIAN_LOCAL_PG_PASSWORD) instead of
# a disposable container; SUITE narrows to one suite, FILTER adds a dotnet test filter.
INTEGRATION_ENV_ARGS = $(if $(EXTERNAL),--external,) $(if $(PORT),--port $(PORT),)

integration-env-plan: ## Show the local integration-gate rehearsal target, suites and commands (read-only)
	@$(BUILDCTL) integration-env plan $(INTEGRATION_ENV_ARGS) $(if $(SUITE),--suite $(SUITE),)

integration-env-up: ## Start (or reuse) the isolated integration PostgreSQL and create its databases
	@$(BUILDCTL) integration-env up $(INTEGRATION_ENV_ARGS)

integration-env-run: ## Rehearse integration-gate suites locally (SUITE=, FILTER=, NO_BUILD=1)
	@$(BUILDCTL) integration-env run $(INTEGRATION_ENV_ARGS) $(if $(SUITE),--suite $(SUITE),) \
		$(if $(FILTER),--filter "$(FILTER)",) $(if $(NO_BUILD),--no-build,)

integration-env-down: ## Remove the integration PostgreSQL container this checkout created
	@$(BUILDCTL) integration-env down $(INTEGRATION_ENV_ARGS)

test-scenario: ## Run operator-style scenario tests only (multi-step workflow exercises)
	@echo "$(BLUE)Running scenario tests...$(NC)"
	$(BUILDCTL) test --project Meridian.sln --filter "Category=Scenario" --queue

test-all: ## Run all tests with coverage report (including scenario tests)
	@echo "$(BLUE)Running all tests with coverage...$(NC)"
	$(BUILDCTL) test --project Meridian.sln \
		--collect "XPlat Code Coverage" \
		--results-directory ./TestResults \
		--settings tests/coverlet.runsettings \
		--filter "Category!=Integration&Category!=Performance" \
		--queue
	@echo "$(GREEN)Coverage reports at ./TestResults/$(NC)"

test-coverage: ## Run tests with coverage (alias for test-all)
	@$(MAKE) test-all
