"""Two real browsers, one private client and a disposable recovery installation."""
from copy import copy
import json
import os
import re
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory

from check_channel_client import CLIENT, approval
from check_club_staff import staff_client
from check_local_club import Club, choice, command, find, require
from check_recovery_approvals import TestChannels


def after_signout(api, client, codes_file, root, env):
    """One real browser per channel. No signed-in employee when either request begins."""
    codes = re.findall(r"^[0-9a-f]{24}$", codes_file.read_text(encoding="utf-8"), re.MULTILINE)
    post, login = staff_client(api, codes)
    owner = login(0)
    post("/staff/recovery", dict(action="save", actor="owner", allowed=True, revision=1, code=codes[0]), owner)
    post("/staff", dict(action="logout"), owner)
    cal = api.read("player")
    offer = choice(cal, cal["days"][1], "11:00", 1, True)
    lesson = api.write("player", command("book", coachId=9, **offer))
    paid = api.write("player", command("pay", lesson))
    original = find(api.read("player"), paid)
    require(offer["price"] == lesson["price"] == paid["price"] and paid["payment"] == "paid",
            "Payment does not match the selected tariff")
    print("Selected tariff and paid receipt", paid["price"], "kopecks")
    browser = {k: v for k, v in env.items() if k != "CLUB_TEST_CODES"}
    with subprocess.Popen(["node", "tests/club-web/link-approval.cjs", "--disposable"], cwd=root,
                          env=browser, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          text=True, encoding="utf-8") as child:
        remaining = ["Max", "Telegram"]
        try:
            child.stdin.write(codes[8] + "\n")
            child.stdin.flush()
            for line in child.stdout:
                if not line.startswith("LINK "):
                    print(line, end="")
                    continue
                request = json.loads(line.removeprefix("LINK "))
                require(remaining and set(request) == {"provider", "intent"} and request["provider"] == remaining.pop(0),
                        "Unexpected binding request")
                signed = client.link(request["provider"], request["intent"], 9)
                require(post("/staff/links/approve", signed) == {"accepted": True}, "Missing signed confirmation")
                child.stdin.write("accepted\n")
                child.stdin.flush()
            require(child.wait() == 0 and not remaining, "Incomplete link confirmation")
        finally:
            if child.poll() is None:
                child.terminate()

    route = "/staff/recovery/client"
    previous = codes[8]
    for provider in ("Max", "Telegram"):
        first = post(route, dict(action="start", provider=provider))
        signed = client.launch(provider, first, person=9, purpose="recover_view_")
        review, ticket = post(route, dict(action="review", **signed))
        require(review["members"] == [dict(role="coach", enabled=True), dict(role="finance", enabled=True)],
                "Expected both assignments")
        final = client.launch(provider, review, person=9, purpose="recover_new_")
        issued = post(route, dict(action="replace", confirmed=True, **final), recovery=ticket)
        require(set(issued) == {"code"} and re.fullmatch(r"[a-f0-9]{24}", issued["code"]), "Missing replacement")
        post("/staff", dict(action="login", assignment="coach", code=previous), expected=403)
        previous = issued["code"]
        # The test employee enters the newly issued code in a fresh browser.
        # Neither the code nor the client's private continuation is written to a file.
        subprocess.run(["node", "tests/club-web/client-recovery.cjs"], cwd=root, env=browser,
                       input=json.dumps(dict(provider=provider, code=previous, number=paid["number"], price=paid["price"])),
                       text=True, encoding="utf-8", check=True)
        require(find(api.read("player"), paid) == original, "Paid receipt changed after recovery")

    # Both profiles were confirmed before recovery. No staff session is
    # required for the messenger to approve a new browser after logout.
    owner = login(0)
    post("/staff/channel/settings", dict(action="save", revision=1,
         rules=["Max/coach/linked", "Telegram/coach/code"]), owner)
    post("/staff", dict(action="logout"), owner)
    with subprocess.Popen(["node", "tests/club-web/client-login.cjs", "--disposable"], cwd=root,
                          env=browser, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          text=True, encoding="utf-8") as child:
        remaining = ["Max", "Telegram"]
        try:
            child.stdin.write(json.dumps(dict(code=previous, lesson=paid["number"])) + "\n")
            child.stdin.flush()
            for line in child.stdout:
                if not line.startswith("LOGIN "):
                    print(line, end="")
                    continue
                request = json.loads(line.removeprefix("LOGIN "))
                require(remaining and set(request) == {"provider", "number"} and
                        request["provider"] == remaining.pop(0), "Unexpected login request")
                proof = approval(post, client, request["number"], request["provider"], "coach", 9)
                require(post(CLIENT, proof) == {"accepted": True}, "Expected independent approval")
                child.stdin.write("accepted\n")
                child.stdin.flush()
            require(child.wait() == 0 and not remaining, "Incomplete browser login")
        finally:
            if child.poll() is None:
                child.terminate()
    require(find(api.read("player"), paid) == original, "Paid receipt changed after login")


def check_web(run, options, clean, root, web_server, port):
    args = copy(options)
    args.port = port
    args.channel_links = True
    args.staff_roster = root / "tests/club-web/linked-roster.json"
    client = TestChannels()

    def verify(api_port, key):
        api = Club(api_port, key)
        post, _ = staff_client(api, [])
        url = f"http://127.0.0.1:{port}/club/staff"
        # Only the private controller can submit approvals. Neither the Next
        # server nor the browser test process receives the channel registry.
        env = dict(clean, CLUB_TEST_PORT=str(port), CLUB_TEST_CODES=str(args.staff_codes))
        if os.environ.get("CLUB_SCREENSHOTS"):
            env["CLUB_SCREENSHOTS"] = os.environ["CLUB_SCREENSHOTS"]
        with web_server(clean, "staff", True, key, api_port, port, url):
            if options.recovery_client_web_check:
                return after_signout(api, client, args.staff_codes, root, env)
            post("/staff/links/approve", {}, expected=404)
            post("/staff/recovery/client", {}, expected=404)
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
        # The legacy open-portal exercise simulates linking in the original browser.
        # Only the signed-out client gets a directory of D2 assignments.
        def configure(profiles):
            return client.configure(profiles, clients=options.recovery_client_web_check)

        run(args, clean, directory, recovery_fixture=configure, verify=verify)
