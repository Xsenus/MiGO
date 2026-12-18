"""Check two synthetic observations, not the implementation of leaving an Open Play."""
import json
import sys


class ContractError(ValueError):
    pass


def require(ok, message):
    if not ok:
        raise ContractError(message)


def fields(value, names):
    require(type(value) is dict and set(value) == set(names.split()), "unexpected observation fields")


def key(value):
    require(type(value) is str and value.isascii() and 0 < len(value) <= 80
            and all(c.isalnum() or c in "-_" for c in value), "invalid synthetic key")
    return value


def resource_set(rows):
    require(type(rows) is list and rows, "expected occupied resources")
    result, allocation_ids, resource_ids = set(), set(), set()
    for row in rows:
        fields(row, "kind resource allocation")
        kind = row["kind"]
        require(kind in ("court", "coach"), "unknown resource kind")
        resource, allocation = key(row["resource"]), key(row["allocation"])
        # The catalog identifies a resource by ID in the tenant; kind is not part of its key.
        require(resource not in resource_ids, "duplicate resource ID")
        require(allocation not in allocation_ids, "duplicate allocation ID")
        result.add((kind, resource, allocation))
        resource_ids.add(resource)
        allocation_ids.add(allocation)
    require(any(kind == "court" for kind, _, _ in result), "event has no occupied court")
    return result


def snapshot(observation, target):
    fields(observation, "target capacity occupied_seats occupied_resources")
    require(observation["target"] == target, "observation belongs to a different target")
    capacity = observation["capacity"]
    require(type(capacity) is int and capacity > 0, "invalid supplied capacity")
    seats = observation["occupied_seats"]
    require(type(seats) is list, "expected occupied seat keys")
    unique = {key(seat) for seat in seats}
    require(len(unique) == len(seats) <= capacity, "duplicate seat or capacity exceeded")
    return capacity, unique, resource_set(observation["occupied_resources"])


def check(receipt):
    fields(receipt, "format target departed_seat before after")
    require(receipt["format"] == "synthetic-open-play-seat-release/v1", "unknown fixture format")
    target = receipt["target"]
    fields(target, "kind organization venue event")
    require(target["kind"] == "event-seat", "resource-slot is not an event-seat target")
    for field in ("organization", "venue", "event"):
        key(target[field])
    departed = key(receipt["departed_seat"])
    capacity, before, resources = snapshot(receipt["before"], target)
    new_capacity, after, new_resources = snapshot(receipt["after"], target)
    require(departed in before and after == before - {departed}, "wrong seat transition")
    require(new_capacity == capacity, "event capacity changed")
    require(new_resources == resources, "an occupied resource or allocation changed")


def unique_fields(pairs):
    result = {}
    for name, value in pairs:
        require(name not in result, "duplicate JSON key")
        result[name] = value
    return result


def main():
    try:
        # Bounded stdin: never read a URL, DB, environment variable or customer file.
        raw = sys.stdin.buffer.read(65537)
        require(len(raw) <= 65536, "fixture exceeds 64 KiB")
        check(json.loads(raw.decode("utf-8"), object_pairs_hook=unique_fields))
    except (ValueError, RecursionError) as error:
        # Do not echo raw input or unknown field values.
        print(str(error) if isinstance(error, ContractError) else "invalid fixture JSON", file=sys.stderr)
        return 1
    print("PASS: exactly one occupied seat released; same occupied resource and allocation IDs (synthetic).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
