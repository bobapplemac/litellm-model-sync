# LiteLLM compatibility and acceptance

## AI/ML API and OpenUncensored

- AI/ML API's public catalog returned 357 unique chat-completions records with the endpoint type filter and expanded modalities and capabilities. The unfiltered catalog can repeat an ID across endpoint types. The manifest uses `aiml/{modelId}` and the pinned adapter's `https://api.aimlapi.com/v1` base. Catalog aliases can match existing deployments for metadata sync. Pricing requires selecting the applicable fixed or variable units, thresholds and token basis, so the manifest leaves prices unmapped. [Catalog contract](https://docs.aimlapi.com/api-references/service-endpoints/complete-model-list) · [Pinned LiteLLM adapter](https://github.com/BerriAI/litellm/blob/9188ff7f8306f9be0ccf5f70fd6481d4c80c19ac/litellm/llms/aiml/chat/transformation.py)
- OpenUncensored's public `/v1/models` returned 62 unique chat records. Image and video use separate endpoints. The manifest uses the bare upstream ID with `custom_llm_provider: custom_openai` and `https://api.openuncensored.com/v1`. Existing adapter-prefixed deployments remain eligible for sync. The manifest maps context and vision. In the public detail response for `deepseek-v4.1-flash-1017-uncensored-thinking`, backend rates and tool support differed by backend. The manifest leaves rates and tool support unmapped. It also leaves output limits and reasoning efforts unknown. [OpenUncensored API docs](https://openuncensored.com/docs) · [Pinned LiteLLM provider resolution](https://github.com/BerriAI/litellm/blob/9188ff7f8306f9be0ccf5f70fd6481d4c80c19ac/litellm/litellm_core_utils/get_llm_provider_logic.py#L250)
- Neither catalog establishes the completeness required for automatic blocking. Registration and sync use fixture-backed HTTP tests. Live named-credential routing, inference, billing and client discovery for these providers remain unverified.

## Authorized development gateway

The development gateway ran LiteLLM 1.112.2 with PostgreSQL-backed models enabled. The installed package and its local OpenAPI reported that version. This follow-up used the internal proxy over SSH; the SSH host key was accepted on first connection with the operator's approval. The live work used management APIs and the normal inference routes. It required no gateway restart or routing, credential rotation, Compose, network, or direct database application-data changes.

### Backup and live changes

- Before the first API mutation, created `/opt/litellm/backups/model-sync-phase0-20261206T192829Z.ArTjjO/litellm.pgcustom` on the SSH host. This is a mode 0600 PostgreSQL custom-format archive of the `litellm` database, 388,078 bytes. `pg_restore --list` verified its table of contents. No restore was performed. SHA-256 `c681e6f2bcc06572ee57632e4d5adfbb281cc0301b8db44c7032e03fa46c68e7`.
- Created and retained the dedicated `litellm-model-sync` admin user and revocable virtual key. The key is stored on the SSH host at `/root/.config/litellm-model-sync/management-key`, root-owned and mode 0600. The key was not copied into the repository. It grants the two inventory routes, model creation, all 19 concrete current deployment PATCH URLs and the two named credential checks.
- The actual key read all 19 rows via both inventory routes and resolved both named credentials with masked values. Requests for inference, key inspection/generation, user creation, config update, model delete, legacy model update, dedicated block/unblock, credential collection and ordinary credential mutations returned 403. Concrete PATCH and create returned 200. A concrete PATCH still carries full endpoint semantics, including routing and top-level `blocked`. The named lookup grants are path-only and retain the overlapping credential path limitation observed in the isolated test below. Automatic approval review rejected provisioning a broad wildcard key because it would enable model deletion and other unenumerated operations. The provisioned key omits that wildcard. An administrator must add a concrete grant for a new deployment before the sidecar can PATCH it.
- The one-time reconciliation wrote missing fields on **18 existing deployments**, 11 OpenRouter and seven Openference. Each PATCH returned 200 and the targeted read-back verified the intended fields, with the original alias, deployment ID, provider credential, upstream ID and remaining routing parameters preserved. Existing non-null metadata was retained. Added base rates where absent, including three Openference free variants with explicit zero, one OpenRouter cache-write rate and three Openference off-peak schedules. OpenRouter's `amazon/ergo-1.0:floor` was left unchanged because only its base catalog ID matched. Fresh direct catalog fetches after the write produced **zero changes** and the same 19-row inventory. This was a Phase 0 harness, before implementation of the synchronizer.

### Catalogs, live discovery and inference

- Unauthenticated GET returned 464 unique OpenRouter records and 67 unique Openference records. From the LiteLLM container, Openference returned 403 with the default Python user agent and 200 with `User-Agent: litellm-model-sync/0.1`. A fresh check with that identifying header returned HTTP 200 for both providers directly from the container. Both provider seeds can use public catalog reads. An explicitly configured environment secret remains the supported fallback for catalogs that require authentication. The Openference-registered provider key remains usable for inference through LiteLLM with no extraction. A denied or filtered catalog must not advance absence confirmations. [OpenRouter catalog API](https://openrouter.ai/docs/api/api-reference/models/get-models)
- The checked-in Openference selection still matched the live seven records on mapped costs, capabilities, effort arrays and limits. The complete observed payload also included 62 text-output and five image-output records, 24 explicit output limits, 58 cache-read prices, 33 off-peak blocks and three free expiries. Use eligibility in the seed to keep image-only records outside chat registration. OpenRouter's live Qwen4 Max supplied `pricing.input_cache_write`; Qwen3.8 Flash advertised reasoning with a token-budget hint and omitted an effort list. DeepSeek standard, batch and TEE IDs shared a canonical slug. Exact IDs win. A suffix-stripped or non-unique canonical match cannot justify variant prices or disappearance. OpenRouter conditional price overrides remain diagnostic until explicitly supported. [OpenRouter catalog and pricing fields](https://github.com/OpenRouterTeam/docs/blob/main/guides/overview/models.mdx)
- A separate inference-scoped key saw the recorded DeepSeek context/output/effort and cost fields through `/v1/model/info`. OpenRouter exposed `none/low/high/max` and the Openference free variant exposed `low/high/max` with zero base rates. On real inference, OpenRouter DeepSeek accepted `low` and returned a requested function tool call with `none`. Paid Openference DeepSeek accepted `low` and returned a reasoning field. Its response cost was USD 0.0000369 for 42 input and 51 output tokens during the active window, matching its catalog off-peak rate calculation. The Openference free variant returned HTTP 400 both with `low` and with effort omitted. Its cause remains unresolved. Discovery and zero prices do not demonstrate that that variant is callable. No provider invoice was checked.
- For missing-model behavior, created two temporary deployments under one alias using the OpenRouter named credential and no inline provider key. Both answered by ID. The harness simulated two complete absence refreshes, kept the first deployment enabled after one, and used `POST /model/block` after two. That deployment gave HTTP 503; the alias still returned HTTP 200 on its sibling. On simulated return it stayed blocked with automatic re-enable off. The ownership-checked `POST /model/unblock` restored HTTP 200. This exercised the API with synthetic absence inputs. The Phase 0 harness did not exercise the application scheduler, persisted ownership or manual-intent handling. Both temporary deployments were deleted via the management API, both short-lived inference keys were revoked and returned 401, and the final inventory was 19.
- The pinned public OpenCode plugin uses `max_input_tokens` as the context value, falling back to legacy `max_tokens`, and uses `max_output_tokens` for output. It converts the per-token discovery rates to per-million values and treats explicit effort arrays, including empty arrays, as authoritative when reasoning is enabled. `supports_reasoning: false` takes precedence. This establishes a discovery compatibility reason for publishing catalog context in the input field, while LiteLLM's router may interpret that field as an input limit. The installed OpenCode/Paseo build, its cache refresh and actual compaction behavior were unavailable for direct testing. Provider acceptance of every advertised effort, especially the `max` translation observed below, remains unverified. [Pinned OpenCode limit and cost mapping](https://github.com/yuseferi/opencode-litellm/blob/c65746b9ac8dea889deb567f1823820ed0018534/src/plugin/index.ts#L360) · [Pinned effort resolution](https://github.com/yuseferi/opencode-litellm/blob/c65746b9ac8dea889deb567f1823820ed0018534/src/utils/reasoning-efforts.ts#L23)

## Isolated verification environment

On December 6, 2026, the official LiteLLM **1.112.2** image ran against disposable PostgreSQL 16.11 on an internal Docker network with no published ports. The image manifest digest was `sha256:3c608333c550304e7fbfa2bcfc0cb9d6a901bba99d9b797d0ea1e3dcb268ed6f` and the tested image was AMD64. The image revision, upstream tag and reviewed source matched commit `9188ff7f8306f9be0ccf5f70fd6481d4c80c19ac`. Installed package metadata and the running proxy's `GET /openapi.json` both reported `1.112.2`. The proxy had database-backed models enabled and no Enterprise license. All credentials, deployments and upstream responses were synthetic. The upstream was a local HTTP mock that reported received model, effort, token parameter and credential match. The production gateway, live provider catalogs and the user's client installations were outside the experiment. [Release and image](https://github.com/BerriAI/litellm/releases/tag/v1.112.2)

| Contract | Phase 0 result |
| --- | --- |
| Deployment listing and creation | Verified for global DB deployments and a YAML control. A key's model scope changes visibility. |
| Restricted management identity | Revocable admin-owned virtual key verified with concrete update paths. A native allowlist for arbitrary new deployment IDs plus read-only credential lookup was not established. |
| Named credentials | Masked list and lookup verified. Named reference also worked for routing. Authenticated catalogs need an explicit environment secret on this version. |
| Partial update | Ordinary metadata merge verified with an explicit matching nested ID. Conditional concurrency control was unavailable in the test. |
| Individual disable and re-enable | Per-deployment chat routing verified, including a shared alias. Automatic ownership handling remains a separate gate. |
| Context, reasoning and pricing | Metadata and mock-adapter behavior verified in part. Real provider behavior, client behavior and spend reconciliation remain open. |

## Deployment discovery and creation

- `GET /model/info` and `GET /v1/model/info` returned HTTP 200 with `{"data":[{"model_name":"…","litellm_params":{…},"model_info":{…}}]}`. With no model allowlist and no team membership, the management key saw the same global rows as the bootstrap admin, including both deployments sharing one alias and a YAML row with `db_model: false`. A model-scoped inference key saw only permitted aliases. Both routes expose the same handler. `GET /model/info?litellm_model_id=<id>` returned a one-item `data` list in the test and is suitable for re-read. Treat inventory as a view of the loaded router, subject to key/team scope, listing callbacks and health settings. It is not proof of every stored deployment. A synthetic team-model create returned 403 requiring Enterprise, so team-private visibility and mutation are unverified. [Pinned list handler](https://github.com/BerriAI/litellm/blob/9188ff7f8306f9be0ccf5f70fd6481d4c80c19ac/litellm/proxy/proxy_server.py#L19026)
- `POST /model/new` takes a `Deployment` and returned HTTP 200 with `model_id`, `model_name`, object-valued `litellm_params` and `model_info`, `blocked` and audit fields. The following is the synthetic request shape. The named reference, adapter-qualified model, API base and public alias were present on subsequent listing. The mock received the exact upstream ID, including spaces, and the expected bearer without the create request carrying the bearer. [Pinned create handler](https://github.com/BerriAI/litellm/blob/9188ff7f8306f9be0ccf5f70fd6481d4c80c19ac/litellm/proxy/management_endpoints/model_management_endpoints.py#L3234)

  ```json
  {
    "model_name": "phase0-shared",
    "litellm_params": {
      "model": "custom_openai/Phase0 A",
      "api_base": "http://mock:8090/v1",
      "litellm_credential_name": "phase0-provider"
    },
    "model_info": {"id": "phase0-a", "mode": "chat", "supports_reasoning": true}
  }
  ```

- An unknown named credential still yielded HTTP 200 and a listed deployment. Preflight the credential independently. LiteLLM accepted a second row with another ID and the same alias and upstream; reusing the same ID yielded a generic 500. Use the inventory and identity comparison for deduplication and re-read after an uncertain POST. A duplicate-ID error is insufficient to classify an operation as successful. Mutation responses are not the source of effective metadata or a safe diagnostic dump.

## Management identity and named credentials

An administrator provisioned a dedicated user via `POST /user/new` with `{"user_id":"phase0-admin","user_role":"proxy_admin","auto_create_key":false}`. The administrator then called `POST /key/generate` with this tested shape. The bootstrap master key was used only for administration of the lab, never as the sidecar's test key. Revoking a test virtual key with `POST /key/delete` and `{"keys":["<redacted>"]}` changed its inventory check to HTTP 401. [Virtual key documentation](https://docs.litellm.ai/docs/proxy/virtual_keys) · [Pinned route checks](https://github.com/BerriAI/litellm/blob/9188ff7f8306f9be0ccf5f70fd6481d4c80c19ac/litellm/proxy/auth/route_checks.py#L176)

```json
{
  "user_id": "phase0-admin",
  "key_alias": "phase0-concrete-update",
  "models": [],
  "allowed_routes": [
    "/model/info",
    "/v1/model/info",
    "/model/new",
    "/model/phase0-a/update"
  ]
}
```

- A concrete deployment path authorized PATCH. Both `/model/{model_id}/update` and `/model/*/update` returned 403 when used as grants for a concrete URL. A broad model prefix admitted the delete route to request validation. With concrete model paths and no credentials grants, the key returned 403 for chat inference, model deletion, legacy model update, key generation, user creation, config update, provider credential creation/update/deletion and the dedicated block/unblock routes. An earlier template trial also denied key inspection. Deletion probes used invalid bodies and performed no deletion. The concrete grants require operator changes as deployment IDs change. These are path grants with no method or body restriction. In particular the allowed PATCH can modify routing or block a deployment even when the dedicated block routes are denied.
- `GET /credentials` yielded `{"success":true,"credentials":[{"credential_name":"…","credential_values":{"api_key":"<masked>"},"credential_info":{…},"display_name":null,"source":"db"}]}`. `GET /credentials/by_name/<name>` returned the credential object directly, with 404 for an unknown name under the lab admin key. `GET /credentials/by_model/<deployment-id>` returned a derived credential item for the model. The named GET and list both masked the synthetic API key even for the lab master. The pinned deployment lookup uses the same masking helper. Treat these read surfaces as identity and existence checks only. No supported plaintext global named-provider retrieval was identified in the pinned API. [Pinned credential endpoints](https://github.com/BerriAI/litellm/blob/9188ff7f8306f9be0ccf5f70fd6481d4c80c19ac/litellm/proxy/credential_endpoints/endpoints.py#L419)
- Granting `/credentials` allowed both listing and `POST /credentials` to reach the server, with HTTP 422 for a deliberately invalid creation body. It also allowed descendant lookups. For by-name, concrete paths and a trailing wildcard matched. The OpenAPI template and its source path-converter form returned 403 as grants. Even a concrete named GET grant admitted a PATCH at the same URL to body validation because the generic credential mutation route accepts path-shaped names. A native path allowlist therefore does not provide a credential read-only boundary. No separately scoped service identity or method-aware operator policy was tested.
- The first production write gate is provisioning. For fixed deployments the concrete model path pattern above is a useful baseline. Dynamic IDs and credential existence checks need an independently verified restriction, such as the operator's existing method-aware management ingress with the direct backend inaccessible to the sidecar. Verify its allowed and denied requests before enabling writes. Keep one configured runtime bearer. No automatic broad grants or master fallback. If an Openference catalog endpoint requires authentication, configure an explicit environment secret. Inference registration still references the LiteLLM named credential. If the sidecar cannot verify the named credential through an authorized read, fail the add preflight.

## Partial metadata updates and conflicts

`PATCH /model/<deployment-id>/update` takes `PatchModelRequest`. The pinned implementation shallow-merges metadata and rereads/rewrites a row. The synthetic response was HTTP 200 with the same outer row shape as create. A request with omitted nested ID returned a newly generated `model_info.id` in the mutation response even though the subsequent listing still used the original deployment ID. Since LiteLLM's `ModelInfo` generates an ID on omission, always include the exact ID read for the target in the nested object and use the read-back to verify the operation. [Pinned PATCH merge](https://github.com/BerriAI/litellm/blob/9188ff7f8306f9be0ccf5f70fd6481d4c80c19ac/litellm/proxy/management_endpoints/model_management_endpoints.py#L1580) · [Pinned model-info identity](https://github.com/BerriAI/litellm/blob/9188ff7f8306f9be0ccf5f70fd6481d4c80c19ac/litellm/types/router.py#L368)

```json
{
  "model_info": {
    "id": "phase0-a",
    "supports_vision": false,
    "reasoning_effort_levels": ["low", "high"]
  }
}
```

- `false`, a replacement effort list, an empty effort list and a synthetic empty array round-tripped. An unknown nested field survived omission, an explicitly submitted unknown object round-tripped its nested zero and false, and null on an ordinary unknown field left its prior value. The tested alias, named credential, underlying model, API base, runtime parameters, access-group fields and same-alias sibling stayed unchanged. Merge is at the field boundary, so a supplied array or object replaces that field. Avoid nulls in sidecar patches because some fields, including mirrored pricing, have special clear behavior. The pinned parser also supplies model-info defaults and has special cases for derived fields. These results authorize a narrow payload on ordinary global DB models; they do not establish arbitrary-field or team-model safety.
- A nonexistent ID returned 404. GET supplied no ETag and a PATCH with a deliberately stale `If-Match` applied successfully. Re-read the target's identity and relevant metadata just before sending the delta, then verify by ID after the write. There is still a race with the GUI or another writer between the re-read and PATCH, and inside the server-side merge. A process lock only coordinates sidecar callers.

## Individual disable and re-enable

`POST /model/block` and `POST /model/unblock` take `{"model_id":"<deployment-id>"}` and returned 200 with an updated row. The same effect was observed using PATCH with top-level `{"blocked":true}` and `{"blocked":false}`. The pinned handlers require proxy-admin for these changes. [Pinned block routes](https://github.com/BerriAI/litellm/blob/9188ff7f8306f9be0ccf5f70fd6481d4c80c19ac/litellm/proxy/management_endpoints/model_management_endpoints.py#L2154)

With two deployments under the same alias, blocking A left both inventory rows visible and only A reported `model_info.blocked: true`. Calling A by ID returned 503 and by adapter-qualified upstream name returned 429. A chat request to the alias returned HTTP 200 with B's `x-litellm-model-id`. Unblock restored requests directly to A and A was eligible under the alias again. A model-scoped test key denied direct selection even before blocking, so the direct checks used a separate inference key without a model allowlist. The test covered single-proxy chat routing. Other inference routes, replica convergence, production configuration and atomic ownership were outside the experiment. The flag records state, so a later manual decision to keep the row blocked may be indistinguishable from the prior sidecar block. Keep automatic disable/re-enable gated on Phase 4 and require manual confirmation for ambiguous re-enable.

## Token limits, reasoning and prices

- The lab read back `max_input_tokens=1048576`, `max_output_tokens=384000` and legacy `max_tokens=384000`. The pinned router treats `max_input_tokens` as a deployment input limit in its limit logic. The records advertise total context and maximum output, which cannot establish a separate maximum input or justify subtracting max output. Keep total context distinct in normalization and treat any use of it in a discovery field as a compatibility convention. Runtime token-limit enforcement and compaction behavior on the user's installed clients were not verified. The user's prior manual refresh showed selectors and metadata. A publicly documented OpenCode plugin consumes LiteLLM discovery metadata, but the installed plugin and version still need confirmation. [Pinned token limit handling](https://github.com/BerriAI/litellm/blob/9188ff7f8306f9be0ccf5f70fd6481d4c80c19ac/litellm/router_rust/surface/model_info.py#L162) · [OpenCode plugin documentation](https://github.com/yuseferi/opencode-litellm/blob/main/README.md)
- The mock confirmed actual proxy payloads. On `custom_openai` with `["low","high"]`, requesting `high` sent `high`, `max` was normalized to `high`, and `default` omitted effort. For `openrouter` with `["none","low","high","max"]`, the mock received `none`, `low` and `high` as requested, but received `xhigh` for `max`. Do not infer provider acceptance from a metadata round-trip or the appearance of a selector. Real-provider reasoning, tool calls, image handling and client refresh remain untested. [LiteLLM reasoning documentation](https://docs.litellm.ai/docs/reasoning_content)
- **Base prices belong in the allowlisted pricing subset of `litellm_params` on this version.** On create and PATCH, the pinned writer filtered base prices sent only via `model_info`, even with HTTP 200. The four tested input/output/cache read/cache creation rates persisted when sent under `litellm_params`, including explicit numeric zero, and discovery mirrored them into `model_info`. The mutation response could omit that mirror. A subsequent ordinary metadata-only PATCH preserved the rates, and a price-only PATCH preserved other rates. With mock usage of 10 input and 5 output tokens, the gateway response-cost header changed from approximately USD 0.000030 at rates `0.000001` / `0.000004` to USD 0.000020 after writing input price zero. A sampled spend-log entry showed zero, so spend persistence/reconciliation was not established. Cache billing, provider invoices and volume or context-tier interactions were not tested. Distinguish explicit deployment prices from cost-map values surfaced for discovery. [Pinned pricing write filter](https://github.com/BerriAI/litellm/blob/9188ff7f8306f9be0ccf5f70fd6481d4c80c19ac/litellm/types/utils.py#L4492) · [Custom pricing documentation](https://docs.litellm.ai/docs/proxy/custom_pricing)
- Native `model_info.off_peak_pricing` round-tripped and affected the response-cost header. With the lab clock at 19:18 UTC, an inactive `01:00-02:00` window produced approximately USD 0.000020 and each of `00:00-00:00` and `14:00-00:00` produced USD 0.000010 for the same mock usage and a halved output rate. The pinned parser uses `HH:MM-HH:MM`, inclusive start, exclusive end, wrapping at midnight, and equal endpoints for all day. Translate the fixture's end hour 24 to `00:00`, never `24:00`. The source defines optional weekday rules and additional rate fields. The trial covered daily windows and output cost, so preserve unsupported schedules or tiers as diagnostics until their behavior is covered. The provider's quota multiplier and context surcharge are separate from monetary pricing. [Pinned off-peak type](https://github.com/BerriAI/litellm/blob/9188ff7f8306f9be0ccf5f70fd6481d4c80c19ac/litellm/types/utils.py#L290) · [Pinned window parser](https://github.com/BerriAI/litellm/blob/9188ff7f8306f9be0ccf5f70fd6481d4c80c19ac/litellm/litellm_core_utils/llm_cost_calc/utils.py#L465)

## Initial fixture and provider seed review

An offline Python check parsed the three fixture envelopes and both manifest seeds. It checked every seeded metadata path against one OpenRouter and seven Openference rows, unique exact IDs, scalar and array types, and nonnegative decimal prices. It verified three Openference zero-price rows with expiry and three off-peak blocks. This was a source/fixture check, not application normalization or schema validation. The fixture envelopes were reconstructed and contain selected records. Never use these to prove availability or absence. [Fixture provenance](../tests/fixtures/README.md)

| Input | Findings and Phase 1 implications |
| --- | --- |
| [LiteLLM pre-enrichment row](../tests/fixtures/litellm-model-info.json) | DB-backed with a deployment ID, named credential and adapter-qualified upstream model. API base is absent from this row. Use the named credential as sufficient association evidence where unambiguous. Existing null token and effort fields, explicit false fields, and empty arrays are distinct inputs. |
| [OpenRouter fixture](../tests/fixtures/openrouter-models.json) and [seed](../src/LiteLlmModelSync/Providers/Definitions/openrouter.json) | Paths resolve, including separate context and completion limits, capabilities and base/cache-read prices. The fixture explicitly supplies `max/high/low/none`, default `high`, mandatory false and default-enabled true. Keep exact catalog and canonical IDs distinct. Strip configured suffixes for lookup only. This selected record cannot establish that omission in future `supported_parameters` or modality arrays means false. |
| [Openference fixture](../tests/fixtures/openference-models.json) and [seed](../src/LiteLlmModelSync/Providers/Definitions/openference.json) | Preserve exact case and variant suffixes in registration. DeepSeek and Qwen advertise `max/high/low`, and Inkling adds `medium`. Structured data supplies no `none` or default effort. Base and cache-read paths resolve, including string zero. The original seed used named catalog authentication and omitted `pricing.off_peak` and `free_until` diagnostics. The live follow-up updated the seed after verifying the public endpoint and daily schedules. |
| Both seeds | A missing or null cache rate should map to unknown support. A valid zero is still an advertised cache rate. The initial fixtures supplied no cache-write source. The live OpenRouter additions now cover it. Preserve uncaptured capabilities as unknown and keep base rates distinct from discount windows. The seeds will need schema and runtime validation in Phase 1. |

## Phase 0 disposition

The live and isolated results are sufficient to proceed to Phase 1 fixture-driven normalization, configuration and schema work. The agreed refinements are in [SPEC.md](../SPEC.md) and the seeds now cover public catalog access, chat eligibility, announced expiry, cache-write pricing and verified daily off-peak windows. The fixture additions exercise missing output/effort/cache fields and canonical-ID collisions. The existing architecture stays a single utility with declarative providers.

Before deployment of write automation, test newly created deployment grants and preserve the conservative behavior for incomplete, failed or variant-ambiguous catalogs. Keep automatic block and separately enabled re-enable for Phase 4 with persisted ownership and a conservative manual-intent policy. At the end of Phase 0, free Openference inference, provider billing, spend persistence, team and replica behavior, ARM64 and installed-client acceptance remained open. The C# implementation and generated documentation came in later phases.


## Phase 4 implementation checks

Phase 4 uses a top-level `blocked` value on the concrete deployment PATCH route verified in the isolated Phase 0 tests. Fake HTTP tests cover consecutive complete refreshes, cache reuse, invalid and incomplete responses, routing changes by deployment ID, stale audit data, and response loss after a write. Phase 4 did not send routing writes to a live gateway.

OpenRouter documents the full unfiltered listing and its pagination fields. The saved Phase 0 public response had 464 unique records, `total_count: 464` and an explicit null `links.next`. The Openference response did not include equivalent evidence. The policy learns exact eligible membership from a complete response before it can count absences. It rejects a sudden contraction of more than ten percent from its last accepted count, allowing a change of one record in small catalogs. [OpenRouter catalog documentation](https://github.com/OpenRouterTeam/docs/blob/main/guides/overview/models.mdx)

The pinned LiteLLM source stamps a row's updater and update time on PATCH and only exposes those fields in the deployment inventory for Enterprise users. The Phase 0 development gateway lacked those inventory fields. App ownership of an acknowledged, verified block can be persisted on that gateway, but automatic re-enabling requires an unchanged audit version in a new read. Missing evidence requires the operator to re-enable the deployment. Verification still has a race with changes between the read and PATCH. [Pinned inventory source](https://github.com/BerriAI/litellm/blob/9188ff7f8306f9be0ccf5f70fd6481d4c80c19ac/litellm/proxy/proxy_server.py#L7787) · [Pinned PATCH source](https://github.com/BerriAI/litellm/blob/9188ff7f8306f9be0ccf5f70fd6481d4c80c19ac/litellm/proxy/management_endpoints/model_management_endpoints.py#L1953)


## Phase 5 acceptance

The verification used .NET SDK 10.0.404. Release build, 77 offline tests, the native documentation check, and `make docs-check` passed. Two independent documentation generations produced identical files. The check detected a deliberately missing file and left it untouched. The sample Compose configuration validated using a synthetic environment value. The CI workflow runs the same Release build, tests and native documentation check on GitHub.

| Image | Local runtime verification |
| --- | --- |
| Linux AMD64 | Built with Buildx and ran natively on an AMD64 Docker host. |
| Linux ARM64 | Cross-built with Buildx and ran the ARM64 .NET runtime in the image under QEMU user-mode emulation on the AMD64 host. The test invoked the ARM64 runtime directly. Native ARM64 hardware was unavailable. |

Both images ran as container UID 1654 and produced matching help output with networking disabled. The isolated gateway used LiteLLM 1.112.2, disposable PostgreSQL and a mock upstream on an internal network. The development gateway was untouched during Phase 5.

The AMD64 image used a scoped admin-owned virtual key to check reads, look up a named credential and register a synthetic model from an external JSON manifest. The ARM64 image found the same deployment without creating a duplicate. An ARM64 dry run left both the deployment and state unchanged. ARM64 synchronization updated the app-owned context and moved the explicit input rate from zero to the new catalog value. A fresh AMD64 sync reported no further change. The AMD64 worker started normally, accepted the CLI through `docker exec` and exited cleanly on SIGTERM.

A separate inference key saw the refreshed context, output limit, explicit reasoning efforts and tool support through `/v1/model/info`. A mock-backed chat request received the expected named credential and reasoning effort at the upstream and returned the requested tool call through LiteLLM.

With opt-in blocking enabled, the app kept the synthetic deployment enabled after the first complete absence and PATCHed only its deployment ID after the second. When the model returned with the re-enable option enabled, the app recorded that it could not verify the original block audit and left the deployment blocked for manual review.

LiteLLM 1.112.2 populates `model_info.pricing_overrides` with the names of explicitly configured prices, including ordinary base rates in `litellm_params`. The app applies normal per-field ownership rules to the supported base names. It preserves base rates when the stamp contains unsupported price fields, such as a context tier. The pinned read path also uses the list for prices derived from stored metadata. [Pinned price stamps](https://github.com/BerriAI/litellm/blob/9188ff7f8306f9be0ccf5f70fd6481d4c80c19ac/litellm/proxy/proxy_server.py#L11004)

Phase 5 covered gateway discovery. The live gateway and installed-client checks are recorded below. The audit visibility restriction for auto-reenable remains open.

## Development gateway acceptance on December 11, 2026

Before running inference or creating a test key, created and verified the PostgreSQL custom-format backup at `/opt/litellm/backups/model-sync-acceptance-20261211T153400Z.HCd8jm/litellm.pgcustom`. The archive was 394,102 bytes with mode 0600. `pg_restore --list` verified its table of contents. SHA-256 `1eecbbf59fea48d8741a8ca6e1b82fde5886f67e97449119b95cf0c0e492b6f8`.

The Phase 5 ARM64 image ran natively as UID 1654 on the development host. Using the dedicated management key, `doctor` verified inventory access to 19 deployments, a targeted read and both named credential checks. `inspect` matched the exact Openference free DeepSeek deployment. A full dry run evaluated 12 OpenRouter and seven Openference deployments. It proposed four OpenRouter updates and left 15 deployments unchanged. The `amazon/ergo-1.0:floor` proposal contained metadata only because the catalog matched its base ID. No proposals were applied. The temporary containers and imported image were removed.

A temporary key scoped to the existing Openference free DeepSeek alias saw one matching deployment through `/v1/model/info`. Discovery returned 1,048,576 advertised context tokens, 384,000 output tokens, the `low/high/max` effort list, and zero input and output rates. On that same alias, the same small chat request returned HTTP 400 with `streaming_required` when streaming was disabled. With streaming enabled, it returned HTTP 200 and seven server-sent events followed by `[DONE]`. LiteLLM identified the expected deployment, and the stream contained reasoning and response text and finished with `stop`. The test key was revoked and subsequently returned HTTP 401. This confirms Openference's documented streaming requirement through the gateway. [Openference free API](https://openference.com/free-ai-api)

OpenCode and Paseo were outside this gateway run. No deployment, routing configuration or existing credential was changed.

## OpenCode and Paseo Desktop discovery on December 11, 2026

The installed OpenCode 2.5.1 server loaded `opencode-plugin-litellm` 1.12.2. Paseo Desktop used its bundled, desktop-managed daemon 0.21.1 and the installed OpenCode CLI. In the project workspace, the plugin discovered all 19 LiteLLM deployment aliases, 12 OpenRouter and seven Openference, with no per-model client configuration. Paseo's `provider models opencode --thinking --json` returned the same 19 LiteLLM aliases. [OpenCode LiteLLM plugin](https://github.com/yuseferi/opencode-litellm) · [Paseo's OpenCode integration](https://paseo.sh/docs/supported-providers/opencode.md)

OpenCode's resolved `/api/model` response matched LiteLLM's advertised context limit, output limit and explicit reasoning-effort list for all 19 deployments. Paseo reported the same effort IDs and added a Default choice where variants were available. Paseo's inventory response does not expose a separate context field, so limits were verified in its OpenCode backend. Live token-limit enforcement and compaction were outside this check.

| LiteLLM deployment | OpenCode context / output tokens | Explicit reasoning variants |
| --- | --- | --- |
| `openrouter/amazon-ergo-1.0:floor` | 1,048,576 / 131,072 | None |
| `openrouter/deepseek-v4.1-flash-1017` | 1,048,576 / 384,000 | `none`, `low`, `high`, `max` |
| `openference/deepseek-v4.1-flash-1017-free` | 1,048,576 / 384,000 | `low`, `high`, `max` |

**Ergo has no thinking selector because there are no advertised effort levels to select.** LiteLLM reports `supports_reasoning: true` and `thinking_always_on: true` for the configured `:floor` deployment. The OpenRouter catalog supplies this reasoning metadata on the base Ergo entry and marks reasoning mandatory and enabled by default. OpenCode returned an empty variant list and Paseo returned an empty thinking-option ID list. Build and Plan are OpenCode's primary agent modes. [OpenRouter Ergo](https://openrouter.ai/amazon/ergo-1.0) · [OpenCode agents](https://opencode.ai/docs/agents/)

### OpenCode model cache refresh

Creating a new OpenCode session, including one launched from Paseo, triggers a background check of the LiteLLM inventory. The plugin limits checks to one every five minutes and reloads the OpenCode 2 provider registry if the inventory changes. The five-minute window limits how often new sessions can trigger a check. Waiting in an existing session does not trigger a check on its own. The disk cache can be reused at startup for up to seven days. A missing or expired cache causes a fresh discovery request. [Plugin refresh behavior](https://github.com/yuseferi/opencode-litellm#-how-it-works)

To force discovery, wait for active OpenCode runs to finish and run the command on the machine that hosts the OpenCode background service. The plugin uses `XDG_CACHE_HOME` when set and the `.cache` directory under the user's home otherwise. [Plugin cache implementation](https://github.com/yuseferi/opencode-litellm/blob/main/src/utils/model-cache.ts)

Linux or macOS shell

```sh
rm -rf -- "${XDG_CACHE_HOME:-$HOME/.cache}/opencode-litellm" && opencode service restart
```

Windows PowerShell

```powershell
$cacheRoot = if ($env:XDG_CACHE_HOME) { $env:XDG_CACHE_HOME } else { Join-Path $HOME '.cache' }; $cache = Join-Path $cacheRoot 'opencode-litellm'; if (Test-Path -LiteralPath $cache) { Remove-Item -LiteralPath $cache -Recurse -Force -ErrorAction Stop }; opencode service restart
```

After LiteLLM changed the deployment alias from `openrouter/amazon-ergo-1.0:floor` to `openrouter/amazon-ergo-1.0`, the operator confirmed that clearing the cache and restarting OpenCode picked up the base alias. The PowerShell equivalent was reviewed against the plugin's cache path and was not run on Windows.
