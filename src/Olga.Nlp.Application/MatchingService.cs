using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Olga.Nlp.Contracts;
using Olga.Nlp.Domain;

namespace Olga.Nlp.Application;

internal static class IntentTextPolicy
{
    private const int MinimumLength = 50;
    private const int MaximumLength = 1000;
    private const int MaximumOriginalLength = 4000;

    public static bool HasValidLength(string? text)
    {
        if (text is null || text.Length > MaximumOriginalLength) return false;
        var length = Regex.Replace(text.Trim(), @"\s+", " ").Length;
        return length is >= MinimumLength and <= MaximumLength;
    }

    public static void Validate(string? text, IntentType type)
    {
        if (!HasValidLength(text))
            throw new ArgumentException(type == IntentType.Offer ? "OFFER_TEXT_LENGTH_INVALID" : "WANT_TEXT_LENGTH_INVALID");
    }
}

public sealed class IntentService(IIntentRepository intents, ITextNormalizer normalizer, IIntentProcessingDispatcher dispatcher) : IIntentService
{
    private const string PreprocessingVersion = "normalizer-v1";

    public Task StopGeneralSharingAsync(string memberId, string idempotencyKey, CancellationToken ct, string? sharingVersion = null) =>
        intents.StopGeneralSharingAsync(memberId, idempotencyKey, ct, sharingVersion);

    public async Task<IntentResponse> SaveAsync(string memberId, IntentUpsertRequest request, string? expectedETag, CancellationToken ct,
        Func<CancellationToken, Task>? bindIntent = null)
    {
        if (!Enum.TryParse<IntentType>(request.IntentType, true, out var type)) throw new ArgumentException("INTENT_TYPE_INVALID");
        if (string.IsNullOrWhiteSpace(request.IntentId) || request.IntentId.Length > 64 ||
            string.IsNullOrWhiteSpace(request.ContextId)) throw new ArgumentException("INTENT_IDENTITY_INVALID");
        if (request.ExpiresAt <= DateTimeOffset.UtcNow) throw new ArgumentException("INTENT_EXPIRY_INVALID");
        if (request.OfferingId is { } offeringId && (type != IntentType.Offer || string.IsNullOrWhiteSpace(offeringId) || offeringId.Length > 64))
            throw new ArgumentException("OFFERING_ID_INVALID");

        if (!IntentTextPolicy.HasValidLength(request.Text))
        {
            // Existing general intents can be shortened to stop sharing even if
            // their original text was saved before the new length policy.
            var current = bindIntent is null && request.ContextId == "GENERAL" && !string.IsNullOrWhiteSpace(expectedETag)
                ? await intents.GetAsync(memberId, request.IntentId, ct)
                : null;
            if (current is null || current.ContextId != request.ContextId || current.Type != type
                || current.OriginalText != request.Text || request.ExpiresAt >= current.ExpiresAt
                || current.Category != request.Category || current.Industry != request.Industry
                || current.Geography != request.Geography || current.LanguageCode != (request.Language ?? "en"))
                IntentTextPolicy.Validate(request.Text, type);
        }
        if (request.BuyerIndustries is not null && (request.OfferingId is null || request.BuyerIndustries.Length > 250)) throw new ArgumentException("BUYER_INDUSTRIES_INVALID");
        var embeddingText = request.OfferingId is null ? request.Text : string.Join("\n", new[] {
            request.Text,
            string.IsNullOrWhiteSpace(request.Industry) ? null : $"Industry: {request.Industry}",
            string.IsNullOrWhiteSpace(request.BuyerIndustries) ? null : $"Customers: {request.BuyerIndustries}",
            string.IsNullOrWhiteSpace(request.Geography) ? null : $"Market: {request.Geography}"
        }.Where(value => value is not null));
        var normalized = normalizer.Normalize(embeddingText, request.Language);
        var now = DateTimeOffset.UtcNow;
        var pending = new Intent(
            request.IntentId, memberId, request.ContextId, type, request.Text, normalized.Value,
            request.ExpiresAt, IntentStatus.Processing, null, null, PreprocessingVersion,
            request.Category, request.Industry, request.Geography, normalized.Hash,
            normalized.Language, normalized.ContainsPii, now, now, string.Empty, request.OfferingId, request.BuyerIndustries);

        await intents.UpsertProcessingAsync(pending, expectedETag, ct, request.SharingVersion, primary: bindIntent is not null);
        if (bindIntent is not null) await bindIntent(ct);
        var processed = await dispatcher.DispatchAsync(pending, ct);
        var saved = processed ?? await intents.GetAsync(memberId, request.IntentId, ct) ?? pending;

        return new IntentResponse(
            saved.IntentId,
            ToStorageStatus(saved.Status),
            saved.ModelVersion ?? dispatcher.ModelVersion ?? string.Empty,
            saved.PreprocessingVersion,
            saved.NormalizedHash,
            saved.LanguageCode,
            saved.ContainsPii,
            saved.UpdatedAt,
            saved.ETag);
    }

