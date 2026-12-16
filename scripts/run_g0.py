"""Проверяем ровно один одноразовый PostgreSQL 18.7-bookworm (docs/data/G0_PROBE.md)."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
PLATFORM = "linux/amd64"
INDEX = "sha256:d61945156bb80d74caf2b77220d826eca2c1bc4e28fc8d9a4b3b7addd490ad3d"
MANIFEST = "sha256:9de48fa2ddf18d60a94eca863cd5148ac818b5e896e5ec7801430e2bb9fec06a"
CONFIG = "sha256:c6b75e08e99350dcccd98791a9a9992bb21e6d93bf5f00f2550a93ee71efe503"
HUB = f"postgres:18.7-bookworm@{INDEX}"
ECR = f"public.ecr.aws/docker/library/postgres@{MANIFEST}"


def verified(docker, ref, *, cached=False):
    # В Docker 28.0 inspect ещё не принимает --platform. Проверяем платформу ответа.
    result = docker("image", "inspect", ref, capture_output=True)
    if result.returncode:
        if cached and "No such image:" in result.stderr:
            return False
        sys.exit(f"G0: не удалось проверить {ref}: {result.stderr.strip()}")

    image, = json.loads(result.stdout)
    # Классическое хранилище возвращает ID конфигурации, containerd — digest цели.
    allowed = (CONFIG, MANIFEST, INDEX) if ref == HUB else (CONFIG, MANIFEST)
    platform = f"{image['Os']}/{image['Architecture']}"
    if platform != PLATFORM or image["Id"] not in allowed:
        sys.exit(f"G0: недопустимая платформа или ID для {ref}")
    print(f"G0: {ref} → {platform} {image['Id']}", flush=True)
    return True


def unavailable(error):
    # Разрешаем второй источник только при ошибках доступа или доступности Hub.
    # Незнакомую ошибку, в том числе проверку целостности, не маскируем.
    error = error.lower()
    if any(msg in error for msg in ("verification failed", "mismatch", "checksum", "invalid digest")):
        return False
    return any(msg in error for msg in (
        "unauthorized", "login prior to pull:", "pull access denied", "toomanyrequests",
        "too many requests", "429 ", "502 ", "503 ", "504 ",
        "timeout", "connection refused", "connection reset", "no such host",
        "manifest unknown", "bad gateway", "service unavailable",
    ))


def acquire(docker):
    for ref in (HUB, ECR):
        if verified(docker, ref, cached=True):
            return ref

    for ref in (HUB, ECR):
        print(f"G0: pull {ref}", flush=True)
        try:
            # Оставляем время для резервного источника и проверок в тех же 5 минутах.
            result = docker("pull", f"--platform={PLATFORM}", ref, capture_output=True, timeout=90)
        except subprocess.TimeoutExpired:
            error = "docker pull timeout (90 s)"
        else:
            if not result.returncode:
                verified(docker, ref)
                return ref
            error = result.stderr.strip()
            if "Login prior to pull:" in result.stdout:
                error = "Login prior to pull: " + error

        print(error, file=sys.stderr, flush=True)
        if ref == ECR or not unavailable(error):
            sys.exit(f"G0: не удалось получить {ref}")


def main():
    with tempfile.TemporaryDirectory(prefix="migo-g0-docker-") as config:
        # Непустая карта без учётных данных запрещает CLI выбирать системный
        # credential helper автоматически. Конфиг пользователя не читаем и не меняем.
        Path(config, "config.json").write_text(
            '{"auths":{"https://index.docker.io/v1/":{},"public.ecr.aws":{}}}', encoding="utf-8")

        def docker(*args, **kwargs):
            return subprocess.run(
                ["docker", *args], text=True, stdin=subprocess.DEVNULL,
                env={"PATH": os.environ["PATH"], "HOME": config, "DOCKER_CONFIG": config}, **kwargs)

        ref = acquire(docker)
        # Ошибка запуска, SQL или восстановления окончательна: повторов и смены образа нет.
        return docker(
            "run", "--pull=never", f"--platform={PLATFORM}", "--rm", "--network", "none",
            "--user", "postgres", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
            "--entrypoint", "bash", "-v", f"{ROOT}/scripts:/work/scripts:ro",
            "-v", f"{ROOT}/tests/g0:/work/tests/g0:ro", ref,
            "/work/scripts/probe_organizations.sh").returncode


if __name__ == "__main__":
    sys.exit(main())
