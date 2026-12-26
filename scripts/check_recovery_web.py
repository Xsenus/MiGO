"""Two real browsers, one private client and a disposable recovery installation."""
from copy import copy
import json
import os
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory

from check_club_staff import staff_client
from check_local_club import Club, require
from check_recovery_approvals import TestChannels


def check_web(run, options, clean, root, web_server, port):
    args = copy(options)
    args.port = port
    args.channel_links = True
    args.staff_roster = root / "tests/club-web/linked-roster.json"
    client = TestChannels()

    def verify(api_port, key):
        post, _ = staff_client(Club(api_port, key), [])
        url = f"http://127.0.0.1:{port}/club/staff"
        # Only the private controller can submit approvals. Neither the Next
        # server nor the browser test process receives the channel registry.
        env = dict(clean, CLUB_TEST_PORT=str(port), CLUB_TEST_CODES=str(args.staff_codes))
        if os.environ.get("CLUB_SCREENSHOTS"):
            env["CLUB_SCREENSHOTS"] = os.environ["CLUB_SCREENSHOTS"]
        with web_server(clean, "staff", True, key, api_port, port, url):
            command = ["node", "tests/club-web/staff-recovery.cjs", "--disposable", "--lost", "--independent"]
            with subprocess.Popen(command, cwd=root, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                  text=True, encoding="utf-8") as child:
                remaining = ["Max", "Telegram"]
                try:
                    for line in child.stdout:
                        if not line.startswith("REVIEW "):
                            print(line, end="")
                            continue
                        review = json.loads(line.removeprefix("REVIEW "))
                        require(remaining and set(review) == {"provider", "request", "expires"},
                                "Unexpected independent confirmation")
                        provider = remaining.pop(0)
                        require(review["provider"] == ("MAX" if provider == "Max" else provider),
                                "Unexpected test channel")
                        signed = client.launch(provider, review, person=9)
                        require(post("/staff/recovery/approve", signed) == {"accepted": True},
                                "Expected a separate channel approval")
                        child.stdin.write("accepted\n")
                        child.stdin.flush()
                    require(child.wait() == 0 and not remaining, "Incomplete recovery browser check")
                finally:
                    if child.poll() is None:
                        child.terminate()

    with TemporaryDirectory(prefix="migo-recovery-web-") as directory:
        args.staff_codes = Path(directory) / "staff.txt"
        run(args, clean, directory, recovery_fixture=client.configure, verify=verify)
