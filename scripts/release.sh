#!/usr/bin/env bash
set -euo pipefail

cd "$(git rev-parse --show-toplevel)"
image=${IMAGE:-ghcr.io/bobapplemac/litellm-model-sync}
source_url=${SOURCE_URL:-https://github.com/bobapplemac/litellm-model-sync}
docker=${DOCKER:-docker}
sdk="$image:test-sdk"
architectures=(amd64 arm64)
offline=(--rm --network none --pull=never)

fail() { printf '%s\n' "$*" >&2; exit 1; }
clean() {
    local status
    status=$(git status --porcelain --untracked-files=all) && [[ -z $status ]]
}
valid_digest() { [[ $1 =~ ^sha256:[0-9a-f]{64}$ ]]; }

build() {
    local revision= arch
    local context=. input=/dev/null
    if clean; then
        revision=$(git rev-parse HEAD)
        git archive -o "$work/source.tar" "$revision"
        context=-
        input="$work/source.tar"
    else
        printf 'Building development candidates without a revision label.\n' >&2
    fi
    local labels=(--label "org.opencontainers.image.source=$source_url")
    if [[ -n $revision ]]; then
        labels+=(--label "org.opencontainers.image.revision=$revision")
    fi
    for arch in "${architectures[@]}"; do
        "$docker" build --no-cache --provenance=false --sbom=false --platform "linux/$arch" \
            "${labels[@]}" --tag "$image:build-$arch" "$context" < "$input"
    done
}

prepare_tests() {
    "$docker" build --tag "$sdk" --file docker/release-tests.Dockerfile .
}

test_source() {
    if [[ $# -gt 0 ]]; then
        git archive "$1"
    else
        # Include current source and docs, while omitting ignored outputs and deleted files.
        git ls-files -z --cached --others --exclude-standard -- \
            global.json LiteLlmModelSync.slnx src tests docs examples schemas |
            while IFS= read -r -d '' file; do
                if [[ -f $file ]]; then printf '%s\0' "$file"; fi
            done | tar --null -T - -cf -
    fi
}

test_suite() {
    "$docker" image inspect "$sdk" >/dev/null 2>&1 ||
        fail "Offline SDK image is missing. Run make test-prepare first."
    test_source "$@" | "$docker" run "${offline[@]}" -i "$sdk" sh -ec '
        tar -xf -
        dotnet restore LiteLlmModelSync.slnx --source /nuget -p:NuGetAudit=false
        dotnet build LiteLlmModelSync.slnx -c Release --no-restore
        dotnet test LiteLlmModelSync.slnx -c Release --no-build
        dotnet run --project src/LiteLlmModelSync -c Release --no-build -- docs check --output .
    ' || fail "Offline tests failed. Refresh dependencies with make test-prepare if packages are missing."
}

# Store IDs in architecture order so each test and publisher uses the verified image.
read_candidates() {
    local arch info id
    ids=()
    for arch in "${architectures[@]}"; do
        info=$("$docker" image inspect "$image:build-$arch") ||
            fail "Missing candidate $image:build-$arch. Run make build."
        jq -e --arg arch "$arch" --arg revision "${1:-}" --arg source "$source_url" '
            length == 1 and (.[0] | .Os == "linux" and .Architecture == $arch
            and (.Config.Entrypoint == ["litellm-model-sync"])
            and (.Config.Labels["org.opencontainers.image.source"] == $source)
            and ($revision == "" or .Config.Labels["org.opencontainers.image.revision"] == $revision))
        ' >/dev/null <<< "$info" || fail "Candidate $image:build-$arch has stale provenance, a wrong platform or an unexpected entry point."
        id=$(jq -er '.[0].Id' <<< "$info")
        valid_digest "$id" || fail "Invalid image ID for linux/$arch."
        ids+=("$id")
    done
}

smoke_images() {
    local i arch emulator_var emulator id
    local -a options command
    for i in "${!architectures[@]}"; do
        arch=${architectures[i]}
        id=${ids[i]}
        options=("${offline[@]}" --platform "linux/$arch")
        command=()
        emulator_var=QEMU_${arch^^}
        emulator=${!emulator_var:-}
        if [[ -n $emulator ]]; then
            [[ $emulator == /* && -x $emulator ]] || fail "$emulator_var must point to an executable static emulator."
            options+=(--mount "type=bind,src=$emulator,dst=/qemu,readonly" --entrypoint /qemu)
            "$docker" run "${options[@]}" "$id" /bin/sh -n /usr/local/bin/litellm-model-sync ||
                fail "Entry point check failed for linux/$arch."
            command=(/usr/share/dotnet/dotnet /app/LiteLlmModelSync.dll)
        fi
        printf 'Offline smoke check for linux/%s (%s)\n' "$arch" "$id"
        "$docker" run "${options[@]}" "$id" "${command[@]}" validate &&
            "$docker" run "${options[@]}" "$id" "${command[@]}" help --all > "$work/help-$arch" ||
            fail "Smoke check failed for linux/$arch. Use a native Docker host or configure emulation."
        grep -q 'litellm-model-sync' "$work/help-$arch" || fail "Missing CLI help for linux/$arch."
    done
    cmp "$work/help-amd64" "$work/help-arm64" || fail "CLI help differs between candidate platforms."
}

read_tags() {
    remote_tags=$(git ls-remote --tags origin 'refs/tags/r*')
    highest=$(awk '$2 ~ /^refs\/tags\/r[1-9][0-9]*$/ { sub(/^refs\/tags\/r/, "", $2); print $2 }' \
        <<< "$remote_tags" | sort -V | tail -n 1)
    highest=${highest:-0}
}

release_note() {
    printf 'Release %s\n\nImage: %s:%s\nImage-ID-linux-amd64: %s\nImage-ID-linux-arm64: %s\n' \
        "$1" "$image" "$1" "${ids[0]}" "${ids[1]}"
}

reserve() {
    local kind=$1 revision=$2 object ref existing content next
    read_tags
    while read -r object ref; do
        [[ $ref == *'^{}' && $object == "$revision" ]] || continue
        existing=${ref#refs/tags/}
        existing=${existing%'^{}'}
        if [[ $kind == official ]]; then
            [[ $existing =~ ^r[1-9][0-9]*$ ]] || continue
        else
            [[ $existing =~ ^r[1-9][0-9]*-beta\.${revision:0:12}$ ]] || continue
        fi
        object=$(awk -v tag="refs/tags/$existing" '$2 == tag {print $1}' <<< "$remote_tags")
        [[ -n $object ]] || fail "Missing reservation object for $existing."
        git fetch --no-tags origin "refs/tags/$existing"
        content=$(git cat-file tag "$object")
        if [[ ${content#*$'\n\n'} == "$(release_note "$existing")" ]]; then
            tag=$existing
            printf 'Reusing Git reservation %s\n' "$tag"
            return
        fi
    done <<< "$remote_tags"

    [[ ${#highest} -lt 19 ]] || fail "Official revision counter exceeds the supported range."
    next=$((highest + 1))
    tag=r$next
    if [[ $kind == beta ]]; then tag+="-beta.${revision:0:12}"; fi
    if awk -v ref="refs/tags/$tag" '$2 == ref {found=1} END {exit !found}' <<< "$remote_tags"; then
        fail "Release tag $tag is already reserved for a different candidate."
    fi
    # Push the annotated object directly. Failed pushes leave no local tag to clean up.
    object=$(
        {
            printf 'object %s\ntype commit\ntag %s\ntagger %s\n\n' "$revision" "$tag" "$(git var GIT_COMMITTER_IDENT)"
            release_note "$tag"
        } | git mktag
    )
    git push origin "$object:refs/tags/$tag"
}

inspect_registry() {
    "$docker" buildx imagetools inspect --format '{{json .Manifest}}' "$1"
}

verify_index() {
    jq -er --arg amd "$1" --arg arm "$2" '
        select(.manifests | length == 2)
        | select(([.manifests[] | {os: .platform.os, arch: .platform.architecture, digest}] | sort_by(.arch))
            == [{os:"linux", arch:"amd64", digest:$amd}, {os:"linux", arch:"arm64", digest:$arm}])
        | .digest | select(test("^sha256:[a-f0-9]{64}$"))
    '
}

publish() {
    local kind=$1 revision i arch ref uploaded digest index manifest
    local -a tested digests
    [[ $image =~ ^ghcr\.io/[a-z0-9][a-z0-9._-]*/[a-z0-9][a-z0-9._/-]*$ ]] ||
        fail "IMAGE must be an untagged GHCR repository."
    clean || fail "Publish requires a clean checkout, including untracked files."
    revision=$(git rev-parse HEAD)
    git fetch --no-tags origin +refs/heads/main:refs/remotes/origin/main
    git merge-base --is-ancestor "$revision" refs/remotes/origin/main ||
        fail "HEAD is not reachable from origin/main. Push the source commit first."
    read_candidates "$revision"
    tested=("${ids[@]}")
    test_suite "$revision"
    smoke_images
    clean && [[ $(git rev-parse HEAD) == "$revision" ]] || fail "The checkout changed during testing."
    read_candidates "$revision"
    [[ ${ids[0]} == "${tested[0]}" && ${ids[1]} == "${tested[1]}" ]] ||
        fail "The candidate image IDs changed during testing. Re-run the checks."

    reserve "$kind" "$revision"
    for i in "${!architectures[@]}"; do
        arch=${architectures[i]}
        ref="$image:sha256-${ids[i]#sha256:}-$arch"
        "$docker" image tag "${ids[i]}" "$ref"
        uploaded=$("$docker" image push --platform "linux/$arch" "$ref")
        printf '%s\n' "$uploaded"
        digest=$(awk '/digest: sha256:/ {for(i=1;i<NF;i++) if ($i=="digest:") print $(i+1)}' <<< "$uploaded")
        valid_digest "$digest" || fail "Could not identify the uploaded linux/$arch manifest digest."
        digests+=("$digest")
    done

    # An existing release must resolve to this same pair before a retry can promote it.
    if manifest=$(inspect_registry "$image:$tag" 2>"$work/inspect-error"); then
        index=$(verify_index "${digests[@]}" <<< "$manifest") ||
            fail "Registry tag $image:$tag conflicts with this reservation."
    else
        if ! grep -Eqi 'manifest unknown|manifest_unknown|: not found[[:space:]]*$' "$work/inspect-error"; then
            cat "$work/inspect-error" >&2
            fail "Could not verify whether $image:$tag exists."
        fi
        "$docker" buildx imagetools create --tag "$image:$tag" "$image@${digests[0]}" "$image@${digests[1]}"
        manifest=$(inspect_registry "$image:$tag")
        index=$(verify_index "${digests[@]}" <<< "$manifest") ||
            fail "Published release index does not contain both tested variants."
    fi
    printf 'Verified %s:%s at %s\n' "$image" "$tag" "$index"
    if [[ $kind == official ]]; then
        read_tags
        if [[ $tag == "r$highest" ]]; then
            "$docker" buildx imagetools create --tag "$image:latest" "$image@$index"
            digest=$(inspect_registry "$image:latest" | jq -er '.digest')
            [[ $digest == "$index" ]] || fail "The latest index digest differs from $tag."
            printf 'Promoted %s:latest to %s\n' "$image" "$index"
        else
            printf 'A newer official reservation exists. Left latest unchanged.\n'
        fi
    fi
}

work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
case ${1:-} in
    build) build ;;
    test-prepare) prepare_tests ;;
    test) test_suite ;;
    smoke) read_candidates; smoke_images; python3 tests/release/test_release.py ;;
    publish) publish official ;;
    publish-beta) publish beta ;;
    *) fail "Use make help to list release targets." ;;
esac
