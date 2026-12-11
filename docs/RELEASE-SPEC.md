# Make, release revisions, and GHCR

This specification defines the local, operator-run release workflow for the Docker Compose sidecar. Make provides the release interface and a small script handles build and publishing logic. Native .NET build and test commands remain available without Make. CI checks changes without publishing.

## Make targets

| Command | Behavior |
| --- | --- |
| `make` / `make build` | Build the local release candidates for `linux/amd64` and `linux/arm64` with Docker's build cache disabled. Load them as `$(IMAGE):build-amd64` and `$(IMAGE):build-arm64`. Use `build` as the default and sole build target. |
| `make help` | List all targets, defaults, and overrides. |
| `make test-prepare` | Prepare the local SDK image and NuGet packages. This setup step can use the network. |
| `make test` | Build and run the project's tests in a disposable SDK container using locally prepared dependencies. |
| `make smoke` | Verify both candidate images' container entry points and run offline release-workflow checks. |
| `make publish` | Test both existing candidates, allocate the next official revision, and publish a combined image to GHCR. |
| `make publish-beta` | Test both existing candidates and publish a combined prerelease image to GHCR. |

Declare the targets `.PHONY`. Expose `IMAGE` (default `ghcr.io/bobapplemac/litellm-model-sync`), `SOURCE_URL` (default `https://github.com/bobapplemac/litellm-model-sync`), and `DOCKER` (default `docker`). Publishing uses the two existing runtime candidates and allocates the release tag automatically.

## Build provenance

Build both release candidates from the same `git archive HEAD` in a clean checkout. Stamp the full commit SHA in `org.opencontainers.image.revision` and set `org.opencontainers.image.source` from `SOURCE_URL` on each image. Allow dirty working-tree builds for development and omit the revision label on those builds.

Every official and beta tag resolves to one image index containing both `linux/amd64` and `linux/arm64`. Compose pulls the variant for its host from the same tag. `:latest` points to the verified index for the promoted official release. [Docker multi-platform builds](https://docs.docker.com/build/building/multi-platform/)

## Versioning and publishing

- **Official releases** use `r1`, `r2`, and so on. Allocate the next number as one greater than the highest remote Git tag on `origin` matching `^r[1-9][0-9]*$`, starting at `r1`. The Git and GHCR tags share the same name. No version-file edit or bump commit is required.
- **Betas** use `rN-beta.<sha>`, where `rN` is the next unreserved official revision and `<sha>` is the first 12 hex characters of the source commit SHA. For example, after `r7`, publish `r8-beta.a1b2c3d4e5f6`. Beta tags leave official numbering and `:latest` unchanged. The same pair of local images can later be published as the official release.
- **Preflight and tests.** Require a clean checkout, including non-ignored untracked files, and verify `HEAD` is reachable from a freshly fetched `origin/main`. Resolve both candidate tags to local image IDs and verify the platform, revision and source labels. Run an offline CLI smoke check by image ID on each architecture, using a native runner or emulation. Run xUnit and the generated-docs check in a disposable SDK container from the same archived commit. Prepare the SDK image and NuGet dependencies separately before the offline checks. Run the test and smoke containers with `--network none --pull=never` and give a clear error if prerequisites are missing. Recheck the checkout, commit, and both candidate IDs after testing. A missing, mismatched or untested variant blocks publication. [Docker run options](https://docs.docker.com/reference/cli/docker/container/run/)
- **Reserve before uploading.** Push an annotated Git tag on the source commit without force. Use `Release <tag>` as the subject and record `Image:` (the full GHCR release reference), `Image-ID-linux-amd64:`, and `Image-ID-linux-arm64:` in the body. Upload both tested variants and assemble the release index from their registry manifest digests. Verify the release tag resolves to an index containing the expected digest for each platform. For official releases, point `:latest` to that same index digest only after the numbered release is verified and a fresh remote tag check confirms it is still the highest official revision.
- **Retry safely.** Look for a matching reservation before allocating a new tag. Rerunning publish for the same release kind, commit, image repository, and platform-to-image-ID pair reuses that reservation. A replacement official pair takes the next number. If a beta name is reserved for a different pair, fail with a clear collision message. Never overwrite a conflicting reservation.
- **Serialize publishing.** Run one publisher at a time across machines for this repository and GHCR package. The non-forced Git tag protects the numbered reservation. Another publisher can still promote `:latest` between the remote tag check and the registry push. An older retry may finish its numbered upload but must skip `:latest` if a newer official revision is reserved.

## Operator flow and acceptance

The release targets use Bash, Git, Make, `jq`, and Docker with Buildx and platform-specific image push support. The release-flow tests also use Python 3.

```sh
make build
make test-prepare
make test
make smoke
```

Build clean, pushed source for publication. A dirty checkout can build local candidates for development. To retry after a partial upload, keep the tested local images and rerun the same publish target. The registry also receives content-addressed staging tags for the two platform manifests.

Use native execution or Docker's configured emulation for the smoke checks. An AMD64 host without registered emulation can use `make smoke QEMU_ARM64=/absolute/path/to/qemu-aarch64`. The same override works for the publish targets. `QEMU_AMD64` is the corresponding option on ARM64. The static emulator must be executable on the Docker host. In this mode the check parses the launcher with the target shell and invokes the target .NET runtime directly.

Authenticate Docker to GHCR with package write access, then run `make publish` or `make publish-beta` when ready. A Compose deployment can pin a published revision in `image:`. The existing sample builds from the checkout. [GitHub Container registry](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-container-registry)

Verify the Make interface and use a temporary Git remote plus fake Docker to test sequential releases, beta naming, both platform digests in each release index, unchanged `:latest` after beta, verified numbered index before `:latest`, an older retry after a newer reservation, and retry after one platform upload fails. Check rejection of dirty or unpushed commits, missing or stale builds, failed tests, an incorrect index and image retagging during tests. Also run the offline smoke checks on real candidates for both platforms. These checks should run without GHCR credentials.
