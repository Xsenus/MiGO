using System.Data;
using Npgsql;

namespace MiGO.Api.Modules.Access;

// Separate trusted action of an already authenticated member. The correlation ID is
// independent of both the session handle and the random start_param sent to the channel.
internal sealed class PostgresChannelConsent(NpgsqlDataSource issuer, StandChannelVerifier routes, TimeSpan lifetime)
{
    internal Task<Guid?> BeginAsync(StandSessionSelection session, Guid venue, Guid request,
        StandExternalIdentity identity, CancellationToken ct) =>
        identity.Valid && routes.Registered(session.Scope.TenantId,identity)
            ? Execute(session,venue,request,identity,ct) : Task.FromResult<Guid?>(null);

    internal async Task<bool> WithdrawAsync(StandSessionSelection session, Guid venue, Guid intent,
        CancellationToken ct) => await Execute(session,venue,intent,null,ct) is not null;

    private async Task<Guid?> Execute(StandSessionSelection session, Guid venue, Guid id,
        StandExternalIdentity? identity, CancellationToken ct)
    {
        var choice = new BookingSelection(new(session.Scope.TenantId,RoleScopeKind.Venue,venue),session.Scope.AccountId);
        if (!choice.Valid || session.SessionId == Guid.Empty || id == Guid.Empty ||
            identity.HasValue && lifetime <= TimeSpan.Zero) return null;
        ct.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var token = limit.Token;
            await using var c = await issuer.OpenConnectionAsync(token);
            await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted,token);
            var stamp = await PostgresChannelLinks.Enter(tx,choice,session,token);
            if (stamp is null) return null;

            NpgsqlCommand Command(string sql)
            {
                var q = new NpgsqlCommand(sql,c,tx);
                PostgresVenueAuthority.AddScope(q,choice);
                q.Parameters.AddWithValue("account",choice.SubjectId);
                q.Parameters.AddWithValue("session",session.SessionId);
                q.Parameters.AddWithValue("admission",stamp.Admission);
                q.Parameters.AddWithValue("id",id);
                if (identity is { } known)
                {
                    q.Parameters.AddWithValue("provider",known.Provider.ToString());
                    q.Parameters.AddWithValue("installation",known.InstallationId);
                    q.Parameters.AddWithValue("subject",known.SubjectId);
                    q.Parameters.AddWithValue("lifetime",lifetime);
                }
                return q;
            }

            // A retry only returns the original challenge for the same live operation.
            // Neither retries nor a changed target extend its validity or revive a withdrawn request.
            await using (var write = Command(identity.HasValue ? Begin : Withdraw))
                await write.ExecuteNonQueryAsync(token);
            await using var check = Command(identity.HasValue ? Active : Withdrawn);
            if (await check.ExecuteScalarAsync(token) is not Guid intent ||
                await PostgresVenueAuthority.ObserveVenueAsync(tx,choice,session.SessionId,token) != stamp)
                return null;
            await tx.CommitAsync(token);
            return intent;
        }
        catch (Exception e) when (e is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    private const string Begin = """
        WITH instant AS MATERIALIZED (SELECT pg_catalog.clock_timestamp() AS t)
        INSERT INTO migo_channel.intent(tenant_id,account_id,admission_id,session_id,venue_id,intent_id,
            provider,installation_id,subject_id,starts_at,expires_at,request_id)
        SELECT @tenant,@account,@admission,@session,@venue,gen_random_uuid(),
               @provider,@installation,@subject,t,least(t+@lifetime,s.expires_at),@id
        FROM migo_session_store.verified_session s CROSS JOIN instant
        JOIN migo_channel.installation r ON r.tenant_id=@tenant AND r.provider=@provider
          AND r.installation_id=@installation
        WHERE s.tenant_id=@tenant AND s.account_id=@account AND s.session_id=@session
          AND s.admission_id=@admission AND s.revoked_at IS NULL AND s.starts_at<=t AND t<s.expires_at
        ON CONFLICT (tenant_id,account_id,request_id) DO NOTHING
        """;

    private const string Pending = """

        FROM migo_channel.intent i
        WHERE i.tenant_id=@tenant AND i.account_id=@account AND i.session_id=@session
          AND i.admission_id=@admission AND i.venue_id=@venue AND i.expires_at>pg_catalog.clock_timestamp()
          AND NOT EXISTS(SELECT FROM migo_channel.consumed c
              WHERE (c.tenant_id,c.account_id,c.intent_id)=(i.tenant_id,i.account_id,i.intent_id))
        """;

    private const string Active = "SELECT i.intent_id " + Pending + """

          AND i.request_id=@id AND i.provider=@provider AND i.installation_id=@installation AND i.subject_id=@subject
          AND NOT EXISTS(SELECT FROM migo_channel.withdrawal w
              WHERE (w.tenant_id,w.account_id,w.intent_id)=(i.tenant_id,i.account_id,i.intent_id))
        """;

    private const string Withdraw = """
        INSERT INTO migo_channel.withdrawal(tenant_id,account_id,intent_id)
        SELECT i.tenant_id,i.account_id,i.intent_id
        """ + Pending + " AND i.intent_id=@id ON CONFLICT DO NOTHING";

    private const string Withdrawn = "SELECT i.intent_id " + Pending + """

          AND i.intent_id=@id AND EXISTS(SELECT FROM migo_channel.withdrawal w
              WHERE (w.tenant_id,w.account_id,w.intent_id)=(i.tenant_id,i.account_id,i.intent_id))
        """;
}
