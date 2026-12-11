#!/usr/bin/env python3
"""Exercise Make and the release script with local Git and a fake Docker registry."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
IMAGE = "ghcr.io/example/release-test"
SOURCE = "https://github.com/example/release-test"
AMD64 = "sha256:" + "a" * 64
ARM64 = "sha256:" + "b" * 64
ALTERNATE_ARM64 = "sha256:" + "c" * 64


def digest(value):
    return "sha256:" + hashlib.sha256(value.encode()).hexdigest()


def fake_docker(args):
    path = Path(os.environ["FAKE_DOCKER_STATE"])
    state = json.loads(path.read_text())
    state["calls"].append(args)

    def save():
        path.write_text(json.dumps(state))

    def reject(message):
        save()
        print(message, file=sys.stderr)
        return 1

    def config(arch, identity, revision, source=SOURCE):
        labels = {"org.opencontainers.image.source": source}
        if revision:
            labels["org.opencontainers.image.revision"] = revision
        return {"Id": identity, "Os": "linux", "Architecture": arch,
                "Config": {"Entrypoint": ["litellm-model-sync"], "Labels": labels}}

    if args[0] == "build":
        arch = args[args.index("--platform") + 1].split("/")[1]
        labels = dict(args[i + 1].split("=", 1) for i, value in enumerate(args) if value == "--label")
        state["images"][arch] = config(arch, AMD64 if arch == "amd64" else ARM64,
                                       labels.get("org.opencontainers.image.revision"),
                                       labels["org.opencontainers.image.source"])
        if args[-1] == "-":
            with tarfile.open(fileobj=sys.stdin.buffer, mode="r|*") as archive:
                state["archive"] = [entry.name for entry in archive]
    elif args[:2] == ["image", "inspect"]:
        tag = args[2]
        if tag == f"{IMAGE}:test-sdk":
            print("[]")
        elif (arch := tag.removeprefix(f"{IMAGE}:build-")) in state["images"]:
            print(json.dumps([state["images"][arch]]))
        else:
            return reject("Image missing")
    elif args[0] == "run":
        if not all(flag in args for flag in ("--pull=never", "--rm")) or args[args.index("--network") + 1] != "none":
            return reject("Expected an offline disposable container")
        if f"{IMAGE}:test-sdk" in args:
            with tarfile.open(fileobj=sys.stdin.buffer, mode="r|*") as archive:
                state["test_archive"] = [entry.name for entry in archive]
            if state.get("failure") == "tests":
                return reject("Simulated test failure")
            if state.get("failure") == "retag":
                state["images"]["arm64"]["Id"] = ALTERNATE_ARM64
        else:
            arch = args[args.index("--platform") + 1].split("/")[1]
            if state["images"][arch]["Id"] not in args and state.get("failure") != "retag":
                return reject("Expected smoke check to use the verified image ID")
            if state.get("failure") == arch:
                return reject(f"Simulated smoke failure on {arch}")
            if "help" in args:
                print("litellm-model-sync --help")
    elif args[:2] == ["image", "tag"]:
        state["local_tags"][args[3]] = args[2]
    elif args[:2] == ["image", "push"]:
        platform, ref = args[-2:]
        arch = platform.split("/")[1]
        if state.get("failure") == "upload" and arch == "arm64":
            return reject("Simulated failed ARM64 upload")
        reserved = subprocess.check_output(["git", "ls-remote", "--tags", "origin"], text=True)
        if not reserved:
            return reject("No Git reservation before upload")
        identity = state["local_tags"][ref]
        manifest_digest = digest(identity + arch)
        state["registry"][manifest_digest] = {"digest": manifest_digest, "platform": {
            "os": "linux", "architecture": arch}}
        print(f"{ref}: digest: {manifest_digest} size: 512")
    elif args[:3] == ["buildx", "imagetools", "inspect"]:
        ref = args[-1]
        index = state["registry"].get(ref)
        if index is None:
            return reject(f"ERROR: {ref}: not found")
        print(json.dumps(index))
    elif args[:3] == ["buildx", "imagetools", "create"]:
        ref = args[4]
        sources = args[5:]
        if len(sources) == 1:
            index = state["registry"][sources[0].split("@")[1]]
        else:
            entries = [state["registry"][source.split("@")[1]] for source in sources]
            if state.get("failure") == "index":
                entries.pop()
            index = {"digest": digest(json.dumps(entries)), "manifests": entries}
        state["registry"][ref] = index
        state["registry"][index["digest"]] = index
    else:
        return reject(f"Unexpected fake Docker command: {args}")
    save()
    return 0


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="lms-release-test-")
        self.addCleanup(self.temp.cleanup)
        base = Path(self.temp.name)
        self.repo = base / "repo"
        self.repo.mkdir()
        self.state_path = base / "docker-state.json"
        fake = base / "docker"
        fake.symlink_to(Path(__file__).resolve())
        self.env = dict(os.environ, DOCKER=str(fake), IMAGE=IMAGE, SOURCE_URL=SOURCE,
                        FAKE_DOCKER_STATE=str(self.state_path), QEMU_AMD64="", QEMU_ARM64="")
        for key in ("MAKEFLAGS", "MFLAGS", "MAKEOVERRIDES", "GIT_DIR", "GIT_WORK_TREE",
                    "GIT_AUTHOR_NAME", "GIT_AUTHOR_EMAIL", "GIT_COMMITTER_NAME", "GIT_COMMITTER_EMAIL"):
            self.env.pop(key, None)
        self.git("init", "-q", "--bare", str(base / "origin"))
        self.git("init", "-q", "-b", "main")
        self.git("config", "user.name", "Release Test")
        self.git("config", "user.email", "test@example.invalid")
        self.git("config", "commit.gpgsign", "false")
        self.git("remote", "add", "origin", str(base / "origin"))
        (self.repo / "scripts").mkdir()
        shutil.copy(ROOT / "scripts/release.sh", self.repo / "scripts/release.sh")
        shutil.copy(ROOT / "Makefile", self.repo)
        (self.repo / "global.json").write_text("{}\n")
        self.git("add", ".")
        self.git("commit", "-qm", "Release source")
        self.git("push", "-q", "origin", "main")
        self.commit = self.git("rev-parse", "HEAD").strip()
        self.set_state({"images": {}, "calls": [], "local_tags": {}, "registry": {}})
        self.make("build")

    def git(self, *args):
        return subprocess.run(["git", *args], cwd=self.repo, env=self.env, check=True,
                              capture_output=True, text=True).stdout

    def state(self):
        return json.loads(self.state_path.read_text())

    def set_state(self, state):
        self.state_path.write_text(json.dumps(state))

    def failure(self, name):
        state = self.state()
        state["failure"] = name
        self.set_state(state)

    def make(self, *targets, error=None):
        result = subprocess.run(["make", *targets], cwd=self.repo, env=self.env,
                                capture_output=True, text=True)
        output = result.stdout + result.stderr
        if error:
            self.assertNotEqual(result.returncode, 0, output)
            self.assertIn(error, output)
        else:
            self.assertEqual(result.returncode, 0, output)
        return output

    def remote_tags(self):
        return {line.split("\t")[1].removeprefix("refs/tags/")
                for line in self.git("ls-remote", "--tags", "--refs", "origin").splitlines()}

    def assert_index(self, tag, arm64=ARM64):
        index = self.state()["registry"][f"{IMAGE}:{tag}"]
        self.assertEqual({item["platform"]["architecture"]: item["digest"]
                          for item in index["manifests"]},
                         {"amd64": digest(AMD64 + "amd64"), "arm64": digest(arm64 + "arm64")})
        return index["digest"]

    def test_make_and_provenance(self):
        for target in ("build", "test-prepare", "test", "smoke", "publish", "publish-beta"):
            self.assertIn(target, self.make("help"))
        self.assertIn("release.sh build", self.make("-n"))
        state = self.state()
        self.assertIn("global.json", state["archive"])
        for arch, config in state["images"].items():
            self.assertEqual(arch, config["Architecture"])
            self.assertEqual(self.commit, config["Config"]["Labels"]["org.opencontainers.image.revision"])
        (self.repo / "untracked").touch()
        self.make("build")
        for config in self.state()["images"].values():
            self.assertNotIn("org.opencontainers.image.revision", config["Config"]["Labels"])

    def test_official_beta_and_older_retry(self):
        self.make("publish")
        first = self.assert_index("r1")
        self.assertEqual(first, self.assert_index("latest"))
        beta = "r2-beta." + self.commit[:12]
        self.make("publish-beta")
        self.assert_index(beta)
        self.assertEqual(first, self.assert_index("latest"))
        state = self.state()
        state["images"]["arm64"]["Id"] = ALTERNATE_ARM64
        self.set_state(state)
        self.make("publish-beta", error="already reserved")
        self.make("publish")
        second = self.assert_index("r2", ALTERNATE_ARM64)
        state = self.state()
        state["images"]["arm64"]["Id"] = ARM64
        self.set_state(state)
        self.assertIn("Reusing Git reservation r1", self.make("publish"))
        self.assertEqual(second, self.assert_index("latest", ALTERNATE_ARM64))
        self.assertEqual({"r1", "r2", beta}, self.remote_tags())
        calls = self.state()["calls"]
        for n, cmd in enumerate(calls):
            if cmd[:5] == ["buildx", "imagetools", "create", "--tag", f"{IMAGE}:latest"]:
                previous = calls[:n]
                self.assertTrue(any(c[:3] == ["buildx", "imagetools", "inspect"]
                                    and c[-1] in (f"{IMAGE}:r1", f"{IMAGE}:r2") for c in previous))
        tag = self.git("ls-remote", "--tags", "--refs", "origin", "refs/tags/r1").split()[0]
        body = self.git("cat-file", "-p", tag)
        self.assertIn(f"Image-ID-linux-amd64: {AMD64}", body)
        self.assertIn(f"Image-ID-linux-arm64: {ARM64}", body)
        self.assertIn("global.json", self.state()["test_archive"])

    def test_retry_after_partial_upload(self):
        self.failure("upload")
        self.make("publish", error="Simulated failed ARM64 upload")
        self.assertEqual({"r1"}, self.remote_tags())
        self.assertNotIn(f"{IMAGE}:r1", self.state()["registry"])
        self.assertNotIn(f"{IMAGE}:latest", self.state()["registry"])
        self.failure("")
        self.assertIn("Reusing Git reservation r1", self.make("publish"))
        self.assertEqual({"r1"}, self.remote_tags())
        self.assertEqual(self.assert_index("r1"), self.assert_index("latest"))

    def test_wrong_index_cannot_be_promoted_or_overwritten(self):
        self.failure("index")
        self.make("publish", error="does not contain both tested variants")
        self.assertNotIn(f"{IMAGE}:latest", self.state()["registry"])
        self.failure("")
        self.make("publish", error="conflicts with this reservation")

    def test_reject_dirty_unpushed_missing_and_stale(self):
        untracked = self.repo / "untracked"
        untracked.touch()
        self.make("publish", error="requires a clean checkout")
        untracked.unlink()
        state = self.state()
        arm = state["images"].pop("arm64")
        self.set_state(state)
        self.make("publish", error="Missing candidate")
        state["images"]["arm64"] = arm
        state["images"]["arm64"]["Config"]["Labels"].pop("org.opencontainers.image.revision")
        self.set_state(state)
        self.make("publish", error="stale provenance")
        self.git("commit", "--allow-empty", "-qm", "Unpushed source")
        self.make("publish", error="HEAD is not reachable")
        self.assertFalse(self.remote_tags())

    def test_reject_failed_checks_and_retag(self):
        for failure, message in (("tests", "Offline tests failed"), ("arm64", "Smoke check failed"),
                                 ("retag", "image IDs changed during testing")):
            with self.subTest(failure=failure):
                self.failure(failure)
                self.make("publish", error=message)
                self.assertFalse(self.remote_tags())


if __name__ == "__main__":
    if Path(sys.argv[0]).name == "docker":
        sys.exit(fake_docker(sys.argv[1:]))
    unittest.main(verbosity=2)
