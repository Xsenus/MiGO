-- Bootstrap of a new synthetic LocalClub only. Ordinary restarts do not run this file.
-- The original number never changes. A move can change both starts and court.
CREATE INDEX entry_receipt_number ON club.entry(tenant,venue,number);
CREATE INDEX entry_revised ON club.entry(tenant,venue) WHERE version>1;
