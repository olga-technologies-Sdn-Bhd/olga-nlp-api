using Microsoft.EntityFrameworkCore;
using Olga.Nlp.Application;
using Olga.Nlp.Contracts;
using Olga.Nlp.Infrastructure;
using Pgvector.EntityFrameworkCore;

namespace Olga.Nlp.IntegrationTests;

public sealed class MatchingIntegrationTests
{
    [Fact]
    public void PostgreSql_model_uses_source_of_truth_storage_types()
    {
        var options = new DbContextOptionsBuilder<NlpDbContext>()
            .UseNpgsql("Host=localhost;Database=olga_model_check;Username=model_check", postgres => postgres.UseVector())
            .Options;
        using var db = new NlpDbContext(options);
        var intent = db.Model.FindEntityType(typeof(NlpIntentRow))!;
        var embedding = db.Model.FindEntityType(typeof(NlpEmbeddingRow))!;
        var result = db.Model.FindEntityType(typeof(NlpMatchResultRow))!;

        Assert.Equal("nlp_intent", intent.GetTableName());
        Assert.Equal(4000, intent.FindProperty(nameof(NlpIntentRow.OriginalText))!.GetMaxLength());
        Assert.Equal("timestamp with time zone", intent.FindProperty(nameof(NlpIntentRow.ExpiresAt))!.GetColumnType());
        Assert.Equal("boolean", intent.FindProperty(nameof(NlpIntentRow.ContainsPii))!.GetColumnType());
        Assert.Equal(typeof(long), intent.FindProperty(nameof(NlpIntentRow.RowVersion))!.ClrType);
        Assert.True(intent.FindProperty(nameof(NlpIntentRow.RowVersion))!.IsConcurrencyToken);
        Assert.Equal("vector(1536)", embedding.FindProperty(nameof(NlpEmbeddingRow.Embedding))!.GetColumnType());
        Assert.Equal(8, result.FindProperty(nameof(NlpMatchResultRow.FinalScore))!.GetPrecision());
        Assert.Equal(7, result.FindProperty(nameof(NlpMatchResultRow.FinalScore))!.GetScale());
        Assert.Equal("jsonb", result.FindProperty(nameof(NlpMatchResultRow.ReasonCodes))!.GetColumnType());
        Assert.Equal("jsonb", db.Model.FindEntityType(typeof(NlpMatchRequestRow))!.FindProperty(nameof(NlpMatchRequestRow.RequestOptionsJson))!.GetColumnType());
        Assert.Equal("jsonb", db.Model.FindEntityType(typeof(OutboxEventRow))!.FindProperty(nameof(OutboxEventRow.PayloadJson))!.GetColumnType());
        Assert.Null(db.Model.FindEntityType(typeof(NlpMatchRequestRow))!.FindProperty(nameof(NlpMatchRequestRow.ErrorCode)));
        Assert.True(db.Model.FindEntityType(typeof(NlpModelVersionRow))!.FindProperty(nameof(NlpModelVersionRow.RowVersion))!.IsConcurrencyToken);
        Assert.True(db.Model.FindEntityType(typeof(NlpRankingConfigRow))!.FindProperty(nameof(NlpRankingConfigRow.RowVersion))!.IsConcurrencyToken);
    }

