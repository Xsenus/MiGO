using System.Data;
using Npgsql;

namespace MiGO.Api.Modules.Access;

// Internal stand only. A link is never a session, a grant, or a booking authorization.
internal sealed class PostgresChannelLinks(NpgsqlDataSource writer, StandChannelVerifier verifier)
{
    internal Task<bool> ConfirmAsync(StandSessionSelection session, Guid venue, Guid intent,
        StandIdentityProvider provider, Guid installation, string? initData, CancellationToken ct)
    {
        var proof = verifier.Verify(session, intent, provider, installation, initData);
        return proof is null ? Task.FromResult(false) : Run(session, venue, proof.Identity, proof, ct);
    }

    internal Task<bool> HasConfirmedAsync(StandSessionSelection session, Guid venue,
        StandExternalIdentity identity, CancellationToken ct) => Run(session, venue, identity, null, ct);

    private async Task<bool> Run(StandSessionSelection session, Guid venue, StandExternalIdentity identity,
        StandVerifiedLink? proof, CancellationToken ct)
    {
        var choice = new BookingSelection(new(session.Scope.TenantId,RoleScopeKind.Venue,venue),session.Scope.AccountId);
        if (!choice.Valid || session.SessionId == Guid.Empty || !identity.Valid ||
            !verifier.Registered(session.Scope.TenantId,identity)) return false;
        ct.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var token = limit.Token;
            await using var c = await writer.OpenConnectionAsync(token);
            await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            var stamp = await Enter(tx,choice,session,token);
            if (stamp is null) return false;

            NpgsqlCommand Command(string sql)
            {
                var q = new NpgsqlCommand(sql,c,tx);
                PostgresVenueAuthority.AddScope(q,choice);
                q.Parameters.AddWithValue("account",session.Scope.AccountId);
                q.Parameters.AddWithValue("session",session.SessionId);
                q.Parameters.AddWithValue("admission",stamp.Admission);
                q.Parameters.AddWithValue("provider",identity.Provider.ToString());
                q.Parameters.AddWithValue("installation",identity.InstallationId);
                q.Parameters.AddWithValue("subject",identity.SubjectId);
                if (proof is not null)
                {
                    q.Parameters.AddWithValue("intent",proof.IntentId);
                    q.Parameters.AddWithValue("event",proof.EventId);
                    q.Parameters.AddWithValue("issued",proof.OccurredAt);
                    q.Parameters.AddWithValue("expiry",proof.ExpiresAt);
                }
                return q;
            }

            bool accepted;
            if (proof is null)
            {
                await using var read = Command("""
                    SELECT EXISTS(SELECT FROM migo_channel.binding
                        WHERE tenant_id=@tenant AND account_id=@account AND provider=@provider
                          AND installation_id=@installation AND subject_id=@subject)
                    """);
                accepted = await read.ExecuteScalarAsync(token) is true;
            }
            else
            {
                // Both the intended session and the admission that authorized it are immutable.
                await using var claim = Command("""
                    INSERT INTO migo_channel.consumed(tenant_id,account_id,intent_id,provider,installation_id,subject_id,event_id)
                    SELECT @tenant,@account,@intent,@provider,@installation,@subject,@event
                    """ + Eligible + " ON CONFLICT DO NOTHING");
                if (await claim.ExecuteNonQueryAsync(token) != 1) return false;
                await using var bind = Command("""
                    INSERT INTO migo_channel.binding(tenant_id,account_id,intent_id,provider,installation_id,subject_id)
                    VALUES(@tenant,@account,@intent,@provider,@installation,@subject)
                    ON CONFLICT DO NOTHING
                    """);
                // Just like the in-memory policy a valid but conflicting attempt is terminal.
                accepted = await bind.ExecuteNonQueryAsync(token) == 1;
                await using var fresh = Command("SELECT EXISTS (SELECT 1 " + Eligible + ")");
                if (await fresh.ExecuteScalarAsync(token) is not true) return false;
            }
            if (await PostgresVenueAuthority.ObserveVenueAsync(tx,choice,session.SessionId,token) != stamp)
                return false;
            await tx.CommitAsync(token);
            return accepted;
        }
        catch (Exception e) when (e is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            // No confirmation is returned on uncertain COMMIT. Re-read under a current session.
            return false;
        }
    }

    internal static async Task<PostgresVenueAuthority.VenueStamp?> Enter(NpgsqlTransaction tx,
        BookingSelection choice, StandSessionSelection session, CancellationToken ct)
    {
        if (!choice.Valid || choice.SubjectId != session.Scope.AccountId ||
            choice.Scope.TenantId != session.Scope.TenantId || session.SessionId == Guid.Empty) return null;
        var c = tx.Connection!;
        await using (var setup = new NpgsqlCommand("""
            SELECT set_config('lock_timeout','2500ms',true),set_config('migo.channel_session',$1,true)
            """,c,tx))
        {
            setup.Parameters.AddWithValue(session.SessionId.ToString("D"));
            await setup.ExecuteNonQueryAsync(ct);
        }
        if (!await PostgresVenueAuthority.BindAccessScopeAsync(c,tx,session.Scope,VenueSessionAuthority.Durable,ct))
            return null;
        await using (var gate = new NpgsqlCommand("SELECT migo_c2_gate.lock_current_tenant()",c,tx))
            if (await gate.ExecuteScalarAsync(ct) is not true) return null;
        return await PostgresVenueAuthority.ObserveVenueAsync(tx,choice,session.SessionId,ct);
    }

    private const string Eligible = """

        FROM migo_channel.intent i
        JOIN migo_session_store.verified_session s USING(tenant_id,account_id,session_id,admission_id)
        CROSS JOIN (SELECT pg_catalog.clock_timestamp() AS observed) t
        WHERE i.tenant_id=@tenant AND i.account_id=@account AND i.session_id=@session
          AND i.venue_id=@venue AND i.admission_id=@admission AND i.intent_id=@intent
          AND i.provider=@provider AND i.installation_id=@installation AND i.subject_id=@subject
          AND i.starts_at>=s.starts_at AND i.starts_at<=@issued AND @issued<=t.observed
          AND t.observed<i.expires_at AND t.observed<@expiry
          AND NOT EXISTS (SELECT FROM migo_channel.withdrawal w
              WHERE (w.tenant_id,w.account_id,w.intent_id)=(i.tenant_id,i.account_id,i.intent_id))
        """;
}
