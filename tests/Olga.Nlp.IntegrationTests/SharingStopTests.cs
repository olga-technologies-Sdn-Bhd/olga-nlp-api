using Microsoft.EntityFrameworkCore;
using Olga.Nlp.Infrastructure;

namespace Olga.Nlp.IntegrationTests;

public sealed class SharingStopTests
{
    [Fact]
    public async Task Stop_expires_every_general_intent_without_changing_events_ventures_or_other_members()
    {
        await using var db = new NlpDbContext(new DbContextOptionsBuilder<NlpDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var expiry = DateTimeOffset.UtcNow.AddDays(7);
        foreach (var (id, member, context, type) in new[]
        {
            ("want", "A", "GENERAL", "WANT"), ("legacy", "A", "GENERAL", "OFFER"),
            ("offering", "A", "GENERAL", "OFFER"), ("event", "A", "event", "OFFER"),
            ("venture", "A", "venture", "WANT"), ("other", "B", "GENERAL", "OFFER")
        }) db.Intents.Add(new NlpIntentRow
        {
            IntentId = id, MemberId = member, ContextId = context, IntentType = type,
            Status = "MATCH_READY", ExpiresAt = expiry, CreatedAt = DateTimeOffset.UtcNow.AddDays(-1)
        });
        db.ProcessingJobs.Add(new NlpProcessingJobRow { JobId = "job", IntentId = "offering", JobType = "EMBED", Status = "RUNNING" });
        await db.SaveChangesAsync();
        var repository = new IntentRepository(db);
        await repository.StopGeneralSharingAsync("A", "stop-1", default);
        var rows = await db.Intents.AsNoTracking().ToListAsync();
        Assert.All(rows.Where(x => x.MemberId == "A" && x.ContextId == "GENERAL"), x =>
        {
            Assert.Equal("INACTIVE", x.Status);
            Assert.True(x.ExpiresAt <= DateTimeOffset.UtcNow);
        });
        Assert.All(rows.Where(x => x.MemberId != "A" || x.ContextId != "GENERAL"), x => Assert.Equal(expiry, x.ExpiresAt));
        Assert.Equal("DEAD", (await db.ProcessingJobs.SingleAsync()).Status);
        var replay = await db.SharingStopReplays.SingleAsync();
        Assert.Equal((short)204, replay.StatusCode);
        Assert.Equal("NO_CONTENT", replay.ResponseRef);
        await repository.MarkReadyAsync("offering", "", "", new float[1536], "model", "normalizer-v1", default);
        Assert.Equal("INACTIVE", (await db.Intents.AsNoTracking().SingleAsync(x => x.IntentId == "offering")).Status);
        Assert.Empty(await db.Embeddings.ToListAsync());

        // A delayed retry of the old stop must not end a newly started session.
        var want = await db.Intents.SingleAsync(x => x.IntentId == "want");
        want.Status = "MATCH_READY"; want.ExpiresAt = expiry;
        await db.SaveChangesAsync();
        await repository.StopGeneralSharingAsync("A", "stop-1", default);
        Assert.Equal(expiry, (await db.Intents.AsNoTracking().SingleAsync(x => x.IntentId == "want")).ExpiresAt);
    }
}
