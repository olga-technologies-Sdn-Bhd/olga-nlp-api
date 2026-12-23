using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Npgsql;
using NpgsqlTypes;

namespace Olga.Nlp.Worker;

public sealed class SciScoringWorker(NpgsqlDataSource dataSource, ILogger<SciScoringWorker> logger) : BackgroundService
{
    private const int BatchSize = 200;
    private const int MaxAttempts = 5;
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FailureDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ConfigurationHealthCheckInterval = TimeSpan.FromMinutes(5);
    private DateTimeOffset _nextConfigurationHealthCheckAt = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await LogBlockedQueueAsync(stoppingToken);
                var job = await TryLeaseAsync(stoppingToken);
                if (job is null)
                {
                    await Task.Delay(IdleDelay, stoppingToken);
                    continue;
                }
                await ProcessAsync(job, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                logger.LogError(exception, "SCI v2 scoring cycle failed");
                await Task.Delay(FailureDelay, stoppingToken);
            }
        }
    }

    private async Task<SciJob?> TryLeaseAsync(CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using var command = new NpgsqlCommand("""
            WITH next_job AS (
                SELECT j.sci_scoring_job_pk
                FROM nlp.sci_scoring_job j
                WHERE j.status IN ('PENDING','FAILED','RUNNING')
                  AND j.available_at <= CURRENT_TIMESTAMP
                  AND NOT EXISTS (
                      SELECT 1 FROM nlp.sci_scoring_job earlier
                      WHERE earlier.owner_member_id=j.owner_member_id
                        AND earlier.projection_version=j.projection_version
                        AND earlier.sci_scoring_job_pk < j.sci_scoring_job_pk
                        AND earlier.status IN ('PENDING','FAILED','RUNNING')
                  )
                  AND (j.locked_until IS NULL OR j.locked_until < CURRENT_TIMESTAMP)
                  AND EXISTS (
                      SELECT 1 FROM nlp.sci_scoring_config c
                      WHERE c.scoring_config_id='SCI_GLOBAL_V2' AND c.status='ACTIVE'
                        AND c.effective_from <= CURRENT_TIMESTAMP
                        AND (c.effective_to IS NULL OR c.effective_to > CURRENT_TIMESTAMP)
                  )
                ORDER BY j.available_at, j.sci_scoring_job_pk
                LIMIT 1 FOR UPDATE SKIP LOCKED
            )
            UPDATE nlp.sci_scoring_job j
               SET status='RUNNING', lease_id=gen_random_uuid(), locked_until=clock_timestamp() + interval '2 minutes',
                   -- A legacy worker may have committed link scores before its first
                   -- checkpoint. Keep interrupted legacy jobs on their original path.
                   scored_count=CASE WHEN j.status='PENDING' AND j.processed_count=0 AND j.attempt_count=0
                                     THEN 0 ELSE j.scored_count END,
                   attempt_count=attempt_count + 1, error_code=NULL, updated_at=CURRENT_TIMESTAMP
              FROM next_job n
             WHERE j.sci_scoring_job_pk=n.sci_scoring_job_pk
            RETURNING j.job_id, j.owner_member_id, j.venture_pk, j.after_link_pk, j.lease_id, j.attempt_count, j.scored_count IS NULL
            """, connection, transaction);
        SciJob? result = null;
        await using (var reader = await command.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct)) result = new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetGuid(4), reader.GetInt32(5), reader.GetBoolean(6));
        await transaction.CommitAsync(ct);
        return result;
    }

    private async Task LogBlockedQueueAsync(CancellationToken ct)
    {
        var checkedAt = DateTimeOffset.UtcNow;
        if (checkedAt < _nextConfigurationHealthCheckAt) return;
        _nextConfigurationHealthCheckAt = checkedAt.Add(ConfigurationHealthCheckInterval);

        await using var command = dataSource.CreateCommand("""
            SELECT EXISTS (
                       SELECT 1 FROM nlp.sci_scoring_job
                       WHERE status IN ('PENDING','FAILED','RUNNING') AND available_at <= CURRENT_TIMESTAMP
                         AND (locked_until IS NULL OR locked_until < CURRENT_TIMESTAMP)),
                   EXISTS (
                       SELECT 1 FROM nlp.sci_scoring_config
                       WHERE scoring_config_id='SCI_GLOBAL_V2' AND status='ACTIVE'
                         AND effective_from <= CURRENT_TIMESTAMP
                         AND (effective_to IS NULL OR effective_to > CURRENT_TIMESTAMP)),
                   overdue, stalled, membership_mismatches FROM nlp.sci_publication_health
            """);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return;
        if (reader.GetInt64(4) > 0)
            logger.LogWarning("SCI membership mismatch in {MismatchCount} contact or summary rows", reader.GetInt64(4));
        if (reader.GetInt32(2) > 0 || reader.GetInt32(3) > 0)
            logger.LogWarning("SCI publication overdue: {Overdue} jobs, {Stalled} stalled projections", reader.GetInt32(2), reader.GetInt32(3));
        if (reader.GetBoolean(0) && !reader.GetBoolean(1))
            logger.LogError("SCI scoring queue is blocked: approved SCI_GLOBAL_V2 is not active");
    }

    private async Task ProcessAsync(SciJob job, CancellationToken ct)
    {
        var failedCandidates = 0;
        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            await using var current = new NpgsqlCommand(
                "SELECT nlp.lock_sci_job_inputs(@job_id, @lease_id)", connection, transaction);
            BindLease(current, job);
            if (await current.ExecuteScalarAsync(ct) is not true)
            {
                await RecordFailureAsync(job, "SCI_PROJECTION_SUPERSEDED", 0, true, connection, transaction, ct);
                await transaction.CommitAsync(ct);
                return;
            }

            var heartbeat = System.Diagnostics.Stopwatch.StartNew();
            var config = await ReadConfigurationAsync(connection, transaction, ct);
            var candidates = await ReadCandidatesAsync(connection, transaction, job, ct);
            var skipped = new List<long>();
            var scoredLinks = new List<long>(candidates.Count);
            foreach (var candidate in candidates)
            {
                if (heartbeat.Elapsed >= TimeSpan.FromMinutes(1))
                {
                    // The page holds the job row lock. Extend the deadline only for its live token.
                    current.CommandText = """
                        UPDATE nlp.sci_scoring_job SET locked_until=clock_timestamp() + interval '2 minutes'
                        WHERE job_id=@job_id AND status='RUNNING' AND lease_id=@lease_id
                          AND locked_until > clock_timestamp()
                        """;
                    if (await current.ExecuteNonQueryAsync(ct) != 1)
                        throw new InvalidOperationException("SCI_LEASE_LOST");
                    heartbeat.Restart();
                }
                if (candidate.ForwardDistance is null)
                {
                    skipped.Add(candidate.ContactLinkPk);
                    continue;
                }
                failedCandidates = 1;
                var forward = NormalizeSimilarity(candidate.ForwardDistance.Value, config.CosineFloor, config.CosineSpan);
                var reverse = candidate.ReverseDistance is null ? (double?)null : NormalizeSimilarity(candidate.ReverseDistance.Value, config.CosineFloor, config.CosineSpan);
                var semantic = reverse is null ? forward : Math.Max(forward, reverse.Value);
                var complementarity = reverse is null ? forward : (forward + reverse.Value) / 2d;
                var recency = Recency(candidate, config, DateTimeOffset.UtcNow);
                await ApplyAsync(connection, transaction, job, candidate, config, semantic, complementarity, recency, ct);
                scoredLinks.Add(candidate.ContactLinkPk);
                failedCandidates = 0;
            }

            // Scores, history, link events, counts and cursor either all commit or all retry.
            var lastLink = candidates.Count == 0 ? job.AfterLinkPk : candidates[^1].ContactLinkPk;
            await SavePageAsync(connection, transaction, job, lastLink, candidates.Count, skipped, scoredLinks, config, ct);
            await transaction.CommitAsync(ct);
            logger.LogInformation("SCI page committed for {JobId}: {Scored} scored, {Skipped} skipped, cursor {Cursor}",
                job.JobId, candidates.Count - skipped.Count, skipped.Count, lastLink);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            await using var connection = await dataSource.OpenConnectionAsync(ct);
            var dead = job.AttemptCount >= MaxAttempts;
            if (await RecordFailureAsync(job, ErrorCode(exception), failedCandidates, dead, connection, null, ct))
            {
                if (dead) logger.LogError(exception, "SCI scoring retries exhausted for {JobId}", job.JobId);
                else logger.LogWarning(exception, "SCI v2 job {JobId} failed on attempt {AttemptCount}", job.JobId, job.AttemptCount);
            }
        }
    }

    private static async Task<SciConfiguration> ReadConfigurationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT scoring_config_id, scorer_version, cosine_floor, cosine_span,
                   recency_full_days, recency_decay_days, estimated_recency
            FROM nlp.sci_scoring_config
            WHERE scoring_config_id='SCI_GLOBAL_V2' AND status='ACTIVE'
              AND effective_from <= CURRENT_TIMESTAMP AND (effective_to IS NULL OR effective_to > CURRENT_TIMESTAMP)
            LIMIT 1
            """, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("SCI_V2_ACTIVE_CONFIGURATION_MISSING");
        return new(reader.GetString(0), reader.GetString(1), Double(reader, 2), Double(reader, 3),
            reader.GetInt16(4), reader.GetInt16(5), Double(reader, 6));
    }

    private static async Task<List<SciCandidate>> ReadCandidatesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        SciJob job, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT * FROM nlp.get_sci_v2_scoring_candidates(@owner_member_id,@after_link_pk,@max_rows)", connection, transaction);
        Add(command, "owner_member_id", job.OwnerMemberId);
        command.Parameters.AddWithValue("after_link_pk", job.AfterLinkPk);
        command.Parameters.AddWithValue("max_rows", BatchSize);
        var rows = new List<SciCandidate>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            rows.Add(new(
                reader.GetInt64(0), reader.GetString(1), NullableString(reader, 2), reader.GetString(3),
                reader.GetInt64(4), reader.GetInt64(5), reader.IsDBNull(6) ? null : reader.GetInt64(6),
                reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetDouble(9), reader.IsDBNull(10) ? null : reader.GetDouble(10),
                reader.GetBoolean(11), reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12),
                reader.GetString(13), reader.GetString(14)));
        return rows;
    }

    private static async Task ApplyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        SciJob job, SciCandidate candidate, SciConfiguration config, double semantic, double complementarity, double recency, CancellationToken ct)
    {
        var stableKey = $"{job.JobId}:{candidate.ContactLinkPk}";
        var explanation = JsonSerializer.Serialize(new
        {
            algorithm = "SCI_V2",
            lifecycle = candidate.LifecycleState,
            semantic_component = semantic,
            complementarity_component = complementarity,
            recency_component = recency,
            estimated = candidate.IsEstimated
        });
        await using var command = new NpgsqlCommand("""
            WITH current_job AS MATERIALIZED (
                SELECT @contact_link_pk AS contact_link_pk
                WHERE nlp.is_current_sci_scoring_job(@cause_event_id,@owner_intent_set_pk,true)
            )
            SELECT score.* FROM current_job
            CROSS JOIN LATERAL nlp.apply_sci_link_score_v2(
              @score_run_id,current_job.contact_link_pk,@venture_pk,@owner_intent_set_pk,@contact_intent_set_pk,
              @scoring_config_id,@semantic_component,@complementarity_component,@recency_component,
              @is_estimated,@explanation_json,@model_version,@preprocessing_version,@scorer_version,
              @cause_event_id,@scored_at,@legacy_publication) score
            """, connection, transaction);
        // Only a partially processed pre-upgrade job still publishes link by link.
        // New jobs stage history until Core commits the entire projection.
        command.Parameters.AddWithValue("legacy_publication", job.LegacyPublication);
        Add(command, "score_run_id", StableId("run", stableKey));
        command.Parameters.AddWithValue("contact_link_pk", candidate.ContactLinkPk);
        command.Parameters.AddWithValue("venture_pk", candidate.OwnerVenturePk);
        command.Parameters.AddWithValue("owner_intent_set_pk", candidate.OwnerIntentSetPk);
        command.Parameters.Add("contact_intent_set_pk", NpgsqlDbType.Bigint).Value = candidate.ContactIntentSetPk is null ? DBNull.Value : candidate.ContactIntentSetPk.Value;
        Add(command, "scoring_config_id", config.Id);
        command.Parameters.Add("semantic_component", NpgsqlDbType.Numeric).Value = (decimal)semantic;
        command.Parameters.Add("complementarity_component", NpgsqlDbType.Numeric).Value = (decimal)complementarity;
        command.Parameters.Add("recency_component", NpgsqlDbType.Numeric).Value = (decimal)recency;
        command.Parameters.AddWithValue("is_estimated", candidate.IsEstimated);
        command.Parameters.Add("explanation_json", NpgsqlDbType.Jsonb).Value = explanation;
        Add(command, "model_version", candidate.ModelVersion);
        Add(command, "preprocessing_version", candidate.PreprocessingVersion);
        Add(command, "scorer_version", config.ScorerVersion);
        Add(command, "cause_event_id", job.JobId);
        command.Parameters.AddWithValue("scored_at", DateTimeOffset.UtcNow);
        if (await command.ExecuteScalarAsync(ct) is null)
            throw new InvalidOperationException("SCI_INPUTS_CHANGED");
    }

    private static void BindLease(NpgsqlCommand command, SciJob job)
    {
        Add(command, "job_id", job.JobId);
        command.Parameters.AddWithValue("lease_id", job.LeaseId);
    }

    private static async Task<bool> RecordFailureAsync(SciJob job, string error, int failedCandidates, bool dead,
        NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE nlp.sci_scoring_job
            SET status=@status, lease_id=NULL, locked_until=NULL, error_code=@error_code,
                failed_count=@failed, available_at=clock_timestamp() + @delay, updated_at=CURRENT_TIMESTAMP
            WHERE job_id=@job_id AND status='RUNNING' AND lease_id=@lease_id
            """, connection, transaction);
        BindLease(command, job);
        Add(command, "status", dead ? "DEAD" : "FAILED");
        Add(command, "error_code", error);
        command.Parameters.AddWithValue("failed", failedCandidates);
        command.Parameters.AddWithValue("delay", TimeSpan.FromSeconds(Math.Min(300, 10 * Math.Pow(2, job.AttemptCount - 1))));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    private static async Task SavePageAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        SciJob job, long lastLink, int visited, List<long> skipped, List<long> scoredLinks, SciConfiguration config, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            WITH saved AS (
                UPDATE nlp.sci_scoring_job SET status=@status, after_link_pk=@after_link_pk,
                    processed_count=processed_count + @visited, scored_count=scored_count + @scored,
                    skipped_count=skipped_count + @skipped, failed_count=0,
                    skipped_links=array_cat(skipped_links, @skipped_links),
                    scored_links=CASE WHEN scored_count IS NULL THEN scored_links
                                      ELSE array_cat(scored_links, @scored_links) END,
                    attempt_count=0, lease_id=NULL, locked_until=NULL,
                    available_at=CURRENT_TIMESTAMP, updated_at=CURRENT_TIMESTAMP
                WHERE job_id=@job_id AND status='RUNNING' AND lease_id=@lease_id
                  AND locked_until > clock_timestamp() AND after_link_pk=@previous
                RETURNING job_id,owner_member_id,venture_pk,processed_count,status
            ), emitted AS (
                INSERT INTO ops.outbox_event(outbox_event_id,aggregate_type,aggregate_id,event_type,payload_json)
                SELECT 'sci_done_'||substr(md5(job_id),1,32),'SCI_MEMBER',owner_member_id,'SciScoringCompleted.v1',
                    jsonb_build_object('job_id',job_id,'owner_member_id',owner_member_id,'venture_pk',venture_pk,
                        'processed_count',processed_count,'scorer_version',@scorer_version,'scoring_config_id',@scoring_config_id)
                FROM saved WHERE status='SUCCEEDED'
            )
            SELECT count(*) FROM saved
            """, connection, transaction);
        BindLease(command, job);
        Add(command, "status", visited == BatchSize ? "PENDING" : "SUCCEEDED");
        command.Parameters.AddWithValue("previous", job.AfterLinkPk);
        command.Parameters.AddWithValue("after_link_pk", lastLink);
        command.Parameters.AddWithValue("visited", visited);
        command.Parameters.AddWithValue("scored", scoredLinks.Count);
        command.Parameters.AddWithValue("scored_links", NpgsqlDbType.Array | NpgsqlDbType.Bigint, scoredLinks.ToArray());
        command.Parameters.AddWithValue("skipped", skipped.Count);
        command.Parameters.AddWithValue("skipped_links", NpgsqlDbType.Array | NpgsqlDbType.Bigint, skipped.ToArray());
        Add(command, "scorer_version", config.ScorerVersion);
        Add(command, "scoring_config_id", config.Id);
        if (await command.ExecuteScalarAsync(ct) is not 1L)
            throw new InvalidOperationException("SCI_LEASE_LOST");
    }

    private static double NormalizeSimilarity(double cosineDistance, double floor, double span) =>
        Math.Clamp(((1d - cosineDistance) - floor) / span, 0d, 1d);

    private static double Recency(SciCandidate candidate, SciConfiguration config, DateTimeOffset now)
    {
        if (candidate.IsEstimated) return config.EstimatedRecency;
        if (candidate.ContactIntentUpdatedAt is null) return 0d;
        var age = Math.Max(0d, (now - candidate.ContactIntentUpdatedAt.Value).TotalDays);
        if (age <= config.RecencyFullDays) return 1d;
        if (age >= config.RecencyDecayDays) return 0d;
        return 1d - ((age - config.RecencyFullDays) / (config.RecencyDecayDays - config.RecencyFullDays));
    }

    private static string StableId(string prefix, string value) =>
        $"{prefix}_{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..32]}";

    private static string ErrorCode(Exception exception)
    {
        var value = exception switch
        {
            PostgresException { SqlState: "P0271" } => "SCI_OWNER_INPUTS_MISSING",
            PostgresException { SqlState: "P0272" } => "SCI_CONFIG_CHANGED",
            PostgresException { SqlState: "P0273" } => "SCI_LEASE_LOST",
            PostgresException postgres => $"PG_{postgres.SqlState}",
            _ => exception.Message.Replace(' ', '_')
        };
        return string.IsNullOrWhiteSpace(value) ? "SCI_SCORING_FAILED" : value[..Math.Min(64, value.Length)];
    }

    private static double Double(NpgsqlDataReader reader, int ordinal) => Convert.ToDouble(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    private static string? NullableString(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    private static void Add(NpgsqlCommand command, string name, string? value) => command.Parameters.Add(name, NpgsqlDbType.Varchar).Value = value is null ? DBNull.Value : value;

    private sealed record SciJob(string JobId, string OwnerMemberId, long VenturePk, long AfterLinkPk, Guid LeaseId, int AttemptCount, bool LegacyPublication);
    private sealed record SciConfiguration(string Id, string ScorerVersion, double CosineFloor, double CosineSpan, short RecencyFullDays, short RecencyDecayDays, double EstimatedRecency);
    private sealed record SciCandidate(
        long ContactLinkPk, string LinkId, string? ContactMemberId, string LifecycleState,
        long OwnerVenturePk, long OwnerIntentSetPk, long? ContactIntentSetPk,
        string OwnerStructuredIntentJson, string? ContactStructuredIntentJson,
        double? ForwardDistance, double? ReverseDistance, bool IsEstimated,
        DateTimeOffset? ContactIntentUpdatedAt, string ModelVersion, string PreprocessingVersion);
}