    public async Task<IntentDetailResponse?> GetAsync(string memberId, string intentId, CancellationToken ct)
    {
        var value = await intents.GetAsync(memberId, intentId, ct);
        return value is null ? null : new IntentDetailResponse(
            value.IntentId, value.ContextId, value.Type.ToString().ToUpperInvariant(), value.OriginalText,
            value.NormalizedText, value.NormalizedHash, value.LanguageCode, value.ContainsPii,
            ToStorageStatus(value.Status), value.ExpiresAt, value.PreprocessingVersion, value.ModelVersion,
            value.Category, value.Industry, value.Geography, value.CreatedAt, value.UpdatedAt, value.ETag, value.OfferingId, value.BuyerIndustries);
    }

    private static string ToStorageStatus(IntentStatus status) => status switch
    {
        IntentStatus.MatchReady => "MATCH_READY",
        IntentStatus.Processing => "PROCESSING",
        IntentStatus.Failed => "FAILED",
        _ => "INACTIVE"
    };
}

public sealed class VentureIntentSetService(IVentureIntentSetRepository sets, IIntentService intents) : IVentureIntentSetService
{
    public Task<PrimaryIntentHistoryPage> ListHistoryAsync(string memberId, string? cursor, int limit, CancellationToken ct)
    {
        if (limit is < 1 or > 100) throw new ArgumentException("PRIMARY_INTENT_HISTORY_QUERY_INVALID");
        return sets.ListHistoryAsync(memberId, cursor, limit, ct);
    }

    public PrimaryIntentPreviewResponse Preview(PrimaryIntentPreviewRequest request)
    {
        IntentTextPolicy.Validate(request.OfferText, IntentType.Offer);
        IntentTextPolicy.Validate(request.WantText, IntentType.Want);
        if (request.Tags is null) throw new ArgumentException("PRIMARY_INTENT_TAGS_INVALID");
        var canonicalTags = CanonicalTags(request.Tags);
        var fingerprint = Fingerprint(canonicalTags);
        return new(canonicalTags, fingerprint, DateTimeOffset.UtcNow,
            $"You offer: {request.OfferText.Trim()}\nYou want: {request.WantText.Trim()}\nTags: {string.Join(", ", canonicalTags)}");
    }

    public async Task<VentureIntentSetResponse> SaveAsync(string memberId, VentureIntentSetUpsertRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.IntentSetId) || request.IntentSetId.Length > 64
            || string.IsNullOrWhiteSpace(request.VentureId) || request.VentureId.Length > 64
            || request.OfferIntentId == request.WantIntentId || request.ExpiresAt <= DateTimeOffset.UtcNow
            || request.StructuredIntent.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            throw new ArgumentException("VENTURE_INTENT_SET_INVALID");
        IntentTextPolicy.Validate(request.OfferText, IntentType.Offer);
        IntentTextPolicy.Validate(request.WantText, IntentType.Want);
        var canonicalTags = CanonicalTags(request.Tags ?? []);
        var fingerprint = Fingerprint(canonicalTags);
        if (!string.Equals(request.TagFingerprint, fingerprint, StringComparison.Ordinal)
            || request.PreviewedAt is null || request.PreviewedAt > DateTimeOffset.UtcNow.AddMinutes(1))
            throw new ArgumentException("PRIMARY_INTENT_PREVIEW_REQUIRED");
        // Primary goals persist until replaced or removed. General/event visibility still uses its own expiry.
        request = request with { Tags = canonicalTags, TagFingerprint = fingerprint,
            ExpiresAt = new DateTimeOffset(9999, 12, 31, 0, 0, 0, TimeSpan.Zero) };
        return await sets.SaveAsync(memberId, request, async (replay, token) =>
        {
            var offer = await SaveComponentAsync(request.OfferIntentId, "OFFER", request.OfferText, replay, token);
            var want = await SaveComponentAsync(request.WantIntentId, "WANT", request.WantText, replay, token);
            return new(request.IntentSetId, request.VentureId, offer, want, fingerprint);
        }, ct);

