using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Olga.Nlp.Application;
using Olga.Nlp.Infrastructure;
using Olga.Nlp.Worker;
using Pgvector.EntityFrameworkCore;

var builder = Host.CreateApplicationBuilder(args);
var connection = builder.Configuration.GetConnectionString("PostgreSql")
    ?? throw new InvalidOperationException("ConnectionStrings:PostgreSql is required for the worker.");
var connectionBuilder = new NpgsqlConnectionStringBuilder(connection)
{
    Pooling = true,
    MaxPoolSize = builder.Configuration.GetValue<int?>("Database:MaxPoolSize") ?? 20,
    CommandTimeout = 60,
    SslMode = SslMode.VerifyFull
};
builder.Services.AddSingleton<NpgsqlDataSource>(_ =>
{
    var dataSourceBuilder = new NpgsqlDataSourceBuilder(connectionBuilder.ConnectionString);
    dataSourceBuilder.UseVector();
    return dataSourceBuilder.Build();
});
builder.Services.AddSingleton<PostgresTransactionGuardInterceptor>();
builder.Services.AddDbContext<NlpDbContext>((services, options) => options
    .AddInterceptors(services.GetRequiredService<PostgresTransactionGuardInterceptor>())
    .UseNpgsql(services.GetRequiredService<NpgsqlDataSource>(),
        postgres => postgres.UseVector().CommandTimeout(60).EnableRetryOnFailure(3, TimeSpan.FromSeconds(5), null)));
builder.Services.AddSingleton(AzureEmbeddingOptions.Create(
    builder.Configuration["AzureOpenAI:Endpoint"],
    builder.Configuration["AzureOpenAI:DeploymentName"],
    builder.Configuration["AzureOpenAI:ModelVersion"],
    builder.Configuration["AzureOpenAI:ManagedIdentityClientId"] ?? builder.Configuration["AZURE_CLIENT_ID"],
    builder.Configuration["AzureOpenAI:TimeoutSeconds"],
    builder.Configuration["AzureOpenAI:MaxRetries"]));
builder.Services.AddSingleton<IEmbeddingProvider, AzureEmbeddingProvider>();
builder.Services.AddScoped<IIntentRepository, IntentRepository>();
builder.Services.AddScoped<EmbeddingJobProcessor>();
builder.Services.AddHostedService<AzureEmbeddingModelValidator>();
builder.Services.AddHostedService<EmbeddingJobWorker>();
builder.Services.AddHostedService<MemberGeneralProfileEmbeddingWorker>();
builder.Services.AddHostedService<SciScoringWorker>();
await builder.Build().RunAsync();

public sealed class EmbeddingJobWorker(IServiceScopeFactory scopes, ILogger<EmbeddingJobWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var processed = await ProcessNextAsync(stoppingToken);
                if (!processed) await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
            catch (RetryLimitExceededException)
            {
                logger.LogWarning("PostgreSQL worker cycle failed after bounded transient retries");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (NpgsqlException exception) when (exception.IsTransient)
            {
                logger.LogWarning("PostgreSQL worker cycle failed with transient SQL state {SqlState}", (exception as PostgresException)?.SqlState);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NlpDbContext>();
        var processor = scope.ServiceProvider.GetRequiredService<EmbeddingJobProcessor>();
        var job = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var leaseTransaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            // Row locks are transaction-local so PgBouncer transaction pooling cannot leak worker state.
            var leased = await db.ProcessingJobs.FromSqlRaw("""
                SELECT * FROM nlp.nlp_processing_job
                WHERE (status IN ('PENDING', 'FAILED') AND available_at <= CURRENT_TIMESTAMP
                       AND (locked_until IS NULL OR locked_until <= CURRENT_TIMESTAMP))
                   OR (status = 'RUNNING' AND (locked_until IS NULL OR locked_until <= CURRENT_TIMESTAMP))
                ORDER BY available_at, job_id
                LIMIT 1
                FOR UPDATE SKIP LOCKED
                """).ToListAsync(ct);

            var next = leased.SingleOrDefault();
            if (next is not null)
            {
                var leaseTime = DateTimeOffset.UtcNow;
                next.Status = "RUNNING";
                next.LockedUntil = leaseTime.AddMinutes(2);
                next.UpdatedAt = leaseTime;
                await db.SaveChangesAsync(ct);
            }
            await leaseTransaction.CommitAsync(ct);
            return next;
        });

        if (job is null) return false;
        await processor.ProcessAsync(job, ct);
        if (job.Status is "FAILED" or "DEAD")
            logger.LogWarning("Embedding job {JobId} failed with {ErrorCode} on attempt {AttemptCount}", job.JobId, job.ErrorCode, job.AttemptCount);
        return true;
    }
}
