namespace Olga.Nlp.Application;

// Scoped through async execution; no user state is retained in pooled DbContexts.
public static class CurrentActor
{
    private static readonly AsyncLocal<string?> Actor = new();
    public static string? Id => Actor.Value;
    public static IDisposable Use(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64) throw new ArgumentException("Invalid audit actor.", nameof(id));
        var previous = Actor.Value;
        Actor.Value = id;
        return new Restore(previous);
    }
    private sealed class Restore(string? previous) : IDisposable
    {
        public void Dispose() => Actor.Value = previous;
    }
}
