namespace Olga.Nlp.Application;
public sealed record MemberSessionIdentity(string SessionId, string MemberId);
public interface IMemberSessionValidator
{
    Task<MemberSessionIdentity?> ValidateAsync(string token, CancellationToken ct);
}
public interface IAdminActorResolver
{
    Task<string?> ResolveAsync(string tenant, string subject, CancellationToken ct);
}
