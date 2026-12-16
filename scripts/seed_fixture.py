"""Версионированные учебные данные и независимый эталон результатов SQL."""
from collections import Counter
from dataclasses import dataclass
from hashlib import sha256
from typing import NamedTuple

VERSION = "migo-seed-v1"
DEFAULT_SEED = 413
BASE = "TIMESTAMPTZ '2030-01-01 00:00:00+00'"


@dataclass(frozen=True)
class Profile:
    organizations: int
    sites: int
    facts: int
    hot_percent: int = 0


PROFILES = {
    "small": Profile(2, 4, 800),
    "normal": Profile(8, 24, 8_000),
    "stress": Profile(8, 24, 24_000, 80),
    "growth": Profile(80, 240, 80_000),
}


class Fact(NamedTuple):
    id: int
    org: int
    site: int
    resource: int
    person: int
    starts: int
    ends: int
    happened: int
    due: int
    active: int
    queued: int
    provider: int
    reference: int


def generate(profile, seed):
    """Никаких wall clock, locale, PRNG среды, ФИО или внешних источников."""
    if not 1 <= seed <= 1_000_000_000:
        raise ValueError("Seed должен быть целым от 1 до 1 000 000 000.")
    hot = profile.facts * profile.hot_percent // 100
    for index in range(profile.facts):
        if hot and index < hot:
            turn, site = index, 1
        elif hot:
            turn, site_index = divmod(index - hot, profile.sites - 1)
            site = site_index + 2
        else:
            turn, site_index = divmod(index, profile.sites)
            site = site_index + 1
        org = (site - 1) % profile.organizations + 1
        starts = turn * 30 + (site + seed) % 29
        yield Fact(index + 1, org, site, (turn + seed) % 4 + 1, (turn // 4 + seed) % 16 + 1,
                   starts, starts + 60, turn // 4 * 120, starts + 10, int(turn % 13 != 12),
                   int((turn + seed) % 4 == 0), (turn + seed) % 2 + 1, turn + 1)


@dataclass(frozen=True)
class Dataset:
    facts: list[Fact]
    payload: str
    manifest: dict


def build_dataset(name, seed):
    profile = PROFILES[name]
    facts = list(generate(profile, seed))
    payload = "".join(",".join(map(str, fact)) + "\n" for fact in facts)
    manifest = {
        "version": VERSION,
        "profile": name,
        "seed": seed,
        "organizations": profile.organizations,
        "sites": profile.sites,
        "facts": len(facts),
        "by_org": dict(sorted(Counter(fact.org for fact in facts).items())),
        "by_site": dict(sorted(Counter(fact.site for fact in facts).items())),
        "sha256": sha256(payload.encode("ascii")).hexdigest(),
    }
    return Dataset(facts, payload, manifest)


@dataclass(frozen=True)
class Query:
    sql: str
    expected: list[int]


def query_shapes(dataset):
    """Ожидаемые строки считаются отдельно в Python, не из ответа от PostgreSQL."""
    facts = dataset.facts
    hot = facts[0]
    quiet = next(fact for fact in facts if fact.site == dataset.manifest["sites"])
    from_fact = "SELECT id FROM pg_temp.migo_seed_fact"
    queries = {}
    for alias, anchor in (("calendar_hot", hot), ("calendar_quiet", quiet)):
        # Первая площадка доказывает пересечение начала окна, последняя — смежную границу [).
        start = anchor.starts + 30 if alias == "calendar_hot" else anchor.ends
        end = start + 180
        expected = sorted(
            (r for r in facts if (r.org, r.site, r.resource) == (anchor.org, anchor.site, anchor.resource)
             and r.active and r.starts < end and start < r.ends), key=lambda r: (r.starts, r.id))
        if any(r.id == anchor.id for r in expected) != (alias == "calendar_hot"):
            raise ValueError("Не соблюдена граница пересечения учебного календаря.")
        queries[alias] = Query(
            f"{from_fact} WHERE org={anchor.org} AND site={anchor.site} AND resource={anchor.resource}"
            f" AND active=1 AND during && tstzrange({BASE} + {start} * interval '1 minute',"
            f" {BASE} + {end} * interval '1 minute', '[)') ORDER BY starts, id",
            [r.id for r in expected])

    start, end = hot.starts, hot.starts + 2 * 24 * 60
    crm = sorted((r for r in facts if (r.org, r.site) == (hot.org, hot.site) and start <= r.starts < end),
                 key=lambda r: (r.starts, r.id))
    queries["crm_page"] = Query(
        f"{from_fact} WHERE org={hot.org} AND site={hot.site} AND starts >= {start} AND starts < {end}"
        " ORDER BY starts, id LIMIT 50", [r.id for r in crm[:50]])

    history = sorted((r for r in facts if (r.org, r.person) == (hot.org, hot.person)),
                     key=lambda r: (r.happened, r.id), reverse=True)
    # Пять строк рассекают одинаковую минуту учебной истории: курсор обязательно включает ID.
    size = 5
    cursor = history[size - 1]
    if cursor.happened != history[size].happened:
        raise ValueError("Курсор должен пересекать группу с одинаковой минутой.")
    history_query = f"{from_fact} WHERE org={hot.org} AND person={hot.person}"
    sorting = f" ORDER BY happened DESC, id DESC LIMIT {size}"
    queries["history_first"] = Query(history_query + sorting, [r.id for r in history[:size]])
    queries["history_after"] = Query(
        f"{history_query} AND (happened,id) < ({cursor.happened},{cursor.id})" + sorting,
        [r.id for r in history[size:size * 2]])

    cutoff = 24 * 60
    due = sorted((r for r in facts if r.org == hot.org and r.queued and r.due <= cutoff), key=lambda r: (r.due, r.id))
    queries["queue_batch"] = Query(
        f"{from_fact} WHERE org={hot.org} AND queued=1 AND due <= {cutoff} ORDER BY due,id LIMIT 32",
        [r.id for r in due[:32]])
    queries["settlement_key"] = Query(
        f"{from_fact} WHERE org={hot.org} AND provider={hot.provider} AND site={hot.site}"
        f" AND reference={hot.reference}", [hot.id])
    if not all(query.expected for query in queries.values()):
        raise ValueError("Учебная форма неожиданно возвращает пустую выборку.")
    return queries
