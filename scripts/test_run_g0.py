"""Проверяем весь вызов docker без реестров, демона и учётных данных пользователя."""
from contextlib import redirect_stderr, redirect_stdout
from io import StringIO
import json
from pathlib import Path
from subprocess import CompletedProcess, DEVNULL, TimeoutExpired
import unittest
from unittest.mock import patch

import run_g0 as g0


def failure(message):
    return CompletedProcess([], 1, "", message)


def inspected(identity=g0.CONFIG, arch="amd64", os="linux"):
    return CompletedProcess([], 0, json.dumps([{"Os": os, "Architecture": arch, "Id": identity}]), "")


OK = CompletedProcess([], 0, "", "")
MISS = failure("Error response from daemon: No such image: postgres")
DENIED = failure("unauthorized: incorrect username or password")
HUB = "postgres:18.7-bookworm@sha256:d61945156bb80d74caf2b77220d826eca2c1bc4e28fc8d9a4b3b7addd490ad3d"
ECR = "public.ecr.aws/docker/library/postgres@sha256:9de48fa2ddf18d60a94eca863cd5148ac818b5e896e5ec7801430e2bb9fec06a"


class G0Test(unittest.TestCase):
    def execute(self, *responses, expected=0):
        calls = []
        replies = iter(responses)

        def fake(command, *, env, stdin, **options):
            self.assertEqual("docker", command[0])
            self.assertEqual(DEVNULL, stdin)
            self.assertEqual({"PATH", "HOME", "DOCKER_CONFIG"}, set(env))
            self.assertEqual(env["HOME"], env["DOCKER_CONFIG"])
            auth = json.loads(Path(env["DOCKER_CONFIG"], "config.json").read_text())
            self.assertEqual({"auths": {"https://index.docker.io/v1/": {}, "public.ecr.aws": {}}}, auth)
            if command[1] == "pull":
                self.assertEqual(["--platform=linux/amd64"], command[2:-1])
                self.assertEqual(90, options["timeout"])
            if command[1] == "run":
                self.assertEqual([
                    "--pull=never", "--platform=linux/amd64", "--rm", "--network", "none",
                    "--user", "postgres", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
                    "--entrypoint", "bash", "-v", f"{g0.ROOT}/scripts:/work/scripts:ro",
                    "-v", f"{g0.ROOT}/tests/g0:/work/tests/g0:ro",
                ], command[2:-2])
                self.assertEqual("/work/scripts/probe_organizations.sh", command[-1])
                calls.append(("run", command[-2]))
            else:
                if command[1] != "pull":
                    self.assertEqual(["image", "inspect"], command[1:-1])
                calls.append((command[1], command[-1]))
            reply = next(replies)
            if isinstance(reply, Exception):
                raise reply
            return reply

        with patch("run_g0.subprocess.run", fake), redirect_stdout(StringIO()), redirect_stderr(StringIO()):
            if expected is None:
                with self.assertRaises(SystemExit) as error:
                    g0.main()
                self.assertTrue(error.exception.code)
            else:
                self.assertEqual(expected, g0.main())
        return calls

    def test_exact_local_images_do_not_pull(self):
        self.assertEqual([("image", HUB), ("run", HUB)], self.execute(inspected(), OK))
        self.assertEqual([("image", HUB), ("image", ECR), ("run", ECR)],
                         self.execute(MISS, inspected(g0.MANIFEST), OK))

    def test_primary_then_inspect_then_run(self):
        for identity in (g0.CONFIG, g0.INDEX, g0.MANIFEST):
            self.assertEqual([("image", HUB), ("image", ECR), ("pull", HUB), ("image", HUB), ("run", HUB)],
                             self.execute(MISS, MISS, OK, inspected(identity), OK))

    def test_hub_unavailable_falls_back_to_same_amd64_manifest(self):
        for reason in (DENIED, failure("429 Too Many Requests"), TimeoutExpired("docker", 90),
                       CompletedProcess([], 1, "Login prior to pull:", "EOF")):
            self.assertEqual([("image", HUB), ("image", ECR), ("pull", HUB), ("pull", ECR),
                              ("image", ECR), ("run", ECR)],
                             self.execute(MISS, MISS, reason, OK, inspected(), OK))

    def test_both_unavailable(self):
        self.assertEqual([("image", HUB), ("image", ECR), ("pull", HUB), ("pull", ECR)],
                         self.execute(MISS, MISS, DENIED, DENIED, expected=None))

    def test_integrity_or_unknown_failure_is_final(self):
        for reason in ("filesystem layer verification failed", "digest mismatch", "unknown error"):
            self.assertEqual([("image", HUB), ("image", ECR), ("pull", HUB)],
                             self.execute(MISS, MISS, failure(reason), expected=None))

    def test_bad_cache_or_failed_verification_never_retries(self):
        for bad in (inspected(arch="arm64"), inspected(os="windows"), inspected("sha256:" + "0" * 64),
                    failure("Cannot connect to the Docker daemon")):
            self.assertEqual([("image", HUB)], self.execute(bad, expected=None))
            self.assertEqual([("image", HUB), ("image", ECR), ("pull", HUB), ("image", HUB)],
                             self.execute(MISS, MISS, OK, bad, expected=None))
        for bad in (inspected(g0.INDEX), inspected(arch="arm64"), MISS):
            self.assertEqual([("image", HUB), ("image", ECR), ("pull", HUB), ("pull", ECR), ("image", ECR)],
                             self.execute(MISS, MISS, DENIED, OK, bad, expected=None))

    def test_probe_or_docker_run_failure_propagates_without_retries(self):
        for status in (3, 125):
            self.assertEqual([("image", HUB), ("image", ECR), ("pull", HUB), ("image", HUB), ("run", HUB)],
                             self.execute(MISS, MISS, OK, inspected(), CompletedProcess([], status),
                                          expected=status))
