using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Olga.Nlp.Application;

namespace Olga.Nlp.Infrastructure;

public sealed class EmbeddingJobProcessor(
    NlpDbContext db,
    IEmbeddingProvider provider,
    IIntentRepository repository)
{
    public async Task ProcessAsync(NlpProcessingJobRow job, CancellationToken ct)
    {
        try
        {
            var intent = await db.Intents.AsNoTracking().SingleOrDefaultAsync(x => x.IntentId == job.IntentId, ct);
            var embedding = intent is not null && intent.Status == "PROCESSING"
                ? await provider.EmbedAsync(intent.NormalizedText, ct)
                : null;
            await FinishAsync(job, async current =>
            {
                if (intent is not null && embedding is not null)
                    await repository.MarkReadyAsync(
                        intent.IntentId,
                        intent.NormalizedText,
                        intent.NormalizedHash,
                        embedding,
                        provider.ModelVersion,
                        intent.PreprocessingVersion,
                        ct);
                current.Status = "SUCCEEDED";
                current.ErrorCode = null;
            }, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await FinishAsync(job, current =>
            {
                current.AttemptCount++;
                current.Status = current.AttemptCount >= 5 ? "DEAD" : "FAILED";
                current.AvailableAt = DateTimeOffset.UtcNow.AddSeconds(Math.Min(300, Math.Pow(2, current.AttemptCount) * 5));
                current.ErrorCode = exception is ArgumentException ? "EMBEDDING_INPUT_INVALID" : "EMBEDDING_PROVIDER_FAILED";
                return Task.CompletedTask;
            }, ct);
        }
    }

    private async Task FinishAsync(NlpProcessingJobRow lease, Func<NlpProcessingJobRow, Task> update, CancellationToken ct)
    {
        async Task SaveAsync(NlpProcessingJobRow current)
        {
            await update(current);
            current.LockedUntil = null;
            current.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        if (!db.Database.IsRelational())
        {
            await SaveAsync(lease);
            return;
        }

        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            // A reclaimed job belongs to its new lease. Lock the row and check ownership
            // before writing the embedding, outbox events or the final job status.
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            // Take the same lock as a venture save before locking its job row. Saves can
            // then replace a running lease without deadlocking with a completing worker.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT pg_advisory_xact_lock(hashtextextended(member_id, 0))
                FROM nlp.nlp_intent WHERE intent_id={lease.IntentId}
                """, ct);
            var matches = await db.ProcessingJobs.FromSqlInterpolated($"""
                SELECT * FROM nlp.nlp_processing_job
                WHERE job_id = {lease.JobId} AND status = 'RUNNING'
                  AND row_version = {lease.RowVersion} AND locked_until = {lease.LockedUntil}
                FOR UPDATE
                """).ToListAsync(ct);
            var current = matches.SingleOrDefault();
            if (current is null) return;

            await SaveAsync(current);
            await transaction.CommitAsync(ct);
            lease.Status = current.Status;
            lease.AttemptCount = current.AttemptCount;
            lease.ErrorCode = current.ErrorCode;
        });
    }
}
