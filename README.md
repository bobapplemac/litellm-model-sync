# litellm-model-sync

A small .NET 10 utility to enrich LiteLLM deployments from upstream model catalogs and add models from the CLI. No inference proxy, GUI, database, or listening ports.

Use the CLI for one-off model registration and synchronization, or run a worker alongside LiteLLM. See the [specification](SPEC.md), [CLI reference](docs/CLI.md), and [compatibility and acceptance report](docs/COMPATIBILITY.md).

```sh
dotnet run --project src/LiteLlmModelSync -- validate
dotnet run --project src/LiteLlmModelSync -- providers validate examples/providers/template.json
dotnet run --project src/LiteLlmModelSync -- providers schema
dotnet run --project src/LiteLlmModelSync -- help --all
```

## Manual operations

The built-in chat providers are OpenRouter (`openrouter`), Openference (`openference`), AI/ML API (`aimlapi`), and OpenUncensored (`openuncensored`). Their catalogs are public. To register a model from either new provider, create a LiteLLM named credential using the provider ID, put its provider API key in that credential, and grant the sidecar management key access to the corresponding named credential lookup. AI/ML API routes through `aiml/`, and OpenUncensored routes through `custom_openai/`. Both synchronize advertised metadata. Set pricing explicitly in LiteLLM if you need deployment-specific rates. See the [provider compatibility notes](docs/COMPATIBILITY.md#aiml-api-and-openuncensored).

`list <provider>` and `providers test <provider>` fetch only the upstream catalog. `status` reads local synchronization state. `doctor` checks which gateway reads the configured key can perform, including the credential lookup for every enabled provider, and reports write permissions as untested.

Set the management origin and a dedicated bearer key through the settings file or environment. Use the grants described in the [compatibility report](docs/COMPATIBILITY.md).

```sh
dotnet run --project src/LiteLlmModelSync -- inspect openrouter deepseek/deepseek-v4.1-flash-1017 --json
dotnet run --project src/LiteLlmModelSync -- add openrouter deepseek/deepseek-v4.1-flash-1017 --dry-run
dotnet run --project src/LiteLlmModelSync -- sync openference --dry-run
dotnet run --project src/LiteLlmModelSync -- sync openference
```

`add` checks the named credential and looks for an equivalent deployment before creation. It preserves the alias of an existing equivalent deployment. New deployments use a stable ID derived from the provider and exact upstream ID, so a repeated attempt cannot create another row with that ID. A key with concrete PATCH grants needs an additional grant for a newly created deployment before later synchronization can update it.

`sync` fills missing values and refreshes fields previously written and verified by the application. `--force` refreshes eligible mapped values that are available from the catalog. Add `--deployment-id` when multiple deployments match a targeted model or alias. The commands re-read before PATCH and verify afterward. LiteLLM 1.112.2 leaves a race with concurrent external edits between those checks. Dry runs read the catalog and gateway and report the changes without writing either LiteLLM or local state. Manual edits and clears to tracked fields are preserved. Use `--force` to restore ownership for eligible mapped fields.

AI/ML API, OpenRouter, and Openference supply display labels where their catalogs publish a title. Manually set or cleared display labels are preserved even during forced sync.

## Worker and state

Start the worker with `dotnet run --project src/LiteLlmModelSync -- run` or omit the command. It reconciles on startup and polls on the configured interval. It reloads provider definitions and caches catalogs and selected detail responses in memory. A manual `sync` fetches relevant catalogs afresh. Run one worker per gateway.

The worker and manual writes share the configured data directory. The OS lock on `sync.lock` is held only during an operation. A worker skips a busy poll, and a manual mutation waits up to `sync.lock_timeout_seconds`. Leave the lock file in place. Inspection and dry runs read any available state without opening the lock for writing.

`state.json` tracks verified metadata and manual overrides. Before a mutation, the utility saves the intended fields. After a restart it uses a fresh LiteLLM read to resolve that record, without replaying the prior request blindly. If state is missing or damaged, existing non-null values are preserved and missing fields can be filled. Keep the directory on a local filesystem with atomic replacement and file locking.

`status --json` includes `lastMetadataSyncUtc` for each tracked deployment. It records when the sidecar last read back all intended metadata from an acknowledged write. A deployment with no such write on record shows `null`, including records from earlier releases.

## Missing models

The default policy is `warn`. Set `missing_model_policy = "disable"` to allow blocking after `missing_model_confirmations` complete fresh refreshes. The minimum is two. The app first needs to see the deployment's exact ID in an eligible, complete catalog. Cached polls, errors, pagination, and unexpected catalog contractions do not advance the streak. Exact presence resets it. The OpenRouter seed declares completeness using its response total and next-page fields. The Openference, AI/ML API, and OpenUncensored seeds have no verified completeness signal, so they cannot drive automatic blocking.

Block status changes use the deployment's existing concrete PATCH grant and affect only that deployment ID. Set `auto_reenable_missing_models = true` separately to allow the app to re-enable a deployment it blocked. This requires the original block audit to remain visible and unchanged in LiteLLM. When audit fields are hidden, changed or missing, or a write had an uncertain outcome, review and re-enable the deployment manually. An externally unblocked deployment stays enabled for the rest of that absence episode. LiteLLM does not provide a conditional PATCH, so concurrent external changes can still race a write.

## Build and development

.NET 10 SDK is required. GNU Make is optional. Run `dotnet restore LiteLlmModelSync.slnx`, `dotnet build LiteLlmModelSync.slnx`, and `dotnet test LiteLlmModelSync.slnx`. Generate or check the source-derived artifacts with `dotnet run --project src/LiteLlmModelSync -- docs generate --output .` or `docs check --output .`. See [docs/README.md](docs/README.md).

## Sidecar deployment

Copy `.env.example` to `.env`, supply a dedicated LiteLLM management key (see Phase 0), ensure the external `docker-internal` network exists, and create `./litellm-model-sync/data` and `./litellm-model-sync/providers`. Give the data directory ownership writable by container UID 1654; provider files need only be readable. The sample Compose file is a standalone companion stack on the same external network as LiteLLM. For integration into an existing Compose stack copy the service definition; change build context/image as appropriate. No exposed ports. Optional main settings file can be mounted read-only at `/app/settings.toml` (the default discovery path in the container). Do not mount a nonexistent file. Environment variables passed through Compose supply defaults. Never copy actual secrets into the repository.

```sh
docker compose up -d --build
docker compose exec litellm-model-sync litellm-model-sync sync --dry-run
```

Build each target independently with Buildx. A builder can compile both images on one architecture.

```sh
docker buildx build --platform linux/amd64 --load -t litellm-model-sync:amd64 .
docker buildx build --platform linux/arm64 --load -t litellm-model-sync:arm64 .
```

Run `docker run --rm --network none litellm-model-sync:amd64 validate` on an AMD64 runner. On an ARM64 runner use the ARM64 tag. The [acceptance report](docs/COMPATIBILITY.md#phase-5-acceptance) records the tested environments.

The [release workflow specification](docs/RELEASE-SPEC.md) describes how to build and smoke-test a combined AMD64 and ARM64 release before publishing to GHCR.

## License

MIT.
