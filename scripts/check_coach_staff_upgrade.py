"""Exercise both upgrade orders on two disposable LocalClub installations from an older Release build."""
import argparse
from pathlib import Path
from tempfile import TemporaryDirectory
from uuid import uuid4

import run_local_club as launcher
from check_club_staff import staff_client
from check_club_upgrade import check_repeat_refused, profile, snapshot
from check_coach_upgrade import original, refused_copy, run, verify
from check_local_club import Club, require
from club_state import reopen
from upgrade_local_club import upgrade


def after_restart(folder, clean, expected):
    def confirm(port, key):
        codes = expected["codes"]
        post, login = staff_client(Club(port, key), codes)
        owner = login(0)
        current = post("/staff", dict(action="current"), owner)
        require(current.get("personalDevices") and current.get("staffReissue"), "Missing staff module")
        post("/staff/devices", dict(actor="owner", action="list"), owner)
        coach = profile(post, codes[4])
        staff = post("/staff", dict(action="current"), coach)
        channels = expected["version"] == 5
        require(bool(staff.get("staffRecovery")) == channels, "Unexpected recovery module")
        require(bool(staff.get("simulatedChannels")) == channels, "Unexpected channel support")
        if channels:
            options = post("/staff/channel/settings", dict(action="options"))
            require(options == dict(revision=1, rules=[], temporary=False), "Unexpected login opt-in")
            policy = post("/staff/recovery", dict(action="policy", actor="coach"), coach)
            require(policy == dict(revision=1, allowed=False), "Unexpected recovery opt-in")

        query = dict(actor="owner", action="read", day=expected["day"])
        post("/coach-pay", query, coach, 403)
        data = post("/coach-pay", query, owner)
        require(data["preview"]["recorded"] == 15300 and data["revision"] == 1, "Posting lost after restart")
        journal = dict(actor="owner", action="journal", entry=expected["receipt"]["id"])
        saved, = post("/coach-pay", journal, owner)["journal"]
        require(saved["amount"] == 15300 and saved["fee"] == expected["fee"] and saved["quoteVersion"] == 3,
                "Historical fee lost after restart")

    run(folder, clean, confirm)


def check(old):
    clean = launcher.clean_environment()
    with TemporaryDirectory(prefix="migo-paired-copy-") as temp:
        base = Path(temp).resolve()
        one, two = base / "one", base / "two"
        left = original(old, clean, one, 3)
        right = original(old, clean, two, 5)
        before = [snapshot(one), snapshot(two)]
        for first, second in (("staff_format", "pay_format"), ("pay_format", "staff_format")):
            request_id = str(uuid4())
            for source, own, other in ((one, left, right), (two, right, left)):
                version = own["version"]
                mid = base / (source.name + "-" + first)
                result = base / (mid.name + "-done")
                require(upgrade(source, mid, **{first: version}) == version, "First copy changed format")
                saved = snapshot(mid)
                require(upgrade(mid, result, **{second: version}) == version, "Second copy changed format")
                require(snapshot(mid) == saved, "Intermediate copy changed")
                require(reopen(source) == reopen(mid) == reopen(result), "Installation settings changed")
                verify(result, clean, own, other, ready=True, request_id=request_id)
                after_restart(result, clean, own)
                refused_copy(result, version, "without coach pay")
                check_repeat_refused(result, staff_format=version)
                require([snapshot(one), snapshot(two)] == before, "Original directories changed")
                print(f"Paired copies {version} {first} then {second}: D2, schedules, policy, original fee, "
                      "journal after restart, repeats refused, original and intermediate files unchanged OK.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--old-root", type=Path, required=True)
    check(parser.parse_args().old_root.resolve(strict=True))
