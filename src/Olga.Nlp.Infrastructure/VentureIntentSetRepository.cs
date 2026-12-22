using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using Olga.Nlp.Application;
using Olga.Nlp.Contracts;
using Olga.Nlp.Domain;

namespace Olga.Nlp.Infrastructure;

public sealed class InMemoryVentureIntentSetRepository : IVentureIntentSetRepository
{
    private readonly ConcurrentDictionary<string, SetState> sets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SetState> intentSets = new(StringComparer.Ordinal);
    private long nextRevision;

    public Task<VentureIntentSetResponse> SaveAsync(string memberId, VentureIntentSetUpsertRequest request,
        Func<bool, CancellationToken, Task<VentureIntentSetResponse>> saveIntents, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var stored = sets.GetOrAdd(request.IntentSetId, _ => new SetState(memberId, request.VentureId,
            request.OfferIntentId, request.WantIntentId, request.OfferText, request.WantText, request.TagFingerprint!,
            Interlocked.Increment(ref nextRevision)));
        if (stored.MemberId != memberId || stored.VentureId != request.VentureId
            || stored.OfferIntentId != request.OfferIntentId || stored.WantIntentId != request.WantIntentId
            || stored.OfferText != request.OfferText || stored.WantText != request.WantText
            || stored.TagFingerprint != request.TagFingerprint)
            throw new DomainConflictException("VENTURE_INTENT_SET_CONFLICT");
        var replay = intentSets.TryGetValue(request.OfferIntentId, out var offer) && ReferenceEquals(offer, stored)
            && intentSets.TryGetValue(request.WantIntentId, out var want) && ReferenceEquals(want, stored);
        return saveIntents(replay, ct);
    }

    public Task BindIntentAsync(string memberId, string intentSetId, string intentId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!sets.TryGetValue(intentSetId, out var state)
            || !string.Equals(state.MemberId, memberId, StringComparison.Ordinal)
            || intentId != state.OfferIntentId && intentId != state.WantIntentId)
            throw new DomainConflictException("VENTURE_INTENT_BIND_FAILED");
        intentSets.AddOrUpdate(intentId, state, (_, previous) =>
            previous.MemberId == memberId && previous.VentureId == state.VentureId && previous.Revision <= state.Revision
                ? state : throw new DomainConflictException("VENTURE_INTENT_BIND_FAILED"));
        return Task.CompletedTask;
    }

    public Task<PrimaryIntentHistoryPage> ListHistoryAsync(string memberId, string? cursor, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var items = sets.Where(x => x.Value.MemberId == memberId).Take(limit)
            .Select(x => new PrimaryIntentHistoryItem(x.Key, x.Value.VentureId, 1, "ACTIVE", "in-memory", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)).ToArray();
        return Task.FromResult(new PrimaryIntentHistoryPage(items, null));
    }

    private sealed record SetState(string MemberId, string VentureId, string OfferIntentId, string WantIntentId,
        string OfferText, string WantText, string TagFingerprint, long Revision);
}

