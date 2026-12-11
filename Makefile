.DEFAULT_GOAL := help
DOTNET ?= dotnet
CONFIGURATION ?= Debug
SOLUTION ?= LiteLlmModelSync.slnx
PROJECT ?= src/LiteLlmModelSync
ARGS ?=
COMPOSE ?= docker compose

.PHONY: help restore build release test clean format lint run publish docs docs-check docker-build docker-up docker-down docker-logs
help: ## Show all targets and overridable variables (default)
	@printf '%s\n' 'Targets:'
	@awk 'BEGIN {FS = ":.*## "}; /^[a-zA-Z_-]+:.*## / {printf "  %-20s %s\n", $$1, $$2}' $(MAKEFILE_LIST)
	@printf '\n%s\n' 'Variables (override on command line):' '  DOTNET          dotnet executable' '  CONFIGURATION   Debug or Release (default Debug)' '  SOLUTION        Solution path' '  PROJECT         Application project path' '  ARGS            Arguments for make run' '  COMPOSE         Docker Compose executable/command'
restore: ## Restore NuGet packages
	$(DOTNET) restore $(SOLUTION)
build: ## Build the solution using CONFIGURATION
	$(DOTNET) build $(SOLUTION) -c $(CONFIGURATION)
release: ## Build the solution in Release configuration
	$(DOTNET) build $(SOLUTION) -c Release
test: ## Run automated tests
	$(DOTNET) test $(SOLUTION) -c $(CONFIGURATION)
clean: ## Clean .NET build outputs
	$(DOTNET) clean $(SOLUTION) -c $(CONFIGURATION)
format: ## Apply dotnet formatting
	$(DOTNET) format $(SOLUTION)
lint: ## Verify source formatting without changing files
	$(DOTNET) format $(SOLUTION) --verify-no-changes
run: ## Run locally with optional ARGS
	$(DOTNET) run --project $(PROJECT) -- $(ARGS)
publish: ## Publish Release binaries
	$(DOTNET) publish $(PROJECT) -c Release
docs: ## Regenerate source-derived documentation, examples and schema
	$(DOTNET) run --project $(PROJECT) -- docs generate --output .
docs-check: ## Fail if generated documentation differs from source
	$(DOTNET) run --project $(PROJECT) -- docs check --output .
docker-build: ## Build companion container image
	$(COMPOSE) build
docker-up: ## Start companion stack in background
	$(COMPOSE) up -d
docker-down: ## Stop companion stack without deleting persistent data
	$(COMPOSE) down
docker-logs: ## Follow companion container logs
	$(COMPOSE) logs -f