    [Fact]
    public async Task Search_reuses_stored_embeddings_and_excludes_blocked_member()
    {
        var options = new DbContextOptionsBuilder<NlpDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new NlpDbContext(options);
        var normalizer = new TextNormalizer(new PiiChecker());
        var provider = new FakeEmbeddingProvider();
        var intentRepository = new IntentRepository(db);
        var intentService = new IntentService(intentRepository, normalizer, new InlineIntentProcessingDispatcher(provider, intentRepository));
        var expiry = DateTimeOffset.UtcNow.AddDays(10);
        db.RankingConfigs.Add(new() { RankingVersion = "ranking-test", SemanticWeight = .4m, CategoryWeight = .25m, IndustryWeight = .15m, GeographyWeight = .1m, FreshnessWeight = .1m, Threshold = .35m, ActiveFrom = DateTimeOffset.UtcNow.AddDays(-1) });
        foreach (var member in new[] { "A", "B", "BLOCKED" }) db.MemberEligibility.Add(new() { MemberId = member, ContextId = "event", IsLive = true, IsVisible = true, HasConsent = true });
        db.MemberRelationships.Add(new() { MemberId = "A", OtherMemberId = "BLOCKED", ContextId = "event", IsBlocked = true });
        await db.SaveChangesAsync();
        await Save(intentService, "A", "a-want", "WANT", "Cold-chain pharmaceutical storage for regional healthcare clients", "storage", expiry);
        await Save(intentService, "A", "a-offer", "OFFER", "Healthcare distribution for regional pharmaceutical businesses", "distribution", expiry);
        await Save(intentService, "B", "b-offer", "OFFER", "Temperature controlled healthcare warehouse for pharmaceutical clients", "storage", expiry);
        await Save(intentService, "B", "b-want", "WANT", "Pharmaceutical distributor serving regional healthcare businesses", "distribution", expiry);
        await Save(intentService, "BLOCKED", "blocked-offer", "OFFER", "Cold-chain pharmaceutical storage for regional healthcare clients", "storage", expiry);

        var service = new MatchingService(new CandidateRepository(db), new MatchRequestRepository(db), new MatchResultRepository(db), new RankingConfigRepository(db), normalizer, new ThrowingEmbeddingProvider(), new ReciprocalScorer(), new MatchRanker(new ExplanationGenerator()));
        var result = await service.SearchAsync("A", new MatchSearchRequest("req-1", "a-want", "event", 7), default);
        Assert.Contains(result.Matches, x => x.MemberId == "B");
        Assert.DoesNotContain(result.Matches, x => x.MemberId == "BLOCKED");
        Assert.Equal("fake-embedding-v2", result.ModelVersion);
        Assert.All(result.Matches, x => Assert.True(x.MatchResultId > 0));
        Assert.Equal("COMPLETED", result.Status);
        Assert.Contains(await db.OutboxEvents.ToListAsync(), x => x.EventType == "NlpMatchRequestCompleted.v1" && !x.PayloadJson.Contains("cold-chain", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Legacy_general_intent_can_stop_sharing_but_cannot_extend_without_valid_text()
    {
        var options = new DbContextOptionsBuilder<NlpDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new NlpDbContext(options);
        var provider = new FakeEmbeddingProvider();
        var normalizer = new TextNormalizer(new PiiChecker());
        var repository = new IntentRepository(db);
        var service = new IntentService(repository, normalizer, new InlineIntentProcessingDispatcher(provider, repository));
        var expiry = DateTimeOffset.UtcNow.AddDays(7);
        const string text = "Meet manufacturers";
        var normalized = normalizer.Normalize(text);
        var now = DateTimeOffset.UtcNow;
        db.Intents.Add(new()
        {
            IntentId = "legacy-general", MemberId = "A", ContextId = "GENERAL", IntentType = "WANT",
            OriginalText = text, NormalizedText = normalized.Value, NormalizedHash = normalized.Hash,
            Status = "MATCH_READY", ExpiresAt = expiry, CreatedAt = now, UpdatedAt = now
        });
        await db.SaveChangesAsync();
        var existing = await service.GetAsync("A", "legacy-general", default);
        Assert.NotNull(existing);
        var request = new IntentUpsertRequest("legacy-general", "GENERAL", "WANT", text, expiry.AddDays(1));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => service.SaveAsync("A", request, existing.ETag, default));
        Assert.Equal("WANT_TEXT_LENGTH_INVALID", error.Message);

        var shorter = now.AddMinutes(1);
        await service.SaveAsync("A", request with { ExpiresAt = shorter }, existing.ETag, default);
        var stopped = await service.GetAsync("A", "legacy-general", default);
        Assert.NotNull(stopped);
        Assert.Equal(text, stopped.OriginalText);
        Assert.Equal(shorter, stopped.ExpiresAt);
    }

    [Fact]
    public async Task Requester_lookup_uses_exact_requested_want_and_rejects_offer_id()
    {
        var options = new DbContextOptionsBuilder<NlpDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new NlpDbContext(options);
        var provider = new FakeEmbeddingProvider();
        var repository = new IntentRepository(db);
        var service = new IntentService(repository, new TextNormalizer(new PiiChecker()), new InlineIntentProcessingDispatcher(provider, repository));
        var expiry = DateTimeOffset.UtcNow.AddDays(10);
        await Save(service, "A", "wanted", "WANT", "Cold-chain storage for pharmaceutical products and healthcare clients", "storage", expiry);
        await Save(service, "A", "newer", "WANT", "Website design for small businesses seeking digital marketing", "marketing", expiry);
        await Save(service, "A", "offer", "OFFER", "Distribution services for regional pharmaceutical businesses", "distribution", expiry);

        var candidates = new CandidateRepository(db);
        var selected = await candidates.GetRequesterIntentsAsync("A", "wanted", "event", default);

        Assert.Equal("wanted", selected!.Want!.IntentId);
        Assert.Null(await candidates.GetRequesterIntentsAsync("A", "offer", "event", default));
    }

    [Fact]
    public async Task Match_request_replay_is_idempotent_and_different_input_conflicts()
    {
        var options = new DbContextOptionsBuilder<NlpDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new NlpDbContext(options);
        var execution = new Olga.Nlp.Domain.MatchExecution("same-key", "hash-1", "A", "want", "event", "en", 7, null, Olga.Nlp.Domain.MatchExecutionStatus.Processing);
        var repository = new MatchRequestRepository(db);

        Assert.Equal(Olga.Nlp.Domain.MatchStartDisposition.Started, (await repository.TryStartAsync(execution, default)).Disposition);
        Assert.Equal(Olga.Nlp.Domain.MatchStartDisposition.InProgress, (await repository.TryStartAsync(execution, default)).Disposition);
        Assert.Equal(Olga.Nlp.Domain.MatchStartDisposition.Conflict, (await repository.TryStartAsync(execution with { RequestHash = "hash-2" }, default)).Disposition);
    }

    [Fact]
    public async Task Feedback_is_append_only_and_corrections_reference_previous_feedback()
    {
        var options = new DbContextOptionsBuilder<NlpDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new NlpDbContext(options);
        db.MatchResults.Add(new NlpMatchResultRow
        {
            RequestId = "request", RequesterId = "A", CandidateId = "B", Rank = 1,
            SemanticScore = .8m, ReciprocalScore = .7m, FinalScore = .75m, Label = "STRONG_MATCH",
            ReasonCodes = "[]", ReasonText = "Relevant", ModelVersion = "model",
            PreprocessingVersion = "normalizer", RankingVersion = "ranking", CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        var matchResultId = await db.MatchResults.Select(x => x.MatchResultId).SingleAsync();
        var repository = new FeedbackRepository(db);

        var first = await repository.SaveAsync(matchResultId, "A", "USEFUL", null, null, null, default);
        var correction = await repository.SaveAsync(matchResultId, "A", "NOT_USEFUL", "WRONG_CATEGORY", null, first.FeedbackId, default);

        Assert.Equal(first.FeedbackId, await db.Feedback.Where(x => x.FeedbackId == correction.FeedbackId).Select(x => x.SupersedesFeedbackId).SingleAsync());
        Assert.Equal(2, await db.Feedback.CountAsync());
        Assert.Equal(2, await db.OutboxEvents.CountAsync(x => x.EventType == "NlpFeedbackRecorded.v1"));
        await Assert.ThrowsAsync<Olga.Nlp.Domain.DomainConflictException>(() => repository.SaveAsync(matchResultId, "A", "USEFUL", null, null, null, default));
    }

    [Fact]
    public async Task Evaluation_uses_only_approved_test_samples_and_returns_aggregate_metrics()
    {
        var options = new DbContextOptionsBuilder<NlpDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new NlpDbContext(options);
        db.RankingConfigs.Add(new NlpRankingConfigRow { RankingVersion = "ranking", SemanticWeight = 1m, Threshold = .3m, ActiveFrom = DateTimeOffset.UtcNow.AddDays(-1) });
        db.EvaluationDatasets.Add(new NlpEvaluationDatasetRow { DatasetId = "approved", Name = "QA", Version = "1", SourcePolicy = "De-identified", Status = "APPROVED", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
        db.EvaluationPairs.AddRange(
            new NlpEvaluationPairRow { DatasetId = "approved", RequesterIntentText = "cold-chain storage", CandidateIntentText = "temperature controlled warehouse", GoldLabel = "STRONG", Split = "TEST" },
            new NlpEvaluationPairRow { DatasetId = "approved", RequesterIntentText = "cold-chain storage", CandidateIntentText = "website design", GoldLabel = "NONE", Split = "TEST" },
            new NlpEvaluationPairRow { DatasetId = "approved", RequesterIntentText = "ignored", CandidateIntentText = "ignored", GoldLabel = "STRONG", Split = "TRAIN" });
        await db.SaveChangesAsync();
        var service = new EvaluationService(new EvaluationRepository(db), new FakeEmbeddingProvider(), new TextNormalizer(new PiiChecker()), new ReciprocalScorer(), new RankingConfigRepository(db));

        var response = await service.RunAsync("evaluation-1", new EvaluationRunRequest("approved"), default);

        Assert.Equal("PASSED", response.Status);
        Assert.Equal(2, response.Metrics!["sample_count"]);
        Assert.Contains(await db.OutboxEvents.ToListAsync(), x => x.EventType == "NlpEvaluationRunCompleted.v1" && !x.PayloadJson.Contains("cold-chain", StringComparison.OrdinalIgnoreCase));
    }

    private static Task<IntentResponse> Save(IIntentService service, string member, string id, string type, string text, string category, DateTimeOffset expiry) => service.SaveAsync(member, new IntentUpsertRequest(id, "event", type, text, expiry, category, "pharma", "Selangor"), null, default);
    private sealed class ThrowingEmbeddingProvider : IEmbeddingProvider { public string ModelVersion => "must-not-be-used"; public Task<float[]> EmbedAsync(string text, CancellationToken ct) => throw new InvalidOperationException("Search must reuse stored embeddings."); }
}
