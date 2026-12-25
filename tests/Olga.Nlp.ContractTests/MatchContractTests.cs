using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Olga.Nlp.Contracts;

namespace Olga.Nlp.ContractTests;

public sealed class MatchContractTests : IClassFixture<ContractTestApplicationFactory>
{
    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web) { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient client;
    public MatchContractTests(ContractTestApplicationFactory factory)
    {
        client = factory.WithMemberSession().CreateContractClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", MemberTestAuthentication.Token);
    }

    [Theory]
    [InlineData(49, 50, "OFFER_TEXT_LENGTH_INVALID")]
    [InlineData(1001, 50, "OFFER_TEXT_LENGTH_INVALID")]
    [InlineData(50, 49, "WANT_TEXT_LENGTH_INVALID")]
    [InlineData(50, 1001, "WANT_TEXT_LENGTH_INVALID")]
    [InlineData(50, 1000, null)]
    [InlineData(1000, 50, null)]
    public async Task Primary_intent_preview_enforces_both_text_boundaries(int offerLength, int wantLength, string? errorCode)
    {
        var offer = "  " + new string('o', offerLength) + "  ";
        var want = "  " + new string('w', wantLength) + "  ";
        using var response = await client.PostAsync("/v1/primary-intents/preview",
            JsonContent.Create(new PrimaryIntentPreviewRequest(offer, want, ["logistics"]), options: Json));

        if (errorCode is null)
        {
            response.EnsureSuccessStatusCode();
            return;
        }

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        using var body = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        Assert.Equal(errorCode, body.RootElement.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("WANT", "WANT_TEXT_LENGTH_INVALID")]
    [InlineData("OFFER", "OFFER_TEXT_LENGTH_INVALID")]
    public async Task Standalone_intent_write_rejects_whitespace_padding(string type, string errorCode)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/intents")
        {
            Content = JsonContent.Create(new IntentUpsertRequest(
                Guid.NewGuid().ToString(), "event-001", type, "Meet" + new string(' ', 100) + "founders",
                DateTimeOffset.UtcNow.AddDays(1)), options: Json)
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());

        using var response = await client.SendAsync(request);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        using var body = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        Assert.Equal(errorCode, body.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Venture_intent_revision_reuses_the_component_ids_and_replays_the_save()
    {
        const string want = "Find distribution partners serving regional healthcare businesses";
        const string originalOffer = "Provide local distribution services to healthcare businesses";
        const string updatedOffer = "Provide cold-chain distribution services to healthcare businesses";
        var preview = await PreviewAsync(originalOffer);
        var first = new VentureIntentSetUpsertRequest("contract-intent-set-1", "contract-venture", "contract-offer", "contract-want",
            originalOffer, want, DateTimeOffset.UtcNow.AddDays(7),
            System.Text.Json.JsonSerializer.SerializeToElement(new { tags = preview.CanonicalTags }),
            Tags: preview.CanonicalTags, TagFingerprint: preview.TagFingerprint, PreviewedAt: preview.PreviewedAt);
        await SaveAsync(first);
        var permanent = await client.GetFromJsonAsync<IntentDetailResponse>($"/v1/intents/{first.WantIntentId}", Json);
        Assert.Equal(9999, permanent!.ExpiresAt.Year);

        var updatedPreview = await PreviewAsync(updatedOffer);
        var update = first with { IntentSetId = "contract-intent-set-2", OfferText = updatedOffer, PreviewedAt = updatedPreview.PreviewedAt };
        var saved = await SaveAsync(update);
        var replayed = await SaveAsync(update);

        Assert.Equal(first.OfferIntentId, saved.Offer.IntentId);
        Assert.Equal(first.WantIntentId, saved.Want.IntentId);
        Assert.Equal("MATCH_READY", saved.Offer.Status);
        Assert.Equal("MATCH_READY", saved.Want.Status);
        Assert.Equal(saved.Offer.ETag, replayed.Offer.ETag);
        Assert.Equal(saved.Want.ETag, replayed.Want.ETag);

        async Task<PrimaryIntentPreviewResponse> PreviewAsync(string offer)
        {
            using var response = await client.PostAsync("/v1/primary-intents/preview",
                JsonContent.Create(new PrimaryIntentPreviewRequest(offer, want, ["logistics"]), options: Json));
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<PrimaryIntentPreviewResponse>(Json))!;
        }

        async Task<VentureIntentSetResponse> SaveAsync(VentureIntentSetUpsertRequest body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/venture-intent-sets")
            { Content = JsonContent.Create(body, options: Json) };
            request.Headers.Add("Idempotency-Key", body.IntentSetId);
            using var response = await client.SendAsync(request);
            Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<VentureIntentSetResponse>(Json))!;
        }
    }

    [Fact]
    public async Task Valid_local_search_returns_versioned_explainable_match()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/matches/search") { Content = JsonContent.Create(new MatchSearchRequest("contract-1", "a-want", "event-001", 7), options: Json) };
        request.Headers.Add("Idempotency-Key", "contract-1");
        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<MatchSearchResponse>(Json);
        Assert.NotNull(body);
        Assert.Contains(body.Matches, x => x.MemberId == "B456" && x.ReasonCodes.Count > 0);
        Assert.DoesNotContain(body.Matches, x => x.MemberId == "D111");
        Assert.Equal("fake-embedding-v2", body.ModelVersion);
    }

    [Fact]
    public async Task Match_request_endpoint_honors_idempotency_and_status_lookup()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/match-requests")
        {
            Content = JsonContent.Create(new MatchSearchRequest("contract-2", "a-want", "event-001", 7), options: Json)
        };
        request.Headers.Add("Idempotency-Key", "contract-2");
        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var created = await response.Content.ReadFromJsonAsync<MatchSearchResponse>(Json);

        var status = await client.GetFromJsonAsync<MatchRequestStatusResponse>("/v1/match-requests/contract-2", Json);

        Assert.NotNull(created);
        Assert.Equal("COMPLETED", created.Status);
        Assert.NotNull(status);
        Assert.Equal("COMPLETED", status.Status);
        Assert.Equal(created.Matches.Count, status.Matches.Count);
        Assert.All(status.Matches, x => Assert.True(x.MatchResultId > 0));
    }

    [Fact]
    public async Task Live_match_count_is_available_for_event_filters_without_a_mutation_key()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/v1/events/event-001/live-match-count?intent_id=a-want&threshold=0.35&require_reciprocal=true");

        using var response = await client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<LiveMatchCountResponse>(Json);
        Assert.NotNull(body);
        Assert.Equal("event-001", body.EventId);
        Assert.Equal("a-want", body.IntentId);
        Assert.Equal(.35, body.Threshold);
        Assert.True(body.RequireReciprocal);
        Assert.True(body.Count > 0);
        Assert.True(body.CandidatesEvaluated >= body.Count);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
    }

    [Fact]
    public async Task OpenApi_server_resolves_against_the_https_browser_origin()
    {
        using var response = await client.GetAsync("/openapi/v1.json");
        response.EnsureSuccessStatusCode();
        using var document = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        var server = Assert.Single(document.RootElement.GetProperty("servers").EnumerateArray());
        Assert.Equal("/", server.GetProperty("url").GetString());
    }

    [Fact]
    public async Task OpenApi_describes_member_session_authentication()
    {
        using var response = await client.GetAsync("/openapi/v1.json");
        response.EnsureSuccessStatusCode();
        using var document = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStreamAsync());

        Assert.True(document.RootElement.GetProperty("components").GetProperty("securitySchemes").TryGetProperty("MemberSession", out _));
        var operation = document.RootElement.GetProperty("paths").GetProperty("/v1/normalize").GetProperty("post");
        Assert.True(operation.TryGetProperty("security", out _));
    }

    [Fact]
    public async Task OpenApi_exposes_required_client_headers_on_the_correct_operations()
    {
        using var response = await client.GetAsync("/openapi/v1.json");
        response.EnsureSuccessStatusCode();
        using var document = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStreamAsync());

        var intentRead = Operation(document, "/v1/intents/{intentId}", "get");
        AssertNoHeader(intentRead, "X-Member-Id");
        AssertNoHeader(intentRead, "Idempotency-Key");

        var liveCount = Operation(document, "/v1/events/{eventId}/live-match-count", "get");
        AssertNoHeader(liveCount, "X-Member-Id");
        AssertNoHeader(liveCount, "Idempotency-Key");

        var intentWrite = Operation(document, "/v1/intents", "post");
        AssertNoHeader(intentWrite, "X-Member-Id");
        AssertHeader(intentWrite, "Idempotency-Key", required: true, maxLength: 128);
        AssertHeader(intentWrite, "If-Match", required: false);

        var evaluation = Operation(document, "/v1/internal/evaluation-runs", "post");
        AssertHeader(evaluation, "Idempotency-Key", required: true, maxLength: 128);
        AssertNoHeader(evaluation, "X-Member-Id");

        var normalize = Operation(document, "/v1/normalize", "post");
        AssertNoHeader(normalize, "X-Member-Id");
        AssertNoHeader(normalize, "Idempotency-Key");
    }

    [Fact]
    public async Task Member_headers_cannot_replace_a_session()
    {
        client.DefaultRequestHeaders.Authorization = null;
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/intents/a-want");
        request.Headers.Add("X-Member-Id", new string('x', 65));

        using var response = await client.SendAsync(request);

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
        using var body = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        Assert.Equal("MEMBER_AUTHENTICATION_REQUIRED", body.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Intent_write_rejects_an_oversized_intent_id()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/intents")
        {
            Content = JsonContent.Create(new IntentUpsertRequest(
                new string('x', 65), "event-001", "OFFER", "x", DateTimeOffset.UtcNow.AddDays(1)), options: Json)
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());

        using var response = await client.SendAsync(request);

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        using var body = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        Assert.Equal("INTENT_IDENTITY_INVALID", body.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Member_session_allows_normalization()
    {
        using var response = await client.PostAsJsonAsync("/v1/normalize", new NormalizeRequest("hello", null));
        response.EnsureSuccessStatusCode();
    }

    private static System.Text.Json.JsonElement Operation(System.Text.Json.JsonDocument document, string path, string method) =>
        document.RootElement.GetProperty("paths").GetProperty(path).GetProperty(method);

    private static void AssertHeader(System.Text.Json.JsonElement operation, string name, bool required, int? maxLength = null)
    {
        var header = operation.GetProperty("parameters").EnumerateArray()
            .Single(parameter => parameter.GetProperty("in").GetString() == "header"
                && string.Equals(parameter.GetProperty("name").GetString(), name, StringComparison.OrdinalIgnoreCase));
        var actualRequired = header.TryGetProperty("required", out var requiredProperty) && requiredProperty.GetBoolean();
        Assert.Equal(required, actualRequired);
        if (maxLength is not null)
            Assert.Equal(maxLength.Value, header.GetProperty("schema").GetProperty("maxLength").GetInt32());
    }

    private static void AssertNoHeader(System.Text.Json.JsonElement operation, string name)
    {
        if (!operation.TryGetProperty("parameters", out var parameters)) return;
        Assert.DoesNotContain(parameters.EnumerateArray(), parameter =>
            parameter.GetProperty("in").GetString() == "header"
            && string.Equals(parameter.GetProperty("name").GetString(), name, StringComparison.OrdinalIgnoreCase));
    }
}
