-- Only for a stopped copy with the original 7/8-column projections.
-- Preserve their signatures and grants. Older clients UNION the two results
-- by position. In particular seat_no must remain the last column.
CREATE OR REPLACE FUNCTION club.reconciliation(t int, v int, first_slot timestamptz, until_slot timestamptz)
RETURNS TABLE(ref bigint, slot timestamptz, amount bigint, state text, payment_state text, matched boolean, provider text)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT r.ref,r.slot,r.amount,r.state,r.payment_state,r.matched,r.provider
    FROM club.booking_review_rows(t,v,first_slot,until_slot) r
    WHERE club.actor()='finance' AND club.allowed(t,v)
$$;

CREATE OR REPLACE FUNCTION club.seat_reconciliation(t int, v int, first_slot timestamptz, until_slot timestamptz)
RETURNS TABLE(ref bigint, slot timestamptz, amount bigint, state text, payment_state text,
              matched boolean, provider text, seat_no bigint)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT r.ref,r.slot,r.amount,r.state,r.payment_state,r.matched,r.provider,r.seat_no
    FROM club.seat_review_rows(t,v,first_slot,until_slot) r
    WHERE club.actor()='finance' AND club.allowed(t,v)
$$;

-- Include matches so the shared 500-row cap applies before classification.
-- Do not expose amounts or providers on this read.
CREATE FUNCTION club.finance_reasons(t int, v int, first_slot timestamptz, until_slot timestamptz)
RETURNS TABLE(ref bigint, slot timestamptz, state text, payment_state text, matched boolean, seat_no bigint, reason text)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT r.ref,r.slot,r.state,r.payment_state,r.matched,r.seat_no,r.reason
    FROM (
        SELECT b.ref,b.slot,b.state,b.payment_state,b.matched,NULL::bigint AS seat_no,b.reason
        FROM club.booking_review_rows(t,v,first_slot,until_slot) b
        UNION ALL
        SELECT s.ref,s.slot,s.state,s.payment_state,s.matched,s.seat_no,s.reason
        FROM club.seat_review_rows(t,v,first_slot,until_slot) s
    ) r
    WHERE club.actor()='finance' AND club.allowed(t,v)
    ORDER BY r.slot,r.ref,r.seat_no LIMIT 501
$$;
ALTER FUNCTION club.finance_reasons(int,int,timestamptz,timestamptz) OWNER TO club_reports;
REVOKE ALL ON FUNCTION club.finance_reasons(int,int,timestamptz,timestamptz) FROM PUBLIC,club_runtime;
GRANT EXECUTE ON FUNCTION club.finance_reasons(int,int,timestamptz,timestamptz) TO club_runtime;
