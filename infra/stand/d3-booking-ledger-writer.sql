-- Только отдельный PG18 Stand после Up; этот LOGIN ничего не получает из миграции.
GRANT USAGE ON SCHEMA migo_booking,migo_catalog TO migo_d3_writer;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope() TO migo_d3_writer;
GRANT INSERT (tenant_id,id,current_snapshot_id,state) ON migo_booking.booking TO migo_d3_writer;
GRANT INSERT (tenant_id,booking_id,id,version,venue_id,game,coach_required)
    ON migo_booking.booking_snapshot TO migo_d3_writer;
GRANT INSERT (tenant_id,booking_id,snapshot_id,id,venue_id,kind,game,buffer_before_seconds,buffer_after_seconds),
      SELECT (during) ON migo_booking.snapshot_requirement TO migo_d3_writer;
GRANT INSERT (tenant_id,id,venue_id,resource_id,kind,during,state,booking_id,snapshot_id,requirement_id)
    ON migo_booking.allocation TO migo_d3_writer;
CREATE POLICY fixture_insert ON migo_booking.booking FOR INSERT TO migo_d3_writer
    WITH CHECK (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY fixture_insert ON migo_booking.booking_snapshot FOR INSERT TO migo_d3_writer
    WITH CHECK (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY fixture_insert ON migo_booking.snapshot_requirement FOR INSERT TO migo_d3_writer
    WITH CHECK (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY fixture_returning ON migo_booking.snapshot_requirement FOR SELECT TO migo_d3_writer
    USING (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY fixture_insert ON migo_booking.allocation FOR INSERT TO migo_d3_writer
    WITH CHECK (tenant_id=migo_catalog.tenant_scope());