public sealed class VentureIntentSetRepository(NpgsqlDataSource dataSource, NlpDbContext db) : IVentureIntentSetRepository
{
    public Task<VentureIntentSetResponse> SaveAsync(string memberId, VentureIntentSetUpsertRequest request,
        Func<bool, CancellationToken, Task<VentureIntentSetResponse>> saveIntents, CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({memberId}, 0))", token);
            await using (var active = CreateTransactionCommand("""
                SELECT EXISTS (SELECT 1 FROM iam.member WHERE member_id = @member_id AND status = 'ACTIVE' AND deleted_at IS NULL)
                """))
            {
                Add(active, "member_id", memberId);
                if (await active.ExecuteScalarAsync(token) is not true) throw new DomainConflictException("MEMBER_NOT_ACTIVE");
            }
            var replay = await BeginAsync(memberId, request, token);
            if (!replay) await CheckTagChangeAsync(memberId, request.TagFingerprint!, token);
            var response = await saveIntents(replay, token);
            await transaction.CommitAsync(token);
            return response;
        }, ct);

    private async Task<bool> BeginAsync(string memberId, VentureIntentSetUpsertRequest request, CancellationToken ct)
    {
        await using var command = CreateTransactionCommand("""
            INSERT INTO nlp.venture_intent_set (
                intent_set_id, venture_pk, owner_member_id, intent_version, raw_text,
                structured_intent_json, tag_fingerprint, previewed_at, valid_until, status)
            SELECT @intent_set_id, v.venture_pk, @member_id,
                   COALESCE((SELECT max(intent_version)+1 FROM nlp.venture_intent_set WHERE venture_pk=v.venture_pk),1),
                   @raw_text, @structured_intent_json, @tag_fingerprint, @previewed_at, @valid_until, 'PROCESSING'
            FROM core.venture v WHERE v.venture_id=@venture_id AND v.owner_member_id=@member_id AND v.status='ACTIVE'
            ON CONFLICT (intent_set_id) DO NOTHING
            """);
        Add(command, "intent_set_id", request.IntentSetId);
        Add(command, "member_id", memberId);
        Add(command, "raw_text", $"OFFER: {request.OfferText}\nWANT: {request.WantText}");
        command.Parameters.Add("structured_intent_json", NpgsqlDbType.Jsonb).Value = request.StructuredIntent.GetRawText();
        Add(command, "tag_fingerprint", request.TagFingerprint!);
        command.Parameters.AddWithValue("previewed_at", request.PreviewedAt!.Value);
        command.Parameters.AddWithValue("valid_until", request.ExpiresAt);
        Add(command, "venture_id", request.VentureId);

        if (await command.ExecuteNonQueryAsync(ct) != 0) return false;

        // Treat a matching stored request as a replay only if activation finished or jobs
        // can still finish it. A retry can rebuild a legacy partial save or exhausted job.
        await using var replay = CreateTransactionCommand("""
            SELECT 2=count(i.intent_id) AND (
                s.status='ACTIVE' OR (bool_or(i.status='PROCESSING') AND bool_and(
                    i.status='MATCH_READY' OR (i.status='PROCESSING' AND EXISTS (
                        SELECT 1 FROM nlp.nlp_processing_job j
                        WHERE j.intent_id=i.intent_id AND j.job_type='EMBED'
                          AND j.status IN ('PENDING','RUNNING','FAILED'))))))
            FROM nlp.venture_intent_set s
            JOIN core.venture v ON v.venture_pk=s.venture_pk
            LEFT JOIN nlp.nlp_intent i ON i.venture_intent_set_pk=s.venture_intent_set_pk
                AND ((i.intent_id=@offer_id AND i.intent_type='OFFER') OR (i.intent_id=@want_id AND i.intent_type='WANT'))
            WHERE s.intent_set_id=@intent_set_id AND s.owner_member_id=@member_id AND v.venture_id=@venture_id
              AND s.status IN ('PROCESSING', 'ACTIVE')
              AND NOT EXISTS (SELECT 1 FROM nlp.venture_intent_set newer
                              WHERE newer.venture_pk=s.venture_pk AND newer.intent_version>s.intent_version
                                AND newer.status IN ('ACTIVE','PROCESSING'))
              AND s.raw_text=@raw_text AND s.tag_fingerprint=@tag_fingerprint
              AND s.previewed_at=@previewed_at AND s.valid_until=@valid_until
              AND s.structured_intent_json=@structured_intent_json
            GROUP BY s.status
            """);
        Add(replay, "intent_set_id", request.IntentSetId);
        Add(replay, "member_id", memberId);
        Add(replay, "venture_id", request.VentureId);
        Add(replay, "offer_id", request.OfferIntentId);
        Add(replay, "want_id", request.WantIntentId);
        Add(replay, "raw_text", $"OFFER: {request.OfferText}\nWANT: {request.WantText}");
        Add(replay, "tag_fingerprint", request.TagFingerprint!);
        replay.Parameters.AddWithValue("previewed_at", request.PreviewedAt!.Value);
        replay.Parameters.AddWithValue("valid_until", request.ExpiresAt);
        replay.Parameters.Add("structured_intent_json", NpgsqlDbType.Jsonb).Value = request.StructuredIntent.GetRawText();
        return await replay.ExecuteScalarAsync(ct) is bool replayed
            ? replayed : throw new DomainConflictException("VENTURE_INTENT_SET_CONFLICT");
    }

    private async Task CheckTagChangeAsync(string memberId, string tagFingerprint, CancellationToken ct)
    {
        // Check the same window as the SCI state trigger before handing a revision to the worker.
        await using var command = CreateTransactionCommand("""
            SELECT EXISTS (
                SELECT 1 FROM social.sci_member_state state
                JOIN nlp.venture_intent_set previous ON previous.venture_intent_set_pk=state.primary_intent_set_pk
                WHERE state.owner_member_id=@member_id
                  AND state.primary_context_changed_at>CURRENT_TIMESTAMP-interval '24 hours'
                  AND previous.tag_fingerprint IS DISTINCT FROM CAST(@tag_fingerprint AS char(64)))
            """);
        Add(command, "member_id", memberId);
        Add(command, "tag_fingerprint", tagFingerprint);
        if (await command.ExecuteScalarAsync(ct) is true)
            throw new DomainConflictException("RESOURCE_STATE_CONFLICT");
    }

    public async Task BindIntentAsync(string memberId, string intentSetId, string intentId, CancellationToken ct)
    {
        await using var command = CreateTransactionCommand("""
            UPDATE nlp.nlp_intent i SET venture_intent_set_pk=s.venture_intent_set_pk
            FROM nlp.venture_intent_set s
            WHERE s.intent_set_id=@intent_set_id AND s.owner_member_id=@member_id
              AND i.intent_id=@intent_id AND i.member_id=@member_id
              AND i.context_id=(SELECT venture_id FROM core.venture WHERE venture_pk=s.venture_pk)
              AND (i.venture_intent_set_pk IS NULL OR i.venture_intent_set_pk=s.venture_intent_set_pk
                   OR EXISTS (SELECT 1 FROM nlp.venture_intent_set previous
                              WHERE previous.venture_intent_set_pk=i.venture_intent_set_pk
                                AND previous.venture_pk=s.venture_pk AND previous.owner_member_id=s.owner_member_id
                                AND previous.intent_version<s.intent_version))
            """);
        Add(command, "intent_set_id", intentSetId);
        Add(command, "member_id", memberId);
        Add(command, "intent_id", intentId);
        if (await command.ExecuteNonQueryAsync(ct) != 1)
            throw new DomainConflictException("VENTURE_INTENT_BIND_FAILED");

        // Binding advances the trigger-managed row version used by inline embedding.
        var intent = db.Intents.Local.Single(i => i.IntentId == intentId);
        await db.Entry(intent).ReloadAsync(ct);
    }

    private NpgsqlCommand CreateTransactionCommand(string sql) => new(sql,
        (NpgsqlConnection)db.Database.GetDbConnection(), (NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction());

    public async Task<PrimaryIntentHistoryPage> ListHistoryAsync(string memberId, string? cursor, int limit, CancellationToken ct)
    {
        var (afterUpdatedAt, afterId) = DecodeCursor(cursor);
        await using var command = dataSource.CreateCommand("""
            SELECT intent.intent_set_id, venture.venture_id, intent.intent_version, intent.status,
                   intent.tag_fingerprint, intent.previewed_at, intent.created_at, intent.updated_at
            FROM nlp.venture_intent_set intent
            JOIN core.venture venture ON venture.venture_pk=intent.venture_pk
            WHERE intent.owner_member_id=@member_id
              AND (@after_updated_at IS NULL OR (intent.updated_at,intent.intent_set_id)<(@after_updated_at,@after_id))
            ORDER BY intent.updated_at DESC, intent.intent_set_id DESC
            LIMIT @take
            """);
        Add(command, "member_id", memberId);
        command.Parameters.Add("after_updated_at", NpgsqlDbType.TimestampTz).Value = afterUpdatedAt is null ? DBNull.Value : afterUpdatedAt.Value;
        command.Parameters.Add("after_id", NpgsqlDbType.Varchar).Value = afterId is null ? DBNull.Value : afterId;
        command.Parameters.AddWithValue("take", limit + 1);
        var rows = new List<PrimaryIntentHistoryItem>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3),
            reader.IsDBNull(4)?null:reader.GetString(4), reader.IsDBNull(5)?null:reader.GetFieldValue<DateTimeOffset>(5),
            reader.GetFieldValue<DateTimeOffset>(6), reader.GetFieldValue<DateTimeOffset>(7)));
        var page = rows.Take(limit).ToArray();
        return new(page, rows.Count > limit ? EncodeCursor(page[^1].UpdatedAt, page[^1].IntentSetId) : null);
    }

    private static string EncodeCursor(DateTimeOffset updatedAt, string intentSetId) =>
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{updatedAt.UtcTicks}\n{intentSetId}"));
    private static (DateTimeOffset? UpdatedAt, string? IntentSetId) DecodeCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return (null, null);
        try
        {
            var parts = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(cursor)).Split('\n');
            if (parts.Length != 2 || !long.TryParse(parts[0], out var ticks) || ticks <= 0 || string.IsNullOrWhiteSpace(parts[1]) || parts[1].Length > 64)
                throw new FormatException();
            return (new DateTimeOffset(ticks, TimeSpan.Zero), parts[1]);
        }
        catch (FormatException) { throw new ArgumentException("PRIMARY_INTENT_HISTORY_CURSOR_INVALID"); }
    }

    private static void Add(NpgsqlCommand command, string name, string value) =>
        command.Parameters.Add(name, NpgsqlDbType.Varchar).Value = value;
}
