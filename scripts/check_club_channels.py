"""Policy, consent and immutable delivery checks for the loopback transport only."""
import time
from uuid import uuid4

from check_local_club import choice, command, require


def check_channels(api, send, change):
    def read(actor):
        return send("/channels", actor=actor, action="read")

    def save(actor, telegram, maximum, preferred="telegram"):
        request = dict(read(actor)["plan"], actor=actor, action="save", key=str(uuid4()),
                       telegram=telegram, max=maximum, preferred=preferred)
        result = send("/channels", **request)
        require(result["plan"]["revision"] == request["revision"] + 1 and
                result == send("/channels", **request), "Plan replay or revision")
        send("/channels", **dict(request, key=str(uuid4())), expected=(409,))
        send("/channels", **dict(request, revision=result["plan"]["revision"]), expected=(400,))
        return request

    for actor in ("finance", "visitor", "coach"):
        send("/channels", actor=actor, action="read", expected=(403,))
    require(read("player")["available"] == {"telegram": False, "max": False}, "Unexpected default opt-in")
    disabled = dict(read("player")["plan"], actor="player", action="save", key=str(uuid4()), telegram="allow")
    send("/channels", **disabled, expected=(409,))
    settings = save("owner", "failed", "delivered")
    send("/channels", **dict(settings, actor="admin"), expected=(400,))
    send("/channels", **dict(settings, tenant=2), expected=(400,))
    send("/channels", **dict(settings, max="allow"), expected=(400,))
    send("/channels", **dict(settings, run=str(uuid4())), expected=(409,))
    consent = save("player", "allow", "allow")
    require(read("guest")["plan"]["max"] == "off", "Cross-profile consent")
    day = api.read("player")["days"][2]

    def book_and_wait(start, expected):
        row = api.write("player", command("book", **choice(api.read("player"), day, start, 1)))
        deadline = time.monotonic() + 12
        while True:
            inbox = api.read("player")["notices"]
            hits = [n for n in inbox if n["kind"] == "book" and n["start"] == start and n["date"] == day]
            if hits and len(hits[0]["deliveries"]) >= len(expected):
                require(len(hits) == 1 and hits[0]["deliveries"] == expected, "Unexpected delivery history")
                return row
            require(time.monotonic() < deadline, "Missing channel result")
            time.sleep(.25)

    first = book_and_wait("09:00", [{"channel": "telegram", "outcome": "failed"},
                                   {"channel": "max", "outcome": "delivered"}])
    save("owner", "unknown", "delivered")
    second = book_and_wait("10:00", [{"channel": "telegram", "outcome": "unknown"}])
    save("player", "allow", "allow", "max")
    third = book_and_wait("11:00", [{"channel": "max", "outcome": "delivered"}])
    save("player", "off", "off")
    fourth = book_and_wait("12:00", [])
    for item in (first, second, third, fourth):
        api.write("player", command("cancel", item))
    late = [n for n in api.read("player")["notices"] if n["kind"] == "book" and n["start"] == "10:00" and n["date"] == day]
    require(len(late) == 1 and len(late[0]["deliveries"]) == 1, "Unknown caused another attempt")
    save("player", "allow", "allow")
    obsolete = dict(read("player")["plan"], actor="player", action="save", key=str(uuid4()))
    send(**change("player"))
    send("/channels", actor="player", action="read", expected=(403,))
    send(**change("player", True))
    send("/channels", **obsolete, expected=(409,))
    replay = send("/channels", **consent)
    require(replay["plan"]["telegram"] == replay["plan"]["max"] == "off", "Archive renewed consent")
    save("owner", "off", "off")
    print("Channel HTTP: defaults, opt-ins, preferred route, refusal, unknown, inbox, replay and archive OK.")
