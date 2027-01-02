"""Two-phase D5 read on a disposable stand. Never log child output or the reference."""
import asyncio
from dataclasses import dataclass
from hashlib import sha256
from pathlib import Path
import re
import subprocess
import tempfile

from probe_resolver_acl import require


@dataclass(frozen=True)
class LessonBackup:
    folder: Path
    marker: str
    keys: bytes

    @staticmethod
    def capture(folder, lines):
        records = [line for line in lines if line.startswith("D5 lesson backup")]
        match = re.fullmatch(r"D5 lesson backup: (01[0-9A-F]{64})", records[0]) if len(records) == 1 else None
        require(match, "D5: missing, duplicate or invalid sealed lesson reference.")
        return LessonBackup(folder, match[1], LessonBackup.inspect(folder, match[1]))

    @staticmethod
    def inspect(folder, marker):
        try:
            return LessonBackup._inspect(folder, marker)
        except OSError:
            raise RuntimeError("D5: inaccessible lesson backup.") from None

    @staticmethod
    def _inspect(folder, marker):
        require(isinstance(folder, Path) and folder.parent == Path(tempfile.gettempdir())
                and re.fullmatch(r"migo-d5-lessons-[a-zA-Z0-9_]{8}", folder.name)
                and not folder.is_symlink() and folder.is_dir(), "D5: invalid lesson storage.")
        keys, vault = folder / "keys", folder / "vault"
        require(set(folder.iterdir()) == {keys, vault} and
                all(not item.is_symlink() and item.is_dir() for item in (keys, vault)),
                "D5: unexpected lesson storage layout.")
        files = list(keys.iterdir())
        require(len(files) == 1 and re.fullmatch(r"key-[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\.xml",
                                                files[0].name, re.IGNORECASE)
                and not files[0].is_symlink() and files[0].is_file() and 0 < files[0].stat().st_size <= 65536,
                "D5: unexpected temporary key ring.")
        copy = vault / "latest.bin"
        lease = vault / "latest.bin.lock"
        require(set(vault.iterdir()) == {copy, lease}
                and all(not item.is_symlink() and item.is_file() for item in (copy, lease))
                and lease.stat().st_size == 0 and 0 < copy.stat().st_size <= 512 * 1024
                and marker == "01" + sha256(copy.read_bytes()).hexdigest().upper(),
                "D5: missing or changed sealed lesson backup.")
        return sha256(files[0].read_bytes()).digest()

    def verify(self):
        require(self.inspect(self.folder, self.marker) == self.keys, "D5: temporary key ring changed.")


async def exchange(process, credentials, release):
    # The first nine lines are produced by independent reads. Do not send the
    # journal path, marker, tab or even the expected results before comparison.
    process.stdin.write(credentials.encode("ascii"))
    await process.stdin.drain()
    first = []
    for _ in range(9):
        line = await process.stdout.readline()
        require(line.endswith(b"\n") and len(line) <= 8192, "D5: incomplete independent read.")
        first.append(line[:-1].removesuffix(b"\r").decode("utf-8"))
    reference = release(first)
    process.stdin.write((reference + "\n").encode("ascii"))
    await process.stdin.drain()
    process.stdin.close()
    await process.stdin.wait_closed()
    last = await process.stdout.readline()
    require(len(last) < 1024 and last.endswith(b"\n") and await process.stdout.read(1) == b"",
            "D5: unexpected lesson output.")
    return "\n".join(first) + "\n" + last.decode("utf-8")


async def _run(args, cwd, env, credentials, release):
    process = await asyncio.create_subprocess_exec(*args, cwd=cwd, env=env, stdin=asyncio.subprocess.PIPE,
                                                  stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.PIPE)
    try:
        # Reject diagnostics without buffering or forwarding child data.
        async def quiet():
            require(not await process.stderr.read(1), "D5: unexpected lesson diagnostics.")

        async def collect():
            stdout = await exchange(process, credentials, release)
            code = await process.wait()
            return subprocess.CompletedProcess(args, code, stdout, "")

        tasks = [asyncio.create_task(collect()), asyncio.create_task(quiet())]
        try:
            result, _ = await asyncio.wait_for(asyncio.gather(*tasks), timeout=20)
            return result
        finally:
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)
    finally:
        if process.returncode is None:
            try:
                process.kill()
            except ProcessLookupError:
                pass
        if not process.stdin.is_closing():
            process.stdin.close()
        # Drain pending pipe buffers even when rejecting a noisy child.
        async def drain(stream):
            while await stream.read(8192):
                pass
        await asyncio.gather(drain(process.stdout), drain(process.stderr), process.wait())


def run_joint(args, *, cwd, env, credentials, release):
    try:
        return asyncio.run(_run(args, cwd, env, credentials, release))
    except (OSError, EOFError, ValueError, TimeoutError, RuntimeError) as error:
        raise RuntimeError(f"D5: joint restore failed ({type(error).__name__}).") from None
