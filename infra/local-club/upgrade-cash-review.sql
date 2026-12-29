-- On a stopped copy only. Install one read projection over an existing,
-- validated receipt module. Preserve every observation and original function.
DO $source$
DECLARE
    rules int;
    copied boolean;
BEGIN
-- include report-source.sql
-- include cash-source.sql

    IF EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname='finance_cash_page')
    THEN RAISE EXCEPTION 'Expected earlier cash module'; END IF;
-- include cash-ledger-source.sql

    EXECUTE replace($cash$
-- include cash-review.sql
$cash$,'_review_rows(',CASE WHEN copied THEN '_issue_rows(' ELSE '_review_rows(' END);
END $source$;

-- include check-cash-page.sql