        async Task<IntentResponse> SaveComponentAsync(string intentId, string type, string value, bool replay, CancellationToken token)
        {
            var current = await intents.GetAsync(memberId, intentId, token);
            if (current is not null && (current.ContextId != request.VentureId || current.IntentType != type))
                throw new DomainConflictException("VENTURE_INTENT_BIND_FAILED");
            if (replay && current is not null)
            {
                if (current.OriginalText != value || current.Category != request.Category
                    || current.Industry != request.Industry || current.Geography != request.Geography)
                    throw new DomainConflictException("VENTURE_INTENT_SET_CONFLICT");
                return new(current.IntentId, current.Status, current.ModelVersion ?? string.Empty, current.PreprocessingVersion,
                    current.NormalizedHash, current.Language, current.ContainsPii, current.UpdatedAt, current.ETag);
            }

            return await intents.SaveAsync(memberId,
                new(intentId, request.VentureId, type, value, request.ExpiresAt, request.Category, request.Industry, request.Geography, request.Language),
                current?.ETag, token, bindToken => sets.BindIntentAsync(memberId, request.IntentSetId, intentId, bindToken));
        }
    }

    private static IReadOnlyList<string> CanonicalTags(IReadOnlyList<string> tags)
    {
        var canonical = tags.Select(x => x.Trim().ToLowerInvariant()).Where(x => x.Length > 0)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (canonical.Length is < 1 or > 50 || canonical.Any(x => x.Length > 64))
            throw new ArgumentException("PRIMARY_INTENT_TAGS_INVALID");
        return canonical;
    }

    private static string Fingerprint(IReadOnlyList<string> tags) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', tags)))).ToLowerInvariant();
}

