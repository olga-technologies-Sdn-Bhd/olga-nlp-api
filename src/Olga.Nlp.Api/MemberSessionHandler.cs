using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Olga.Nlp.Application;
namespace Olga.Nlp.Api;

public sealed class MemberSessionHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, IMemberSessionValidator sessions) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "MemberSession";
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return AuthenticateResult.NoResult();
        var identity = await sessions.ValidateAsync(header[7..], Context.RequestAborted);
        if (identity is null) return AuthenticateResult.Fail("Member session expired or invalid.");
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, identity.MemberId),
            new Claim("member_id", identity.MemberId), new Claim("session_id", identity.SessionId)
        ], SchemeName));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName));
    }
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = 401;
        Response.Headers.WWWAuthenticate = "Bearer";
        Response.Headers.CacheControl = "no-store";
        return Response.WriteAsJsonAsync(new { code = "MEMBER_AUTHENTICATION_REQUIRED", message = "Please sign in again.", correlation_id = Context.TraceIdentifier });
    }
}
