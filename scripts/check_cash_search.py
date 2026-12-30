"""Cross-page cash filters on disposable LocalClub fixtures only."""

from pathlib import Path
from tempfile import TemporaryDirectory

from check_cash_receipts import TABLES, simulate
from check_club_discrepancies import check_cash_results, prepare_issue_orders
from check_club_finance_copy import evidence
from check_club_finance_read import SEED
from check_club_staff import staff_client
from check_club_upgrade import credentials
from check_coach_statement import offline
from check_coach_upgrade import run
from check_local_club import Club, require
from run_local_club import clean_environment


def earlier_rows(folder, clean, count):
    require(type(count) is int and 1 <= count <= 1000, "Invalid synthetic page size")
    offline(folder, clean, f"""BEGIN;
        INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version)
        SELECT 1,1,gen_random_uuid(),'player',1,false,e.starts-interval '1 hour',e.starts,
               120000,'cancelled','unpaid',2
        FROM club.entry e CROSS JOIN generate_series(1,{count})
        WHERE (e.tenant,e.venue,e.customer,e.payment)=(1,1,'player','paid');
        COMMIT;""".encode())


def sparse(folder, clean):
    day, other = prepare_issue_orders(folder, clean, 5)
    simulate(folder, clean)
    codes = credentials(folder.with_suffix(".txt"))

    def verify(port, key):
        post, login = staff_client(Club(port, key), codes)
        users = login(6), login(7)
        for date in (day, None):
            query = dict(actor="finance", date=date, cashReview=True)
            after = ""
            rows = []
            while True:
                page = post("/report", dict(query, after=after), users[0])
                rows.extend(page["rows"])
                if not page["page"]["more"]:
                    break
                after = page["page"]["last"]
                require(len(rows) <= 1000, "Duplicate cash window")
            matches = [r for r in rows if r["cash"]["flagged"] or r["cash"]["unknown"]]
            require(len(rows) == count + 3 + int(date is None) and matches == rows[count:count+3] and
                    sum(r["matched"] for r in matches) == 2, "Wrong position or payment matching")
            check_cash_results(post, users, dict(query, cashFilter="issues"), matches)
            for value in ("complete", "pending"):
                check_cash_results(post, users, dict(query, cashFilter=value), [])
        search = dict(query, date=day, cashFilter="issues")
        check_cash_results(post, users, dict(search, date=other), [])
        check_cash_results(post, users, dict(search, start="14:00"), [matches[-1]])
        for who in (None, login(0), login(2), (users[0][0], users[1][1])):
            post("/report", dict(search, after=""), who, 403)
        for change in (dict(tenant=2), dict(venue=2), dict(after="bad"), dict(after=None), dict(cashFilter="all"),
                       dict(cashFilter=""), dict(cashFilter=1), dict(cashReview=False), dict(discrepanciesOnly=True),
                       dict(cashNumber="MG-0001", start="10:00"), dict(after=other+"T10:00/MG-0001")):
            post("/report", {**search, "after":"", **change}, users[0], 400)

    previous = 0
    for count in (499, 500, 1000):
        earlier_rows(folder, clean, count - previous)
        previous = count
        before = evidence(folder, clean, TABLES)
        run(folder, clean, verify)
        require(before == evidence(folder, clean, TABLES), "Search changed financial records")
    print("Cash search: first issue at 500, 501 and 1001, two finance accounts, booking and seat, day/week/hour, "
          "19 unchanged tables and D2 scope OK.", flush=True)


def dense(folder, clean):
    run(folder, clean, lambda *_: None, version=5)
    # Anchor the existing three-site volume fixture to the seven-day club calendar.
    seed = SEED.replace(b"timestamptz '2044-02-01 02:00Z'",
                        b"date_trunc('day',now(),'Asia/Novosibirsk') + interval '9 hours'")
    require(b'all_orders = "756"' in offline(folder, clean, seed), "Wrong volume")
    offline(folder, clean, b"""BEGIN;
    SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
    DO $docs$
    DECLARE orders uuid[]; item uuid; n int:=0;
    BEGIN
        SELECT array_agg(id ORDER BY id) INTO orders FROM club.payment_order WHERE (tenant,venue,state)=(1,1,'confirmed');
        SET LOCAL ROLE club_payment_input;
        FOREACH item IN ARRAY orders LOOP
            n:=n+1;
            IF club.record_cash_event(1,1,'training','club-1-1',item,'sale',item,gen_random_uuid(),120000,'RUB',
                CASE WHEN n<=50 THEN 'declined' ELSE 'confirmed' END) IS DISTINCT FROM 'applied'
            THEN RAISE EXCEPTION 'Invalid fixture receipt'; END IF;
            EXIT WHEN n=101;
        END LOOP;
        RESET ROLE;
    END $docs$;
    COMMIT;""")
    before = evidence(folder, clean, TABLES)

    def verify(port, key):
        post, login = staff_client(Club(port, key), credentials(folder.with_suffix(".txt")))
        users = login(6), login(7)
        query = dict(actor="finance", date=None, cashReview=True)
        rows = post("/report", query, users[0])["rows"]
        require(len(rows) == 252, "Unexpected site")
        for value, status, size in (("issues", "declined", 50), ("complete", "confirmed", 51), ("pending", "pending", 151)):
            expected = [r for r in rows if r["cash"][status]]
            require(len(expected) == size, "Wrong number of receipts")
            check_cash_results(post, users, dict(query, cashFilter=value), expected)

    run(folder, clean, verify)
    require(before == evidence(folder, clean, TABLES), "Dense search changed stored facts")
    print("Cash search pages: 50 declined, 51 confirmed, 151 pending, exact rows, amounts and last match OK.")


def check_search():
    clean = clean_environment()
    with TemporaryDirectory(prefix="migo-search-") as tmp:
        sparse(Path(tmp).resolve() / "sparse", clean)
        dense(Path(tmp).resolve() / "dense", clean)


if __name__ == "__main__":
    check_search()