public sealed class MatchingService(
    ICandidateRepository candidates,
    IMatchRequestRepository requests,
    IMatchResultRepository results,
    IRankingConfigRepository rankingConfigs,
    ITextNormalizer normalizer,
    IEmbeddingProvider embeddings,
    IReciprocalScorer scorer,
    IMatchRanker ranker) : IMatchingService
{
    public async Task<MatchSearchResponse> SearchAsync(string requesterId, MatchSearchRequest request, CancellationToken ct)
    {
        var language = request.Options?.Language ?? "en";
        var requestHash = ComputeRequestHash(requesterId, request, language);
        var execution = new MatchExecution(
            request.RequestId, requestHash, requesterId, request.IntentId, request.ContextId, language,
            request.Limit, JsonSerializer.Serialize(request.Options), MatchExecutionStatus.Processing,
            CreatedAt: DateTimeOffset.UtcNow);

        var start = await requests.TryStartAsync(execution, ct);
        if (start.Disposition == MatchStartDisposition.Conflict) throw new DomainConflictException("IDEMPOTENCY_KEY_REUSED");
        if (start.Disposition is MatchStartDisposition.Replay or MatchStartDisposition.InProgress)
            return await ToSearchResponseAsync(start.Execution, ct);

        try
        {
            var requester = await candidates.GetRequesterIntentsAsync(requesterId, request.IntentId, request.ContextId, ct)
                ?? throw new DomainNotFoundException("REQUESTER_INTENT_NOT_READY");
            var requesterWant = requester.Want?.Embedding ?? throw new DomainNotFoundException("REQUESTER_WANT_NOT_READY");
            var modelVersion = requester.Want.ModelVersion ?? throw new DomainNotFoundException("REQUESTER_MODEL_NOT_READY");
            var pool = await candidates.GetEligibleCandidatesAsync(requesterId, request.ContextId, modelVersion, Math.Clamp(request.Limit * 20, 50, 200), ct);

            var scored = pool
                .Where(candidate => request.Options?.RequireReciprocal != true || candidate.Want?.Embedding is not null && requester.Offer?.Embedding is not null)
                .Select(candidate =>
                {
                    var candidateOffer = candidate.Offer.Embedding ?? throw new DomainNotFoundException("CANDIDATE_EMBEDDING_NOT_READY");
                    return (candidate, scorer.ScoreBest(requester, requesterWant, candidateOffer, candidate.Want?.Embedding));
                }).ToArray();

            var config = await rankingConfigs.GetActiveAsync(ct);
            if (request.Options?.Threshold is { } threshold)
            {
                if (threshold is < 0 or > 1) throw new ArgumentException("MATCH_THRESHOLD_INVALID");
                config = config with { Threshold = threshold };
            }

            var ranked = ranker.Rank(requester, scored, config, Math.Clamp(request.Limit, 3, 7));
            var saved = await results.SaveAsync(request.RequestId, requesterId, ranked, modelVersion, requester.Want.PreprocessingVersion, config.Version, ct);
            await requests.CompleteAsync(request.RequestId, requester.Want.PreprocessingVersion, modelVersion, config.Version, config.Threshold, pool.Count, ct);

            return ToSearchResponse(execution with
            {
                Status = MatchExecutionStatus.Completed,
                PreprocessingVersion = requester.Want.PreprocessingVersion,
                ModelVersion = modelVersion,
                RankingVersion = config.Version,
                RankingThreshold = config.Threshold,
                CandidateCount = pool.Count,
                CompletedAt = DateTimeOffset.UtcNow
            }, saved);
        }
        catch (Exception exception)
        {
            await requests.FailAsync(request.RequestId, SafeErrorCode(exception), ct);
            throw;
        }
    }

    public async Task<MatchRequestStatusResponse?> GetAsync(string requesterId, string requestId, CancellationToken ct)
    {
        var execution = await requests.GetAsync(requestId, requesterId, ct);
        if (execution is null) return null;
        var storedResults = execution.Status == MatchExecutionStatus.Completed
            ? await requests.GetResultsAsync(requestId, ct)
            : Array.Empty<RankedMatch>();

        return new MatchRequestStatusResponse(
            execution.RequestId, execution.Status.ToString().ToUpperInvariant(), ToResponses(storedResults),
            execution.ModelVersion, execution.PreprocessingVersion, execution.RankingVersion,
            execution.RankingThreshold, execution.CandidateCount, execution.CreatedAt,
            execution.CompletedAt, execution.ErrorCode);
    }

    public async Task<PairScore> ScorePairAsync(ScorePairRequest request, CancellationToken ct)
    {
        var requesterWant = await embeddings.EmbedAsync(normalizer.Normalize(request.RequesterWant).Value, ct);
        var candidateOffer = await embeddings.EmbedAsync(normalizer.Normalize(request.CandidateOffer).Value, ct);
        var candidateWant = await embeddings.EmbedAsync(normalizer.Normalize(request.CandidateWant).Value, ct);
        var requesterOffer = await embeddings.EmbedAsync(normalizer.Normalize(request.RequesterOffer).Value, ct);
        return scorer.Score(requesterWant, candidateOffer, candidateWant, requesterOffer);
    }

    private async Task<MatchSearchResponse> ToSearchResponseAsync(MatchExecution execution, CancellationToken ct)
    {
        var storedResults = execution.Status == MatchExecutionStatus.Completed
            ? await requests.GetResultsAsync(execution.RequestId, ct)
            : Array.Empty<RankedMatch>();
        return ToSearchResponse(execution, storedResults);
    }

    private static MatchSearchResponse ToSearchResponse(MatchExecution execution, IReadOnlyList<RankedMatch> matches) => new(
        execution.RequestId, ToResponses(matches), execution.ModelVersion ?? string.Empty,
        execution.PreprocessingVersion ?? string.Empty, execution.RankingVersion ?? string.Empty,
        execution.Status.ToString().ToUpperInvariant(), execution.RankingThreshold,
        execution.CandidateCount, execution.CompletedAt);

    private static IReadOnlyList<MatchResponse> ToResponses(IReadOnlyList<RankedMatch> matches) => matches
        .Select(x => new MatchResponse(x.MemberId, x.Score, x.Label, x.ReasonCodes, x.ReasonText,
            x.MatchResultId, x.Rank, x.SemanticScore, x.ReciprocalScore)).ToArray();

    private static string ComputeRequestHash(string requesterId, MatchSearchRequest request, string language)
    {
        var canonical = string.Join('|', requesterId, request.IntentId, request.ContextId, request.Limit,
            request.Options?.Threshold?.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            language.ToLowerInvariant(), request.Options?.RequireReciprocal == true ? "1" : "0");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private static string SafeErrorCode(Exception exception) => exception switch
    {
        DomainConflictException conflict => conflict.Code,
        DomainNotFoundException notFound => notFound.Code,
        ArgumentException argument => argument.Message,
        _ => "MATCH_EXECUTION_FAILED"
    };
}

public sealed class LiveMatchCountService(
    ICandidateRepository candidates,
    IRankingConfigRepository rankingConfigs,
    IReciprocalScorer scorer,
    IMatchRanker ranker) : ILiveMatchCountService
{
    private const int CandidateLimit = 200;

    public async Task<LiveMatchCountResponse> CountAsync(
        string requesterId,
        string eventId,
        string intentId,
        double threshold,
        bool requireReciprocal,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(eventId) || eventId.Length > 64 ||
            string.IsNullOrWhiteSpace(intentId) || intentId.Length > 64 ||
            threshold is < 0 or > 1)
            throw new ArgumentException("LIVE_MATCH_COUNT_REQUEST_INVALID");

        var requester = await candidates.GetRequesterIntentsAsync(requesterId, intentId, eventId, ct)
            ?? throw new DomainNotFoundException("REQUESTER_INTENT_NOT_READY");
        var requesterWant = requester.Want?.Embedding
            ?? throw new DomainNotFoundException("REQUESTER_WANT_NOT_READY");
        var modelVersion = requester.Want.ModelVersion
            ?? throw new DomainNotFoundException("REQUESTER_MODEL_NOT_READY");
        var pool = await candidates.GetEligibleCandidatesAsync(requesterId, eventId, modelVersion, CandidateLimit, ct);

        var scored = pool
            .Where(candidate => !requireReciprocal || candidate.Want?.Embedding is not null && requester.Offer?.Embedding is not null)
            .Select(candidate =>
            {
                var candidateOffer = candidate.Offer.Embedding
                    ?? throw new DomainNotFoundException("CANDIDATE_EMBEDDING_NOT_READY");
                return (candidate, scorer.ScoreBest(requester, requesterWant, candidateOffer, candidate.Want?.Embedding));
            })
            .ToArray();

        var config = (await rankingConfigs.GetActiveAsync(ct)) with { Threshold = threshold };
        var count = ranker.Rank(requester, scored, config, CandidateLimit).Count;

        return new LiveMatchCountResponse(
            eventId,
            intentId,
            threshold,
            requireReciprocal,
            count,
            pool.Count,
            pool.Count == CandidateLimit,
            modelVersion,
            requester.Want.PreprocessingVersion,
            config.Version,
            DateTimeOffset.UtcNow);
    }
}

