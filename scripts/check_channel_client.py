"""Private messenger client and an ordinary browser, with all prior staff devices closed."""
from copy import copy
from pathlib import Path
from tempfile import TemporaryDirectory
from uuid import uuid4

from check_channel_client_coaches import check_coaches
from check_club_staff import staff_client
from check_club_upgrade import credentials
from check_local_club import Club, choice, command, find, require
from check_recovery_approvals import TestChannels, compete

CHANNEL = "/staff/channel"
CLIENT = CHANNEL + "/client"


def approval(post, client, number, provider, actor, person):
    request = dict(number=number, provider=provider, actor=actor)
    preview = post(CLIENT, dict(request, action="start"))
    require(set(preview) == {"request", "notBefore", "expires"}, "Unexpected sign-in preview")
    launch = client.launch(provider, preview, person, "signin_")
    return dict(request, action="approve", confirmed=True, **launch)


def check_client_login(run, options, clean, root):
    clients = [TestChannels(), TestChannels()]

    def exercise(port, key, index, file):
        codes = credentials(file)
        api = Club(port, key)
        post, login = staff_client(api, codes)
        owner = login(0)
        client = clients[index]
        provider = ("Max", "Telegram")[index]
        request = dict(actor="coach", provider=provider)
        channel = CHANNEL + "/request"
        settings = CHANNEL + "/settings"
        entry = dict(action="login", assignment="coach")
        direct = dict(entry, code=codes[8])
        coach = post("/staff", direct)
        offer = api.read("player")
        slot = choice(offer, offer["days"][1], "13:00", 1, True)
        lesson = api.write("player", command("book", coachId=9, **slot))
        payment = command("pay", lesson)
        paid = api.post("player", payment)["result"]
        original = post("", dict(actor="coach"), coach)["calendar"]["bookings"]
        receipt = find(api.read("player"), paid)
        require(receipt["price"] == lesson["price"] == slot["price"] and receipt["payment"] == "paid"
                and receipt["court"] == 1 and find({"bookings": original}, paid)["coachId"] == 9,
                "Missing paid lesson")
        pending = post("/staff/links", dict(request, action="start", request=str(uuid4())), coach)
        signed = client.link(provider, pending["channels"][index]["intent"], 9)
        require(post("/staff/links/approve", signed) == {"accepted": True}, "Expected binding")
        post("/staff", dict(action="logout"), coach)
        post(channel, request, expected=404)
        post(CLIENT, dict(request, action="start", number="12345678"), expected=404)
        revision = 1

        def policy(mode):
            nonlocal revision
            rules = [provider + "/coach/" + mode]
            change = dict(action="save", revision=revision, rules=rules)
            updated = post(settings, change, owner)
            revision += 1
            require(updated["revision"] == revision and updated["rules"] == rules, "Wrong login policy")

        def pair(code=False):
            return post(channel, request, require_code=code)

        def finish(pairing, body=entry, expected=200):
            ticket, number = pairing
            return post(CHANNEL, body, expected=expected, channel=ticket, pair=number)

        def authorize(pairing):
            proof = approval(post, client, pairing[1], provider, "coach", 9)
            require(post(CLIENT, proof) == {"accepted": True}, "Approval did not reach browser")
            return proof

        policy("linked")
        first = pair()
        proof = approval(post, client, first[1], provider, "coach", 9)
        post(CLIENT, dict(proof, confirmed=False), expected=400)
        post(CLIENT, dict(proof, actor="finance"), expected=409)
        post(CLIENT, proof, owner, 403)
        if index:
            foreign = approval(post, clients[0], first[1], provider, "coach", 9)
            post(CLIENT, foreign, expected=403)
        post(CLIENT, approval(post, client, first[1], provider, "coach", 5), expected=403)
        require(finish(first, expected=409) == {"error": "waiting"}, "Expected unapproved pair")
        accepted = compete(lambda: post(CLIENT, proof, expected=(200, 409)))
        require(accepted.count({"accepted": True}) == 1, "Approval race")
        device = finish(first)
        finish(first, expected=409)
        require(post("", dict(actor="coach"), device)["calendar"]["bookings"] == original, "Schedule changed")
        others = post("/staff/devices", dict(actor="coach", action="list"), device)
        require(not others["others"], "Approval left an extra staff device")
        profile = post("/staff/links", dict(actor="coach", action="status"), device)["channels"][index]
        post(CHANNEL+"/start", dict(request, version=profile["version"]), device, 404)
        post("/staff", dict(action="logout"), device)

        before = pair()
        authorize(before)
        policy("code")
        policy("linked")
        finish(before, expected=409)
        paused = pair()
        authorize(paused)
        for enabled, version in ((False, 1), (True, 2)):
            post("/staff", dict(action="access", role="coach", person=9, revision=version, enabled=enabled), owner)
        finish(paused, expected=403)
        removed = pair()
        authorize(removed)
        active = post("/staff", direct)
        post("/staff/links", dict(request, action="remove", revision=1, version=profile["version"], code=codes[8]), active)
        pending = post("/staff/links", dict(request, action="start", request=str(uuid4())), active)
        post("/staff/links/approve", client.link(provider, pending["channels"][index]["intent"], 9))
        post("/staff", dict(action="logout"), active)
        finish(removed, expected=403)

        waiting = pair()
        authorize(waiting)
        target = dict(role="coach", person=9, revision=3)
        info = post("/staff/reissue", dict(target, action="preview"), owner)
        issued = post("/staff/reissue", dict(target, action="issue", version=info["version"],
                      verified=True, code=codes[0]), owner)
        finish(waiting, expected=403)
        policy("code")
        missing = pair(True)
        authorize(missing)
        finish(missing, expected=403)
        finish(missing, dict(entry, code=issued["code"]), expected=409)
        correct = pair(True)
        authorize(correct)
        current = finish(correct, dict(entry, code=issued["code"]))
        require(post("", dict(actor="coach"), current)["calendar"]["bookings"] == original,
                "Code confirmation changed the original booking")
        require(find(api.read("player"), paid) == receipt, "Original payment changed")
        post("/staff", dict(action="logout"), current)
        if not index:
            policy("linked")
        check_coaches(api, post, login, owner, client, provider, CHANNEL, approval,
                      {5: codes[4], 9: issued["code"]}, ("player", payment, paid, receipt))
        # The owner may explicitly enable their own login, without enabling
        # credential recovery. A code is still required by this login policy.
        owner_link = dict(actor="owner", provider=provider)
        pending = post("/staff/links", dict(owner_link, action="start", request=str(uuid4())), owner)
        post("/staff/links/approve", client.link(provider, pending["channels"][index]["intent"], 1))
        post(settings, dict(action="save", revision=revision, rules=[provider+"/owner/code"]), owner)
        post("/staff", dict(action="logout"), owner)
        owner_pair = post(channel, owner_link, require_code=True)
        proof = approval(post, client, owner_pair[1], provider, "owner", 1)
        require(post(CLIENT, proof) == {"accepted": True}, "Missing owner confirmation")
        current = finish(owner_pair, dict(action="login", assignment="owner", code=codes[0]))
        post("/staff", dict(action="team"), current)
        post("/staff", dict(action="logout"), current)
        print(provider, "signed login after logout, both modes, D2, owner, single device and paid schedule OK.")

    for index, client in enumerate(clients):
        with TemporaryDirectory(prefix="migo-client-login-") as directory:
            args = copy(options)
            args.staff_channel_login = None
            args.channel_links = True
            args.staff_codes = Path(directory) / "staff.txt"
            args.staff_roster = root / "tests/club-web/linked-roster.json"
            run(args, clean, directory, recovery_fixture=client.configure,
                verify=lambda port, key: exercise(port, key, index, args.staff_codes))
