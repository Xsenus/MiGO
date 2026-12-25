-- LocalClub only. A durable account is distinct from any one sign-in or role.
-- The loader generates high-entropy access codes and sends only their digests.
CREATE TABLE club.staff_identity (
    tenant int NOT NULL, venue int NOT NULL, identity_id uuid NOT NULL,
    digest bytea NOT NULL CHECK(octet_length(digest)=32),
    PRIMARY KEY (tenant,venue,identity_id), UNIQUE(tenant,venue,digest)
);
ALTER TABLE club.staff_identity ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.staff_identity FORCE ROW LEVEL SECURITY;
GRANT SELECT ON club.staff_identity TO club_login;
CREATE POLICY verified_identity ON club.staff_identity FOR SELECT TO club_login
    USING (club.scoped(tenant,venue) AND digest=decode(current_setting('club.login_digest',true),'hex'));