public sealed class FeedbackService(IFeedbackRepository feedback, IPiiChecker pii) : IFeedbackService
{
    private static readonly HashSet<string> Labels = new(StringComparer.OrdinalIgnoreCase) { "USEFUL", "NOT_USEFUL", "INAPPROPRIATE" };

    public async Task<FeedbackResponse> SaveAsync(long matchResultId, string requesterId, FeedbackCreateRequest request, CancellationToken ct)
    {
        Validate(request.Label, request.ReasonCode, request.Reason);
        var saved = await feedback.SaveAsync(matchResultId, requesterId, request.Label.ToUpperInvariant(), request.ReasonCode?.ToUpperInvariant(), request.Reason, request.SupersedesFeedbackId, ct);
        return new(saved.FeedbackId, saved.MatchResultId, saved.Label, saved.CreatedAt);
    }

    public async Task<FeedbackResponse> SaveLegacyAsync(string requesterId, FeedbackRequest request, CancellationToken ct)
    {
        Validate(request.Label, null, request.Reason);
        var saved = await feedback.SaveLegacyAsync(request.RequestId, requesterId, request.CandidateId, request.Label.ToUpperInvariant(), request.Reason, ct);
        return new(saved.FeedbackId, saved.MatchResultId, saved.Label, saved.CreatedAt);
    }

    private void Validate(string label, string? reasonCode, string? reason)
    {
        if (!Labels.Contains(label)) throw new ArgumentException("FEEDBACK_LABEL_INVALID");
        if (reasonCode?.Length > 64 || reason?.Length > 1000) throw new ArgumentException("FEEDBACK_REASON_INVALID");
        if (!string.IsNullOrWhiteSpace(reason) && pii.ContainsPii(reason)) throw new ArgumentException("FEEDBACK_PII_DETECTED");
    }
}
