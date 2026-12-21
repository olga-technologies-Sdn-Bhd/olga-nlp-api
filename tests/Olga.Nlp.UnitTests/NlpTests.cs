using Olga.Nlp.Domain;
using Olga.Nlp.Infrastructure;

namespace Olga.Nlp.UnitTests;

public sealed class NlpTests
{
    [Fact]
    public void Normalization_is_deterministic_and_masks_pii()
    {
        var normalizer = new TextNormalizer(new PiiChecker());
        var actual = normalizer.Normalize("  Need  cold-chain\tstorage. Email a@b.com ");
        Assert.Equal("Need cold-chain storage. Email [REDACTED]", actual.Value);
        Assert.True(actual.ContainsPii);
        Assert.Equal(actual.Hash, normalizer.Normalize("Need cold-chain storage. Email a@b.com").Hash);
    }

    [Fact]
    public async Task Fake_embeddings_are_stable_and_semantic_for_local_fixtures()
    {
        var firstProvider = new FakeEmbeddingProvider();
        var secondProvider = new FakeEmbeddingProvider();
        var want = await firstProvider.EmbedAsync("cold-chain pharmaceutical storage", default);
        var related = await secondProvider.EmbedAsync("temperature controlled healthcare warehouse", default);
        var unrelated = await secondProvider.EmbedAsync("digital marketing website", default);
        Assert.Equal(AzureEmbeddingOptions.Dimensions, want.Length);
        Assert.Equal(want, await secondProvider.EmbedAsync("cold-chain pharmaceutical storage", default));
        var scorer = new ReciprocalScorer();
        Assert.True(scorer.Score(want, related, null, null).Forward > scorer.Score(want, unrelated, null, null).Forward);
    }

    [Fact]
    public void Reciprocal_score_uses_harmonic_mean_and_supports_one_way()
    {
        var scorer = new ReciprocalScorer();
        var oneWay = scorer.Score([1, 0], [1, 0], null, null);
        var reciprocal = scorer.Score([1, 0], [1, 0], [0, 1], [1, 0]);
        Assert.Equal(1, oneWay.Reciprocal);
        Assert.Equal(0, reciprocal.Reciprocal);
    }

    [Fact]
    public void Ranker_applies_versioned_business_weights_and_reasons()
    {
        var requester = new MemberIntents("A", Intent("a-offer", "A", IntentType.Offer, "distribution"), Intent("a-want", "A", IntentType.Want, "storage"));
        var candidate = new Candidate("B", Intent("b-offer", "B", IntentType.Offer, "storage"), Intent("b-want", "B", IntentType.Want, "distribution"), 1, 1, 1, 1);
        var ranked = new MatchRanker(new ExplanationGenerator()).Rank(requester, [(candidate, new PairScore(.9, .8, .85, .85))], new RankingConfig("ranking-test"), 7);
        Assert.Single(ranked);
        Assert.Contains("RECIPROCAL_INTENT", ranked[0].ReasonCodes);
        Assert.True(ranked[0].Score >= .75);
    }

    [Fact]
    public void Multiple_offerings_return_one_best_ranked_member()
    {
        var requester = new MemberIntents("A", null, Intent("a-want", "A", IntentType.Want, "storage"));
        var first = new Candidate("B", Intent("b-first", "B", IntentType.Offer, "storage") with { OfferingId = "offer_first" }, null, 1, 1, 1, 1);
        var second = first with { Offer = Intent("b-second", "B", IntentType.Offer, "storage") with { OfferingId = "offer_second" } };
        var other = first with { MemberId = "C", Offer = Intent("c-offer", "C", IntentType.Offer, "storage") };
        var ranked = new MatchRanker(new ExplanationGenerator()).Rank(requester,
            [(first, new PairScore(.9, null, .9, .9)), (second, new PairScore(.8, null, .8, .8)), (other, new PairScore(.7, null, .7, .7))],
            new RankingConfig("ranking-test"), 2);
        Assert.Equal(new[] { "B", "C" }, ranked.Select(result => result.MemberId));
        Assert.Contains("OFFERING_MATCH", ranked[0].ReasonCodes);
    }

    private static Intent Intent(string id, string member, IntentType type, string category) => new(id, member, "event", type, category, category, DateTimeOffset.UtcNow.AddDays(1), IntentStatus.MatchReady, [1, 0], "fake-v1", "normalizer-v1", category, "pharma", "Selangor");
}
