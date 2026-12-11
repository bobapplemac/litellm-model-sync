.DEFAULT_GOAL := build
IMAGE ?= ghcr.io/bobapplemac/litellm-model-sync
SOURCE_URL ?= https://github.com/bobapplemac/litellm-model-sync
DOCKER ?= docker
DOTNET ?= dotnet
CONFIGURATION ?= Debug
SOLUTION ?= LiteLlmModelSync.slnx
PROJECT ?= src/LiteLlmModelSync
ARGS ?=
COMPOSE ?= $(DOCKER) compose
QEMU_AMD64 ?=
QEMU_ARM64 ?=

export IMAGE SOURCE_URL DOCKER QEMU_AMD64 QEMU_ARM64

.PHONY: help build test-prepare test smoke publish publish-beta restore clean format lint run docs docs-check docker-up docker-down docker-logs
help: ## Show all targets and overridable variables
	@printf '%s\n' 'Targets:'
	@awk 'BEGIN {FS = ":.*## "}; /^[a-zA-Z_-]+:.*## / {printf "  %-20s %s\n", $$1, $$2}' $(MAKEFILE_LIST)
	@printf '\n%s\n' 'Overrides and defaults:' '  IMAGE          ghcr.io/bobapplemac/litellm-model-sync' '  SOURCE_URL     https://github.com/bobapplemac/litellm-model-sync' '  DOCKER         docker' '  QEMU_AMD64     optional path to a static x86-64 emulator' '  QEMU_ARM64     optional path to a static AArch64 emulator' '  DOTNET         dotnet' '  CONFIGURATION  Debug' '  SOLUTION       LiteLlmModelSync.slnx' '  PROJECT        src/LiteLlmModelSync' '  ARGS           empty' '  COMPOSE        DOCKER compose'
build: ## Build local AMD64 and ARM64 candidates without cache (default)
	bash scripts/release.sh build
test-prepare: ## Prepare the local .NET SDK image and NuGet packages (may fetch)
	bash scripts/release.sh test-prepare
test: ## Run .NET tests and docs check inside a disposable offline SDK container
	bash scripts/release.sh test
smoke: ## Smoke-test both images and exercise the release flow offline
	bash scripts/release.sh smoke
publish: ## Test the existing candidates and publish the next combined official image
	bash scripts/release.sh publish
publish-beta: ## Test the existing candidates and publish a combined beta image
	bash scripts/release.sh publish-beta
restore: ## Restore NuGet packages for the native .NET CLI
	$(DOTNET) restore $(SOLUTION)
clean: ## Clean native .NET build outputs
	$(DOTNET) clean $(SOLUTION) -c $(CONFIGURATION)
format: ## Apply dotnet formatting
	$(DOTNET) format $(SOLUTION)
lint: ## Verify source formatting without changing files
	$(DOTNET) format $(SOLUTION) --verify-no-changes
run: ## Run locally with optional ARGS
	$(DOTNET) run --project $(PROJECT) -- $(ARGS)
docs: ## Regenerate source-derived documentation, examples and schema
	$(DOTNET) run --project $(PROJECT) -- docs generate --output .
docs-check: ## Fail if generated documentation differs from source
	$(DOTNET) run --project $(PROJECT) -- docs check --output .
docker-up: ## Start companion stack in background
	$(COMPOSE) up -d
docker-down: ## Stop companion stack without deleting persistent data
	$(COMPOSE) down
docker-logs: ## Follow companion stack logs
	$(COMPOSE) logs -f
