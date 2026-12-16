-- Учебная схема для scripts/probe_organizations.sh. Не продуктовая миграция.
BEGIN;
DO $$
BEGIN
    IF current_user <> 'probe_owner' OR current_database() <> 'g0_probe'
       OR current_setting('listen_addresses') <> ''
       OR current_setting('data_directory') NOT LIKE '/tmp/migo-g0-%/data' THEN
        RAISE EXCEPTION 'Expected a disposable G0 cluster';
    END IF;
END $$;

CREATE EXTENSION btree_gist;
CREATE ROLE probe_app LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
CREATE TABLE probe_org (org text PRIMARY KEY);
INSERT INTO probe_org VALUES ('A'), ('B');
CREATE TABLE probe_site (
    org text NOT NULL REFERENCES probe_org (org),
    site_no integer NOT NULL,
    PRIMARY KEY (org, site_no)
);
CREATE TABLE probe_claim (
    org text NOT NULL,
    site_no integer NOT NULL,
    resource_no integer NOT NULL,
    slot tstzrange NOT NULL,
    FOREIGN KEY (org, site_no) REFERENCES probe_site (org, site_no),
    CHECK (NOT isempty(slot) AND lower_inc(slot) AND NOT upper_inc(slot)
           AND NOT upper_inf(slot) AND isfinite(lower(slot)) AND isfinite(upper(slot))),
    -- Тренер общий для двух площадок A; добавление site_no здесь пропустило бы конфликт.
    EXCLUDE USING gist (org WITH =, resource_no WITH =, slot WITH &&)
);
INSERT INTO probe_site VALUES ('A', 1), ('A', 2), ('B', 1);
INSERT INTO probe_claim
    SELECT org, 1, 7, '[2030-01-03 09:00Z,2030-01-03 10:00Z)'
    FROM probe_site WHERE site_no = 1;
ALTER TABLE probe_org ENABLE ROW LEVEL SECURITY;
CREATE POLICY org_scope ON probe_org FOR SELECT TO probe_app
    USING (org = nullif(current_setting('migo.org', true), ''));
GRANT SELECT ON probe_org TO probe_app;
ALTER TABLE probe_site ENABLE ROW LEVEL SECURITY;
ALTER TABLE probe_claim ENABLE ROW LEVEL SECURITY;
CREATE POLICY site_scope ON probe_site TO probe_app
    USING (org = nullif(current_setting('migo.org', true), ''))
    WITH CHECK (org = nullif(current_setting('migo.org', true), ''));
CREATE POLICY claim_scope ON probe_claim TO probe_app
    USING (org = nullif(current_setting('migo.org', true), ''))
    WITH CHECK (org = nullif(current_setting('migo.org', true), ''));
GRANT SELECT, INSERT, UPDATE, DELETE ON probe_site, probe_claim TO probe_app;
COMMIT;
